using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dcms.AdminApi.Environments.Config;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0045: solutions. Every operation of the engine takes an environment; given a solution's view
/// of one (<see cref="TenantEnvironment.ForSolution"/>) it works on that solution there: its
/// repository, branch, head, baseline and log, and only the items it owns. The environment itself
/// is its main solution, the configuration repository, owning every item no other solution does.
/// </summary>
public sealed partial class EnvironmentMigrator
{
    /// <summary>Where a manifest lives in a solution's repository; <see cref="ConfigTree.Decode"/> skips <c>.dcms/</c>.</summary>
    public const string ManifestPath = ".dcms/solution.json";

    private static Guid? SolutionIdOf(TenantEnvironment environment) => environment.Solution is { IsMain: false } s ? s.Id : null;

    /// <summary>Which items an export holds: all of them, the view's own, or its own and main's (what a deployment may take over).</summary>
    private enum Owned { All, Own, OwnOrMain }

    /// <param name="Rows">Who owns what. A row naming the tenant (main's id) only pins an item to main, so no preferred solution claims it.</param>
    internal sealed record Owners(List<SolutionComponent> Rows)
    {
        /// <summary>The solution owning an item other than main; null for main's.</summary>
        public Guid? Of(string kind, string key, Guid? id) => Row(kind, key, id) is { } r && r.SolutionId != r.TenantId ? r.SolutionId : null;

        public SolutionComponent? Row(string kind, string key, Guid? id) =>
            Rows.FirstOrDefault(r => r.Kind == kind && r.Key == key) ?? (id is { } i ? Rows.FirstOrDefault(r => r.Kind == kind && r.ItemId == i) : null);

        /// <summary>The rows of solutions other than main and <paramref name="mine"/>.</summary>
        public IEnumerable<SolutionComponent> Others(Guid? mine) => Rows.Where(r => r.SolutionId != r.TenantId && r.SolutionId != mine);
    }

    internal async Task<Owners> OwnersAsync(TenantEnvironment environment, CancellationToken ct, bool tracked = false)
    {
        using var rls = environment.Scope();
        var query = db.SolutionComponents.IgnoreTenantFilter().Where(c => c.EnvironmentId == environment.Id);
        return new Owners(await (tracked ? query : query.AsNoTracking()).ToListAsync(ct));
    }

    /// <summary>
    /// Which solution owns each item here (ADR 0046: the console's owner chips), brought up to date
    /// first as reading the changes does, so an item made since joins the preferred solution.
    /// </summary>
    public async Task<IReadOnlyList<SolutionComponent>> OwnersSyncedAsync(TenantEnvironment environment, CancellationToken ct)
    {
        await SyncOwnersAsync(environment, ct);
        return (await OwnersAsync(environment, ct)).Rows;
    }

    /// <summary>Whether <paramref name="environment"/>'s solution holds an item, by its key or (renamed) its row.</summary>
    private static Func<string, string, Guid?, bool> Owns(TenantEnvironment environment, Owners owners, bool orMain)
    {
        var mine = SolutionIdOf(environment);
        return (kind, key, id) => owners.Of(kind, key, id) is { } owner ? owner == mine : mine is null || orMain;
    }

    /// <summary>
    /// Keeps ownership in step with the environment before its changes are read: a renamed item
    /// stays its solution's, and an item made here since (in no baseline) goes to the environment's
    /// preferred solution, or to <paramref name="claimFor"/> (the tenant's id pins it to main).
    /// Never during a deployment: what it adds is the deploying solution's.
    /// </summary>
    private async Task SyncOwnersAsync(TenantEnvironment environment, CancellationToken ct, Guid? claimFor = null)
    {
        var owners = await OwnersAsync(environment, ct, tracked: true);
        var preferred = claimFor ?? environment.PreferredSolutionId;
        if (owners.Rows.Count == 0 && preferred is null) return;
        var all = await ExportAsync(environment, Owned.All, ct);
        var scope = await GitScopeAsync(environment.TenantId, ct);
        using var rls = environment.Scope();
        foreach (var row in owners.Rows)
        {
            var items = all.GetValueOrDefault(row.Kind);
            if (items?.GetValueOrDefault(row.Key) is { } item) row.ItemId ??= item.LocalId;
            else if (row.ItemId is { } id && items?.Values.FirstOrDefault(i => i.LocalId == id) is { } renamed
                     && owners.Rows.All(r => r.Kind != row.Kind || r.Key != renamed.Key))
            {
                row.Key = renamed.Key;
            }
        }
        if (preferred is { } solutionId
            && (solutionId == environment.TenantId
                || await db.SolutionEnvironments.IgnoreTenantFilter().AnyAsync(s => s.EnvironmentId == environment.Id && s.SolutionId == solutionId, ct))
            && await db.EnvironmentBaselines.IgnoreTenantFilter().AsNoTracking()
                .FirstOrDefaultAsync(b => b.EnvironmentId == environment.Id && b.SolutionId == null, ct) is { } main)
        {
            var held = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(main.ItemsJson) ?? [];
            var heldIds = IdsOf(main).Values.SelectMany(m => m.Values).ToHashSet();
            foreach (var (kind, items) in all)
            {
                foreach (var item in items.Values)
                {
                    if (!scope(kind, item.Key) || owners.Row(kind, item.Key, item.LocalId) is not null
                        || held.GetValueOrDefault(kind)?.ContainsKey(item.Key) == true || item.LocalId is { } id && heldIds.Contains(id))
                    {
                        continue;
                    }
                    db.SolutionComponents.Add(new SolutionComponent
                    {
                        Id = Guid.CreateVersion7(), TenantId = environment.TenantId, EnvironmentId = environment.Id,
                        SolutionId = solutionId, Kind = kind, Key = item.Key, ItemId = item.LocalId,
                    });
                }
            }
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Claimed at the same moment by another reader: that one stands.
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// After a solution's deployment writes: what it added or renamed is its own here, taken over
    /// from main where main had it; what it removed is no one's.
    /// </summary>
    private async Task StampOwnersAsync(TenantEnvironment target, IEnumerable<ChangeWrite> writes, CancellationToken ct)
    {
        if (SolutionIdOf(target) is not { } solutionId) return;
        using var rls = target.Scope();
        foreach (var w in writes)
        {
            var keys = new[] { w.Change.Key, w.Change.PreviousKey }.OfType<string>().ToList();
            var rows = await db.SolutionComponents.IgnoreTenantFilter()
                .Where(c => c.EnvironmentId == target.Id && c.Kind == w.Change.Kind && keys.Contains(c.Key)).ToListAsync(ct);
            var itemId = rows.Select(r => r.ItemId).FirstOrDefault(i => i is not null);
            db.SolutionComponents.RemoveRange(rows);
            if (w.Value is null) continue;
            db.SolutionComponents.Add(new SolutionComponent
            {
                Id = Guid.CreateVersion7(), TenantId = target.TenantId, EnvironmentId = target.Id,
                SolutionId = solutionId, Kind = w.Change.Kind, Key = w.Change.Key, ItemId = itemId,
            });
            await db.SaveChangesAsync(ct);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Ownership of <paramref name="keys"/> as it was in <paramref name="before"/>, for a deployment's undo.</summary>
    private async Task RestoreOwnersAsync(TenantEnvironment target, Owners before,
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>>? existed, IEnumerable<(string Kind, string Key)> keys)
    {
        if (SolutionIdOf(target) is not { } solutionId) return;
        // What the undo could not take away (an added app is switched off, never deleted) stays the
        // solution's: else main would show it as its own new work, and a retry as a conflict.
        var left = await ExportAsync(target, Owned.All, CancellationToken.None);
        using var rls = target.Scope();
        foreach (var (kind, key) in keys.Distinct())
        {
            // Bookkeeping of a deployment's undo, which the deployment's own record covers (AuditScope: no per-statement record).
            using (audit.SuppressBulkCapture())
            {
                await db.SolutionComponents.IgnoreTenantFilter().Where(c => c.EnvironmentId == target.Id && c.Kind == kind && c.Key == key)
                    .ExecuteDeleteAsync(CancellationToken.None);
            }
            if (before.Rows.FirstOrDefault(r => r.Kind == kind && r.Key == key) is { } was)
            {
                db.SolutionComponents.Add(new SolutionComponent
                {
                    Id = Guid.CreateVersion7(), TenantId = was.TenantId, EnvironmentId = was.EnvironmentId,
                    SolutionId = was.SolutionId, Kind = was.Kind, Key = was.Key, ItemId = was.ItemId,
                });
            }
            else if (existed?.GetValueOrDefault(kind)?.ContainsKey(key) != true
                     && left.GetValueOrDefault(kind)?.GetValueOrDefault(key) is { } stayed)
            {
                db.SolutionComponents.Add(new SolutionComponent
                {
                    Id = Guid.CreateVersion7(), TenantId = target.TenantId, EnvironmentId = target.Id,
                    SolutionId = solutionId, Kind = kind, Key = key, ItemId = stayed.LocalId,
                });
            }
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>The row holding <paramref name="environment"/>'s branch and head: the environment's for main, its install's for a solution.</summary>
    private async Task<IConfigBranchState> BranchRowAsync(TenantEnvironment environment, CancellationToken ct)
    {
        using var rls = environment.Scope();
        return SolutionIdOf(environment) is { } solutionId
            ? await db.SolutionEnvironments.IgnoreTenantFilter().FirstAsync(s => s.EnvironmentId == environment.Id && s.SolutionId == solutionId, ct)
            : await db.Environments.IgnoreTenantFilter().FirstAsync(e => e.Id == environment.Id, ct);
    }

    /// <summary>The repository <paramref name="environment"/>'s configuration is in: its solution's, or the configuration repository for main.</summary>
    public async Task<string> RepoNameAsync(TenantEnvironment environment, CancellationToken ct) =>
        environment.Solution is { IsMain: false } s
            ? s.RepoFullName ?? throw new EnvironmentMigrationException("environments.errors.notInGit", s.UniqueName)
            : await LaneRepoNameAsync(environment, ct);

    /// <summary><paramref name="environment"/> as it holds <paramref name="solutionId"/>; the environment itself for main (null).</summary>
    public async Task<TenantEnvironment> SolutionViewAsync(TenantEnvironment environment, Guid? solutionId, CancellationToken ct)
    {
        if (environment.Solution is not null) throw new InvalidOperationException("Pass the environment, not a solution's view of it.");
        if (solutionId is null || solutionId == environment.TenantId) return environment;
        using var rls = environment.Scope();
        var solution = await db.Solutions.IgnoreTenantFilter().AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == environment.TenantId && s.Id == solutionId, ct)
            ?? throw new EnvironmentMigrationException("environments.errors.noSuchSolution", solutionId.ToString());
        var state = await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking()
            .FirstOrDefaultAsync(s => s.EnvironmentId == environment.Id && s.SolutionId == solutionId, ct)
            ?? throw new EnvironmentMigrationException("environments.errors.solutionNotInstalled", $"{solution.UniqueName} in {environment.Name}");
        return environment.ForSolution(solution, state);
    }

    /// <summary>Every solution's view of <paramref name="environment"/> other than main's, in the order they were installed.</summary>
    public async Task<List<TenantEnvironment>> SolutionViewsAsync(TenantEnvironment environment, CancellationToken ct)
    {
        using var rls = environment.Scope();
        var states = await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking()
            .Where(s => s.EnvironmentId == environment.Id).OrderBy(s => s.InstalledAt).ToListAsync(ct);
        var ids = states.Select(s => s.SolutionId).ToList();
        var solutions = await db.Solutions.IgnoreTenantFilter().AsNoTracking()
            .Where(s => s.TenantId == environment.TenantId && ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        return [.. states.Where(s => solutions.ContainsKey(s.SolutionId)).Select(s => environment.ForSolution(solutions[s.SolutionId], s))];
    }

    /// <summary>What <paramref name="view"/>'s solution owns in its environment now, its ownership brought up to date first.</summary>
    public async Task<Dictionary<string, Dictionary<string, EnvironmentConfigItem>>> OwnedItemsAsync(TenantEnvironment view, CancellationToken ct)
    {
        await SyncOwnersAsync(view, ct);
        return await ExportAsync(view, ct);
    }

    private static readonly Regex SolutionName = new("^[a-z][a-z0-9-]{1,62}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// A new solution, made in <paramref name="environment"/> and installed there: its repository
    /// <c>{org}/{uniqueName}</c>, holding nothing yet. Items join it as they are made here while it is
    /// preferred, or are moved into it (<see cref="MoveAsync"/>).
    /// </summary>
    public async Task<Solution> CreateSolutionAsync(TenantEnvironment environment, string uniqueName, string displayName, string? description, CancellationToken ct,
        Guid? id = null, Guid? publisherId = null)
    {
        await CheckSolutionNameAsync(environment, uniqueName, ct);
        await RequireGitAsync(environment, ct);
        Tenant tenant;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(environment.TenantId))
        {
            tenant = await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == environment.TenantId.ToString(), ct);
        }
        // A site's or Functions app's repository may already have the name: the org holds them all.
        var repo = await repository.CreateSolutionRepoAsync(tenant, uniqueName, ct)
                   ?? throw new EnvironmentMigrationException("environments.errors.solutionNameTaken", uniqueName);
        var solution = new Solution
        {
            Id = id ?? Guid.CreateVersion7(), TenantId = environment.TenantId, UniqueName = uniqueName,
            DisplayName = displayName.Length > 0 ? displayName : uniqueName, Description = description, PublisherId = publisherId,
            RepoFullName = repo.FullName, RepoId = repo.Id,
        };
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(environment.TenantId))
        {
            db.Solutions.Add(solution);
            await db.SaveChangesAsync(ct);
        }
        await InstallAsync(solution, environment, ct);
        return solution;
    }

    /// <summary>Refuses a name a new solution cannot have: malformed, reserved, or the workspace's already.</summary>
    public async Task CheckSolutionNameAsync(TenantEnvironment environment, string uniqueName, CancellationToken ct)
    {
        if (!SolutionName.IsMatch(uniqueName) || uniqueName is Solution.MainName or LaneRepos.Legacy or LaneRepos.Default)
        {
            throw new EnvironmentMigrationException("environments.errors.badSolutionName", uniqueName);
        }
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(environment.TenantId))
        {
            if (await db.Solutions.IgnoreTenantFilter().AnyAsync(s => s.TenantId == environment.TenantId && s.UniqueName == uniqueName, ct))
            {
                throw new EnvironmentMigrationException("environments.errors.solutionNameTaken", uniqueName);
            }
        }
    }

    /// <summary>
    /// Installs <paramref name="solution"/> in <paramref name="environment"/>, empty: its branch
    /// there starts from the manifest alone, so a deployment from another environment brings
    /// everything the solution holds. Its pipeline there starts as the environment's own.
    /// </summary>
    public async Task<TenantEnvironment> InstallAsync(Solution solution, TenantEnvironment environment, CancellationToken ct)
    {
        if (environment.Solution is not null) throw new InvalidOperationException("Pass the environment, not a solution's view of it.");
        await RequireGitAsync(environment, ct);
        using (environment.Scope())
        {
            // Checked before git: installing again would start its branch over.
            if (await db.SolutionEnvironments.IgnoreTenantFilter().AnyAsync(s => s.EnvironmentId == environment.Id && s.SolutionId == solution.Id, ct))
            {
                throw new EnvironmentMigrationException("environments.errors.solutionInstalled", $"{solution.UniqueName} in {environment.Name}");
            }
        }
        var branch = environment.BranchName;
        await using var git = repository.Open(solution.RepoFullName!);
        // Left by an uninstall: its history stays, under a tag, and the install starts afresh (a
        // force push over it), so a deployment brings everything again.
        var left = await git.ResolveAsync(branch, ct);
        if (left is not null) await git.TagAsync($"uninstalled/{branch}/{left[..12]}", left, ct);
        var manifest = new SolutionManifest(solution.PackageId, solution.UniqueName, solution.DisplayName, null, new([], [], []), [], []).Encode();
        var sha = await git.CommitAsync(new Dictionary<string, byte[]> { [ManifestPath] = manifest }, [],
            $"{solution.DisplayName} in {environment.Name}", repository.Bot, repository.Bot, ct);
        await repository.ProtectAsync(solution.RepoFullName!, branch, ct);
        if (!(left is null
                ? await git.PushAsync(branch, sha, null, ct)
                : await repository.UnprotectedAsync(solution.RepoFullName!, branch, () => git.PushAsync(branch, sha, left, ct), ct)))
        {
            throw new EnvironmentMigrationException("environments.errors.branchMoved", branch);
        }
        var state = new SolutionEnvironment
        {
            Id = Guid.CreateVersion7(), TenantId = environment.TenantId, EnvironmentId = environment.Id, SolutionId = solution.Id,
            Branch = branch, HeadCommit = sha, PromotesFrom = [.. environment.PromotesFrom], RequiredApprovals = environment.RequiredApprovals,
            BranchSources = environment.BranchSources, AutoDeployFrom = environment.AutoDeployFrom,
        };
        using var rls = environment.Scope();
        db.SolutionEnvironments.Add(state);
        db.EnvironmentBaselines.Add(new EnvironmentBaseline
        {
            Id = Guid.NewGuid(), TenantId = environment.TenantId, EnvironmentId = environment.Id, SolutionId = solution.Id, CommitSha = sha,
            // Every kind, empty: a kind missing from a baseline is taken as it stands (BaselineAsync), which would swallow the first changes.
            ItemsJson = Serialize(_kinds.ToDictionary(k => k.Kind, _ => new Dictionary<string, JsonElement>())),
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            throw new EnvironmentMigrationException("environments.errors.solutionInstalled", $"{solution.UniqueName} in {environment.Name}");
        }
        return environment.ForSolution(solution, state);
    }

    /// <summary>The solution new items made in <paramref name="environment"/> belong to; null for main.</summary>
    /// <remarks>What was made before stays whose it was: claimed by the solution preferred until now, or pinned to main.</remarks>
    public async Task SetPreferredSolutionAsync(TenantEnvironment environment, Guid? solutionId, CancellationToken ct)
    {
        if (solutionId == environment.TenantId) solutionId = null;
        if (solutionId is not null) await SolutionViewAsync(environment, solutionId, ct);
        Guid? was;
        using (environment.Scope())
        {
            was = await db.Environments.IgnoreTenantFilter().Where(e => e.Id == environment.Id).Select(e => e.PreferredSolutionId).FirstAsync(ct);
        }
        if (was == solutionId) return;
        await SyncOwnersAsync(environment, ct, claimFor: was ?? environment.TenantId);
        using var rls = environment.Scope();
        var row = await db.Environments.IgnoreTenantFilter().FirstAsync(e => e.Id == environment.Id, ct);
        row.PreferredSolutionId = environment.PreferredSolutionId = solutionId;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Moves an item to another solution in <paramref name="environment"/> (null: main): a commit
    /// in each repository, removing it from one and adding it to the other as last committed.
    /// What was changed here and not committed stays a change, now the new owner's to commit.
    /// Elsewhere the item moves when this solution deploys it there.
    /// </summary>
    /// <summary>
    /// An item every workspace has of its own (a system role: Owner, Member): it belongs to no
    /// solution, so no package carries it into another workspace to change who may do what there.
    /// </summary>
    public static bool IsSystemItem(string kind, JsonElement? value) =>
        kind == "roles" && value is { ValueKind: JsonValueKind.Object } v
        && v.TryGetProperty("System", out var system) && system.ValueKind == JsonValueKind.True;

    public async Task MoveAsync(TenantEnvironment environment, string kind, string key, Guid? toSolutionId, string? email, CancellationToken ct)
    {
        if (toSolutionId == environment.TenantId) toSolutionId = null;
        // Only what git holds belongs to a solution (content outside Tenant.ContentInGit does not).
        if (!(await GitScopeAsync(environment.TenantId, ct))(kind, key)) throw new EnvironmentMigrationException("environments.errors.noSuchItem", $"{kind}/{key}");
        await SyncOwnersAsync(environment, ct);
        var owners = await OwnersAsync(environment, ct);
        var all = await ExportAsync(environment, Owned.All, ct);
        var localId = all.GetValueOrDefault(kind)?.GetValueOrDefault(key)?.LocalId;
        var fromId = owners.Of(kind, key, localId);
        if (fromId == toSolutionId) return;
        var from = await SolutionViewAsync(environment, fromId, ct);
        var to = await SolutionViewAsync(environment, toSolutionId, ct);
        await RequireGitAsync(from, ct);
        await RequireGitAsync(to, ct);

        var fromBase = await BaselineAsync(from, await ExportAsync(from, ct), ct);
        var toBase = await BaselineAsync(to, await ExportAsync(to, ct), ct);
        var value = fromBase.Items.GetValueOrDefault(kind)?.GetValueOrDefault(key) is { ValueKind: not JsonValueKind.Undefined } v ? v : (JsonElement?)null;
        if (value is null && all.GetValueOrDefault(kind)?.ContainsKey(key) != true)
        {
            throw new EnvironmentMigrationException("environments.errors.noSuchItem", $"{kind}/{key}");
        }
        if (toSolutionId is not null && IsSystemItem(kind, all.GetValueOrDefault(kind)?.GetValueOrDefault(key)?.Value))
        {
            throw new EnvironmentMigrationException("environments.errors.systemItem", $"{kind}/{key}");
        }

        using (environment.Scope())
        // One ownership row: the route records the move (solution.item_moved).
        using (audit.SuppressBulkCapture())
        {
            await db.SolutionComponents.IgnoreTenantFilter().Where(c => c.EnvironmentId == environment.Id && c.Kind == kind && c.Key == key)
                .ExecuteDeleteAsync(ct);
            if (toSolutionId is { } solutionId)
            {
                db.SolutionComponents.Add(new SolutionComponent
                {
                    Id = Guid.CreateVersion7(), TenantId = environment.TenantId, EnvironmentId = environment.Id,
                    SolutionId = solutionId, Kind = kind, Key = key, ItemId = localId,
                });
            }
        }
        if (value is null)
        {
            // Never committed: only whose change it is moves.
            using var rls = environment.Scope();
            await db.SaveChangesAsync(ct);
            return;
        }
        var author = email is null ? ((string, string)?)null : (email, email);
        var toName = to.Solution?.UniqueName ?? Solution.MainName;
        var fromName = from.Solution?.UniqueName ?? Solution.MainName;
        Set(fromBase.Items, kind, key, null);
        Store(fromBase.Row, fromBase.Items, all);
        await using (var git = await OpenGitAsync(from, ct))
        {
            await CommitToBranchAsync(from, git, fromBase.Items, [], $"Move {kind}/{key} to {toName}", author, [], ct);
        }
        Set(toBase.Items, kind, key, value);
        Store(toBase.Row, toBase.Items, all);
        await using (var git = await OpenGitAsync(to, ct))
        {
            await CommitToBranchAsync(to, git, toBase.Items, [], $"Move {kind}/{key} from {fromName}", author, [], ct);
        }
        using (environment.Scope())
        {
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>The prefix of the view's solution's publisher; empty for main or a solution without one.</summary>
    private async Task<string> PrefixAsync(TenantEnvironment environment, CancellationToken ct)
    {
        if (environment.Solution is not { IsMain: false, PublisherId: { } publisherId }) return "";
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(environment.TenantId))
        {
            return await db.Publishers.IgnoreTenantFilter().AsNoTracking().Where(p => p.TenantId == environment.TenantId && p.Id == publisherId)
                .Select(p => p.Prefix).FirstOrDefaultAsync(ct) ?? "";
        }
    }

    /// <summary>
    /// ADR 0045 S5: what a solution with a publisher adds starts with its prefix. Only additions:
    /// items it took over or was given keep the names they had.
    /// </summary>
    private async Task RequirePrefixAsync(TenantEnvironment environment, IEnumerable<ConfigChange> changes, CancellationToken ct)
    {
        var prefix = await PrefixAsync(environment, ct);
        if (prefix.Length == 0) return;
        if (changes.FirstOrDefault(c => c.Op == "add" && !SolutionPrefix.Carries(prefix, c.Kind, c.Key)) is { } bare)
        {
            throw new EnvironmentMigrationException("environments.errors.prefixRequired", SolutionPrefix.Suggest(prefix, bare.Kind, bare.Key));
        }
    }

    /// <summary>
    /// What <paramref name="view"/>'s solution needs from outside itself, for <paramref name="items"/>
    /// about to be committed (ADR 0045 S3): written as its manifest with every commit.
    /// </summary>
    private async Task<SolutionManifest> ManifestAsync(TenantEnvironment view, Dictionary<string, Dictionary<string, JsonElement>> items, CancellationToken ct)
    {
        var solution = view.Solution!;
        var owners = await OwnersAsync(view, ct);
        var required = new List<SolutionManifest.RequiredItem>();
        var variables = new HashSet<SolutionManifest.Variable>();
        foreach (var (kindName, entries) in items)
        {
            if (_kinds.FirstOrDefault(k => k.Kind == kindName) is not { } kind) continue;
            foreach (var (key, value) in entries)
            {
                foreach (var (secret, name) in ConfigVariables.Names(value.GetRawText())) variables.Add(new(name, secret));
                foreach (var need in ConfigTree.ReferencesOf(kind, key, value).Where(r => !r.Optional))
                {
                    if (items.GetValueOrDefault(need.Kind)?.ContainsKey(need.Key) == true) continue;
                    required.Add(new(need.Kind, need.Key, owners.Of(need.Kind, need.Key, null)));
                }
            }
        }
        var ids = required.Select(r => r.Solution).OfType<Guid>().Distinct().ToList();
        List<SolutionManifest.RequiredSolution> solutions;
        string? version;
        SolutionManifest.PublisherInfo? publisher = null;
        using (view.Scope())
        {
            if (solution.PublisherId is { } publisherId)
            {
                publisher = await db.Publishers.IgnoreTenantFilter().AsNoTracking().Where(p => p.TenantId == view.TenantId && p.Id == publisherId)
                    .Select(p => new SolutionManifest.PublisherInfo(p.UniqueName, p.DisplayName, p.Prefix)).FirstOrDefaultAsync(ct);
            }
            solutions = await db.Solutions.IgnoreTenantFilter().AsNoTracking().Where(s => s.TenantId == view.TenantId && ids.Contains(s.Id))
                .OrderBy(s => s.UniqueName).Select(s => new SolutionManifest.RequiredSolution(s.Id, s.UniqueName)).ToListAsync(ct);
            version = await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking()
                .Where(s => s.EnvironmentId == view.Id && s.SolutionId == solution.Id).Select(s => s.Version).FirstOrDefaultAsync(ct);
        }
        // ADR 0047: "id", or "id@>=x.y.z" when its apps run a version past the first.
        var plugins = (items.GetValueOrDefault("plugins") ?? []).Values
            .Select(v => (Id: v.TryGetProperty("PluginId", out var p) ? p.GetString() : null,
                Version: v.TryGetProperty("Version", out var ver) ? ver.GetString() : null))
            .Where(p => p.Id is not null)
            .GroupBy(p => p.Id!)
            .Select(g => g.Select(p => p.Version).OfType<string>().Where(v => PluginVersions.TryParse(v, out _))
                .Order(Comparer<string>.Create(PluginVersions.Compare)).LastOrDefault() is { } min && !PluginVersions.IsInitial(min)
                ? SolutionManifest.RequiredPlugin(g.Key, min) : g.Key);
        var links = (items.GetValueOrDefault("links") ?? []).Keys.Select(k => k.Split('/', 3)).Where(p => p.Length == 3)
            .Select(p => new SolutionManifest.LinkReference(p[1], p[0]));
        return new SolutionManifest(solution.PackageId, solution.UniqueName, solution.DisplayName, version,
            new([.. plugins.Distinct().Order(StringComparer.Ordinal)], solutions,
                [.. required.Distinct().OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Key, StringComparer.Ordinal)]),
            SolutionManifest.Describe(variables.OrderBy(v => v.Name, StringComparer.Ordinal), solution.VariablesJson),
            [.. links.Distinct().OrderBy(l => l.Name, StringComparer.Ordinal).ThenBy(l => l.Kind, StringComparer.Ordinal)]) { Publisher = publisher };
    }

    /// <summary>The files of a commit that are not items (<c>.dcms/</c>): kept by every commit made on top of it.</summary>
    private static async Task CarryMetaAsync(ConfigRepoGit git, string from, IDictionary<string, byte[]> files, CancellationToken ct)
    {
        foreach (var (path, bytes) in await git.ReadTreeAsync(from, ct))
        {
            if (path.StartsWith(".dcms/", StringComparison.Ordinal)) files[path] = bytes;
        }
    }
}
