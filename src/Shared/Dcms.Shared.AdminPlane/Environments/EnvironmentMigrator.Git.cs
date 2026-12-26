using System.Text.Json;
using Dcms.AdminApi.Environments.Config;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC1.3: a workspace's configuration moves into its configuration repository, each
/// environment onto its own branch, with history laid so that git says exactly what the database
/// did: for every environment E taking deployments from U, the merge base of U and E is U's
/// configuration with what E has not yet taken from U undone, and U's branch replays each of
/// those migrations from there as a commit. A three-way merge then finds the same pending changes
/// — and E's own differences as its own — that the migrations did.
/// </summary>
public sealed partial class EnvironmentMigrator
{
    /// <param name="Blockers">Why the workspace cannot be converted now; empty when it can.</param>
    /// <param name="Environments">Each environment, its branch and how many migrations it still offers each one it deploys to.</param>
    public sealed record ConversionPlan(IReadOnlyList<string> Blockers, IReadOnlyList<ConversionBranch> Environments);

    public sealed record ConversionBranch(Guid Id, string Name, string Branch, IReadOnlyDictionary<string, int> PendingTo);

    private sealed record ConversionInput(
        List<TenantEnvironment> Environments,
        Dictionary<Guid, Dictionary<string, Dictionary<string, JsonElement>>> Baselines,
        Dictionary<(string Kind, string Key), string> Labels,
        Dictionary<(Guid Source, Guid Target), List<EnvironmentMigration>> Pending,
        List<TenantEnvironment> Order);

    /// <summary>What converting the workspace would do, and what stands in its way.</summary>
    public async Task<ConversionPlan> PlanConversionAsync(Guid tenantId, CancellationToken ct)
    {
        var (blockers, input) = await ConversionInputAsync(tenantId, ct);
        return new ConversionPlan(blockers, input?.Environments.Select(e => new ConversionBranch(e.Id, e.Name, e.BranchName,
            input.Pending.Where(p => p.Key.Source == e.Id)
                .ToDictionary(p => input.Environments.First(t => t.Id == p.Key.Target).Name, p => p.Value.Count))).ToList() ?? []);
    }

    /// <summary>
    /// Converts the workspace: writes every environment's branch, pushes them, and records each
    /// environment's head. Idempotent until it finishes: a run that stopped partway starts over,
    /// moving branches it had pushed; once <see cref="Tenant.GitConfigAt"/> is set it does nothing.
    /// </summary>
    public async Task<bool> ConvertAsync(Guid tenantId, ConfigRepository repository, CancellationToken ct)
    {
        // Before anything is read: reading makes baselines that are missing, and a conversion that
        // cannot reach git must leave the workspace as it found it.
        if (!repository.Enabled) throw new EnvironmentMigrationException("environments.errors.cannotConvert", "git is not configured on this platform");
        Tenant tenant;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId))
        {
            tenant = await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId.ToString(), ct);
        }
        if (tenant.GitConfigAt is not null) return false;
        var (blockers, input) = await ConversionInputAsync(tenantId, ct);
        if (blockers.Count > 0) throw new EnvironmentMigrationException("environments.errors.cannotConvert", string.Join("; ", blockers));

        var fullName = await repository.EnsureAsync(tenant, input!.Environments, ct);
        await using var git = repository.Open(fullName);
        var tree = await TreeAsync(tenantId, ct);
        var layout = new ConfigLayout();
        var bot = repository.Bot;
        Task<string> Commit(Dictionary<string, Dictionary<string, JsonElement>> items, IReadOnlyList<string> parents, string message,
            (string, string)? author = null) =>
            git.CommitAsync(tree.Encode(Items(items, input.Labels), layout), parents, message, author ?? bot, bot, ct);

        var forks = new Dictionary<(Guid Source, Guid Target), (string Commit, Dictionary<string, Dictionary<string, JsonElement>> Tree)>();
        var tips = new Dictionary<Guid, string>();
        foreach (var x in input.Order)
        {
            var mine = input.Baselines[x.Id];
            // Where x is a source: from each fork its target holds, the migrations it still offers that target.
            var lines = new List<string>();
            foreach (var target in Targets(input.Environments, x))
            {
                var (commit, items) = forks[(x.Id, target.Id)];
                var state = Copy(items);
                foreach (var migration in input.Pending[(x.Id, target.Id)])
                {
                    foreach (var change in Changes(migration)) Set(state, change, change.After);
                    var message = migration.Description is { Length: > 0 } d ? $"{migration.Name}\n\n{d}" : migration.Name;
                    commit = await Commit(state, [commit], message,
                        migration.AuthorEmail is { } email ? (email, email) : null);
                }
                lines.Add(commit);
            }
            string? head = lines.Count switch
            {
                0 => null,
                1 => lines[0],
                _ => await Commit(mine, lines, $"{x.Name}: the lines it deploys from, joined"),
            };
            // Where x is a target: a fork point for each source, from which that source's branch goes on.
            // Each joins x's tip as another parent, never x's own line: a fork holds the source's values
            // (its code commits, among others), and x's own targets read x's line, which must hold x's.
            var forkCommits = new List<string>();
            foreach (var source in Sources(input.Environments, x))
            {
                var fork = Copy(input.Baselines[source.Id]);
                foreach (var migration in Enumerable.Reverse(input.Pending[(source.Id, x.Id)]))
                {
                    foreach (var change in Enumerable.Reverse(Changes(migration))) Set(fork, change.Inverse(), change.Before);
                }
                var forkCommit = await Commit(fork, head is null ? [] : [head], $"{source.Name} as {x.Name} last took it");
                forks[(source.Id, x.Id)] = (forkCommit, fork);
                forkCommits.Add(forkCommit);
            }
            List<string> parents = [.. head is null ? [] : new[] { head }, .. forkCommits];
            tips[x.Id] = await Commit(mine, parents, $"{x.Name} as it was deployed when its configuration moved to git");
        }

        foreach (var x in input.Environments)
        {
            var branch = x.BranchName;
            var current = await git.ResolveAsync(branch, ct);
            // A branch an earlier conversion pushed moves to the new history: a force push, which a
            // protected branch takes from nobody.
            var pushed = current is null || current == tips[x.Id]
                ? await git.PushAsync(branch, tips[x.Id], current, ct)
                : await repository.UnprotectedAsync(fullName, branch, () => git.PushAsync(branch, tips[x.Id], current, ct), ct);
            if (!pushed)
            {
                throw new EnvironmentMigrationException("environments.errors.branchMoved", branch);
            }
        }

        // The database learns where each environment is, all at once.
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId))
        {
            foreach (var x in input.Environments)
            {
                var row = await db.Environments.IgnoreTenantFilter().FirstAsync(e => e.Id == x.Id, ct);
                row.Branch ??= x.Name;
                row.HeadCommit = tips[x.Id];
                row.CodeBranch ??= x.IsProduction ? Sites.Git.SiteGitService.ReleaseBranch : $"env/{x.Name}";
                if (x.ForkedFrom is { } from && forks.TryGetValue((x.Id, from), out var fork)) row.ForkCommit = fork.Commit;
                // An environment's baseline is seen, and so saved, only in its own scope.
                using (x.Scope())
                {
                    var baseline = await db.EnvironmentBaselines.IgnoreTenantFilter().FirstAsync(b => b.EnvironmentId == x.Id, ct);
                    baseline.CommitSha = tips[x.Id];
                    await db.SaveChangesAsync(ct);
                }
            }
            var t = await db.Tenants.FirstAsync(r => r.Id == tenantId.ToString(), ct);
            t.GitConfigAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return true;
    }

    private async Task<(List<string> Blockers, ConversionInput? Input)> ConversionInputAsync(Guid tenantId, CancellationToken ct)
    {
        List<TenantEnvironment> environments;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId))
        {
            environments = await db.Environments.IgnoreTenantFilter().AsNoTracking()
                .Where(e => e.TenantId == tenantId).OrderBy(e => e.Order).ToListAsync(ct);
        }
        var blockers = environments.Where(e => !e.IsReady).Select(e => $"{e.Name} is still being set up").ToList();
        foreach (var dup in environments.GroupBy(e => e.BranchName, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            blockers.Add($"{string.Join(", ", dup.Select(e => e.Name))} would follow the same branch {dup.Key}");
        }
        if (blockers.Count > 0) return (blockers, null);

        var baselines = new Dictionary<Guid, Dictionary<string, Dictionary<string, JsonElement>>>();
        var labels = new Dictionary<(string, string), string>();
        var histories = new Dictionary<Guid, List<EnvironmentMigration>>();
        foreach (var e in environments)
        {
            var current = await ExportAsync(e, ct);
            baselines[e.Id] = (await BaselineAsync(e, current, ct)).Items;
            foreach (var (kind, items) in current)
            {
                foreach (var item in items.Values.Where(i => i.Label is not null)) labels[(kind, item.Key)] = item.Label!;
            }
            using (e.Scope())
            {
                histories[e.Id] = await db.EnvironmentMigrations.IgnoreTenantFilter().AsNoTracking()
                    .Where(m => m.EnvironmentId == e.Id && m.RolledBackAt == null).OrderBy(m => m.Order).ToListAsync(ct);
            }
        }
        var pending = new Dictionary<(Guid, Guid), List<EnvironmentMigration>>();
        foreach (var target in environments)
        {
            var applied = histories[target.Id].Select(m => m.MigrationId).ToHashSet();
            foreach (var source in Sources(environments, target))
            {
                pending[(source.Id, target.Id)] = histories[source.Id]
                    .Where(m => (!source.MergesOwnChangesOnly || m.OriginEnvironmentId == source.Id) && !applied.Contains(m.MigrationId))
                    .ToList();
            }
        }
        // Each environment after every one it deploys to: a source's branch starts from forks its targets hold.
        var order = new List<TenantEnvironment>();
        var placed = new HashSet<Guid>();
        while (order.Count < environments.Count)
        {
            var next = environments.Where(e => !placed.Contains(e.Id) && Targets(environments, e).All(t => placed.Contains(t.Id))).ToList();
            if (next.Count == 0)
            {
                return ([$"deployments go round in a circle between {string.Join(", ", environments.Where(e => !placed.Contains(e.Id)).Select(e => e.Name))}"], null);
            }
            foreach (var e in next)
            {
                order.Add(e);
                placed.Add(e.Id);
            }
        }
        return (blockers, new ConversionInput(environments, baselines, labels, pending, order));
    }

    /// <summary>The environments <paramref name="e"/> deploys to.</summary>
    private static IEnumerable<TenantEnvironment> Targets(List<TenantEnvironment> all, TenantEnvironment e) =>
        all.Where(t => t.Id != e.Id && t.PromotesFrom.Contains(e.Id));

    /// <summary>The environments <paramref name="e"/> takes deployments from.</summary>
    private static IEnumerable<TenantEnvironment> Sources(List<TenantEnvironment> all, TenantEnvironment e) =>
        all.Where(s => s.Id != e.Id && e.PromotesFrom.Contains(s.Id));

    private static Dictionary<string, Dictionary<string, JsonElement>> Copy(Dictionary<string, Dictionary<string, JsonElement>> items) =>
        items.ToDictionary(k => k.Key, k => new Dictionary<string, JsonElement>(k.Value, StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>Items as the file tree takes them: only kinds registered here, each with the label it is known by.</summary>
    private Dictionary<string, Dictionary<string, EnvironmentConfigItem>> Items(
        Dictionary<string, Dictionary<string, JsonElement>> items, Dictionary<(string, string), string> labels) =>
        _kinds.Where(k => items.ContainsKey(k.Kind)).ToDictionary(
            k => k.Kind,
            k => items[k.Kind].ToDictionary(i => i.Key,
                i => new EnvironmentConfigItem(i.Key, i.Value) { Label = labels.GetValueOrDefault((k.Kind, i.Key)) }, StringComparer.Ordinal),
            StringComparer.Ordinal);

    // ---------- the git engine (GC1.4 - GC2.5): an environment with a HeadCommit is git's ----------

    /// <summary>Whether <paramref name="environment"/>'s configuration is held in git (its workspace converted).</summary>
    public static bool InGit(TenantEnvironment environment) => environment.HeadCommit is not null;

    /// <summary>
    /// Deployments happen in git only (GC2.6): an environment whose workspace has not moved there
    /// yet -- created a moment ago, its conversion queued -- is refused, not served by another engine.
    /// Its head is read again first: the object may come from a cache (30 s per process) or from
    /// before a cut made in another process, and git would then offer what that head held.
    /// </summary>
    private async Task RequireGitAsync(TenantEnvironment environment, CancellationToken ct)
    {
        await FreshHeadAsync(environment, ct);
        if (!InGit(environment)) throw new EnvironmentMigrationException("environments.errors.notInGit", environment.Name);
    }

    private async Task FreshHeadAsync(TenantEnvironment environment, CancellationToken ct)
    {
        using var rls = environment.Scope();
        var solutionId = SolutionIdOf(environment);
        var now = solutionId is null
            ? await db.Environments.IgnoreTenantFilter().AsNoTracking()
                .Where(e => e.Id == environment.Id).Select(e => new { e.HeadCommit, e.ForkCommit }).FirstOrDefaultAsync(ct)
            : await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking()
                .Where(e => e.EnvironmentId == environment.Id && e.SolutionId == solutionId).Select(e => new { e.HeadCommit, e.ForkCommit }).FirstOrDefaultAsync(ct);
        // An outside branch offered as a source (BranchSourceAsync) has no row: its head is the branch's.
        if (now is not null) (environment.HeadCommit, environment.ForkCommit) = (now.HeadCommit, now.ForkCommit);
    }

    /// <summary>A deterministic id for a commit, where the console and the history speak of migrations by id.</summary>
    public static Guid IdOf(string sha) => new(Convert.FromHexString(sha[..32]));

    private async Task<ConfigRepoGit> OpenGitAsync(TenantEnvironment environment, CancellationToken ct) =>
        repository.Open(await RepoNameAsync(environment, ct));

    /// <summary>
    /// A service lane's repository, made with its first stage (ADR 0048), named after the lane. A
    /// workspace not converted yet keeps every lane in its one repository until it is.
    /// </summary>
    private async Task EnsureLaneRepoAsync(TenantEnvironment environment, CancellationToken ct)
    {
        if (environment.Lane == environment.TenantId || environment.Solution is { IsMain: false }) return;
        EnvironmentLane? lane;
        Tenant? tenant;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(environment.TenantId))
        {
            var id = environment.Lane;
            lane = await db.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking()
                .FirstOrDefaultAsync(l => l.TenantId == environment.TenantId && l.Id == id, ct);
            tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == environment.TenantId.ToString(), ct);
        }
        if (lane is null || lane.RepoFullName is not null || tenant?.LaneReposAt is null) return;
        await repository.EnsureLaneAsync(tenant, lane, LaneRepos.Slug(lane.Name), [], ct);
    }

    /// <summary>
    /// The configuration repository of <paramref name="environment"/>'s lane (ADR 0048); the
    /// workspace's for a lane that has none yet (its branches are still there, as before lanes had repositories).
    /// </summary>
    public async Task<string> LaneRepoNameAsync(TenantEnvironment environment, CancellationToken ct)
    {
        string? fullName;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(environment.TenantId))
        {
            var lane = environment.Lane;
            fullName = await db.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking()
                           .Where(l => l.TenantId == environment.TenantId && l.Id == lane).Select(l => l.RepoFullName).FirstOrDefaultAsync(ct)
                       ?? await db.Tenants.AsNoTracking().Where(t => t.Id == environment.TenantId.ToString())
                           .Select(t => t.ConfigRepoFullName).FirstOrDefaultAsync(ct);
        }
        return fullName ?? throw new EnvironmentMigrationException("environments.errors.cannotConvert", "no configuration repository");
    }

    /// <summary>
    /// ADR 0044 GC4.3: an environment that needs approvals deploys only what a deploy request shows,
    /// approved: the open request from the source's branch, its head the very commit deployed, with
    /// <see cref="TenantEnvironment.RequiredApprovals"/> approvals on that commit from distinct members
    /// who may deploy here -- the deployer not among them.
    /// </summary>
    private async Task RequireApprovalsAsync(TenantEnvironment target, TenantEnvironment source, string upTo, EnvironmentApplier applier, CancellationToken ct)
    {
        var users = await repository.ApproversAsync(await RepoNameAsync(target, ct), source.BranchName, target.BranchName, upTo, ct);
        var approved = 0;
        // Each still a member who may deploy here, now; the deployer does not approve their own deployment.
        foreach (var user in users.Where(u => u != applier.UserId))
        {
            using var scope = target.Scope();
            if ((await permissions.GetPermissionsAsync(target.TenantId, user, ct)).Contains(Dcms.Shared.Security.PlatformPermissions.EnvironmentsPromote))
            {
                approved++;
            }
        }
        if (approved < target.RequiredApprovals)
        {
            throw new EnvironmentMigrationException("environments.errors.needsApproval", $"{approved}/{target.RequiredApprovals}");
        }
    }

    /// <summary>
    /// ADR 0044 GC4.3: a configuration branch that is not an environment's, as the source a deployment
    /// into <paramref name="target"/> takes from -- its head as the source's head, so pending, review,
    /// vouching, all-or-nothing and the merge commit work as between environments. This is the one
    /// way a commit pushed from outside reaches an environment, so it is the gate: the branch must be
    /// one <paramref name="target"/> takes from (<see cref="TenantEnvironment.BranchSources"/>), and
    /// every commit it brings must have passed its check (<see cref="ConfigPushValidator"/>).
    /// </summary>
    /// <param name="package">
    /// A solution package's branch (ADR 0045 S4), which the platform made for an import or uninstall
    /// that was checked and agreed to: taken whatever the environment's branch sources say. Only the
    /// server sets it, never a request.
    /// </param>
    public async Task<TenantEnvironment> BranchSourceAsync(TenantEnvironment target, string branch, CancellationToken ct, bool package = false)
    {
        if (!InGit(target)) throw new EnvironmentMigrationException("environments.errors.notInGit");
        if (!BranchPatterns.IsBranchName(branch)
            || !(package ? branch.StartsWith(SolutionPackages.BranchPrefix, StringComparison.Ordinal) && target.Solution is { IsMain: false } : BranchPatterns.Matches(target.BranchSources, branch)))
        {
            throw new EnvironmentMigrationException("environments.errors.branchNotSource", branch);
        }
        List<string> environmentBranches;
        var solutionId = SolutionIdOf(target);
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId))
        {
            environmentBranches = solutionId is null
                ? (await db.Environments.IgnoreTenantFilter().AsNoTracking().Where(e => e.TenantId == target.TenantId).ToListAsync(ct))
                    .Select(e => e.BranchName).ToList()
                : await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking()
                    .Where(e => e.TenantId == target.TenantId && e.SolutionId == solutionId && e.Branch != null).Select(e => e.Branch!).ToListAsync(ct);
        }
        if (environmentBranches.Contains(branch)) throw new EnvironmentMigrationException("environments.errors.branchNotSource", branch);
        // A package's commits were made elsewhere, under its own rules: checked, but not held to this publisher's prefix.
        return await RefSourceAsync(target, branch, "refs/heads/" + branch, ct, prefixed: !package);
    }

    /// <summary>
    /// ADR 0045 part 2: a version of the target's solution (its <c>v{version}</c> tag) as the source
    /// of a deployment. A version is made from what one of the solution's environments held, by
    /// production's managers, so any environment holding the solution may take it; its commits are
    /// checked again all the same.
    /// </summary>
    public async Task<TenantEnvironment> VersionSourceAsync(TenantEnvironment target, string version, CancellationToken ct)
    {
        if (!InGit(target)) throw new EnvironmentMigrationException("environments.errors.notInGit");
        if (target.Solution is not { IsMain: false }) throw new EnvironmentMigrationException("environments.errors.mainNotPackaged");
        return await RefSourceAsync(target, "v" + version, await VersionRefAsync(target, version, ct), ct);
    }

    /// <summary>
    /// The commit a version of the view's solution names: its <c>solution_versions</c> row, made by
    /// the version job, not the tag (anyone who may push can move a tag). A version made before
    /// that table (ADR 0045 S4) has only its tag.
    /// </summary>
    public async Task<string> VersionRefAsync(TenantEnvironment view, string version, CancellationToken ct)
    {
        var parsed = SolutionPackages.ParseVersion(version) ?? throw new EnvironmentMigrationException("environments.errors.badVersion", version);
        var solutionId = view.Solution is { IsMain: false } s ? s.Id : throw new EnvironmentMigrationException("environments.errors.mainNotPackaged");
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(view.TenantId))
        {
            var rows = await db.SolutionVersions.IgnoreTenantFilter().AsNoTracking()
                .Where(v => v.TenantId == view.TenantId && v.SolutionId == solutionId).Select(v => new { v.Version, v.CommitSha }).ToListAsync(ct);
            if (rows.FirstOrDefault(r => SolutionPackages.ParseVersion(r.Version) == parsed) is { } row) return row.CommitSha;
        }
        return "refs/tags/v" + parsed;
    }

    /// <summary>
    /// Part 2 (<c>dcms config validate</c>, <c>diff</c>): what is wrong with a working tree as a push
    /// would be checked, and, when it reads, what it changes against what the view's branch holds.
    /// </summary>
    public async Task<(List<string> Problems, List<ConfigChange> Changes)> CheckFilesAsync(TenantEnvironment view, IReadOnlyDictionary<string, byte[]> files, CancellationToken ct)
    {
        var tree = new ConfigTree(_kinds);
        var problems = ConfigPushValidator.Problems(tree, files);
        if (!InGit(view) || problems.Count > 0) return (problems, []);
        await using var git = repository.Open(await RepoNameAsync(view, ct));
        var head = ItemsOf(await ReadCommitAsync(git, view.HeadCommit!, view.TenantId, ct));
        var after = ItemsOf(tree.Decode(files));
        return (problems, Diff(
            head.ToDictionary(k => k.Key, k => k.Value.ToDictionary(i => i.Key, i => i.Value.Value, StringComparer.Ordinal), StringComparer.Ordinal),
            after,
            head.ToDictionary(k => k.Key, k => k.Value.Where(i => i.Value.LocalId is not null)
                .ToDictionary(i => i.Key, i => i.Value.LocalId!.Value, StringComparer.Ordinal), StringComparer.Ordinal)));
    }

    /// <summary>The heads of the view's solution's environment branches: what only the platform writes.</summary>
    private async Task<List<string>> EnvironmentHeadsAsync(TenantEnvironment view, ConfigRepoGit git, CancellationToken ct)
    {
        if (view.Solution is not { IsMain: false } solution) return [];
        var refs = await git.ListRefsAsync("heads", ct);
        List<TenantEnvironment> environments;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(view.TenantId))
        {
            environments = await db.Environments.IgnoreTenantFilter().AsNoTracking().Where(e => e.TenantId == view.TenantId).ToListAsync(ct);
        }
        var heads = new List<string>();
        foreach (var e in environments)
        {
            // A solution's installs are visible in their environment's scope only.
            using var scope = Dcms.Shared.Data.Rls.RlsScope.Environment(view.TenantId, e.Id);
            var state = await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking()
                .FirstOrDefaultAsync(r => r.EnvironmentId == e.Id && r.SolutionId == solution.Id, ct);
            if (state is not null && refs.TryGetValue(state.Branch ?? e.Branch ?? e.Name, out var head)) heads.Add(head);
        }
        return heads;
    }

    private static async Task<bool> HeldByAnyAsync(ConfigRepoGit git, string sha, IEnumerable<string> heads, CancellationToken ct)
    {
        foreach (var head in heads)
        {
            if (await git.MergeBaseAsync(sha, head, ct) == sha) return true;
        }
        return false;
    }

    /// <summary>A ref of the target's repository as a deployment source, every commit it could apply checked.</summary>
    private async Task<TenantEnvironment> RefSourceAsync(TenantEnvironment target, string branch, string refName, CancellationToken ct, bool prefixed = true)
    {
        var fullName = await RepoNameAsync(target, ct);
        await using var git = repository.Open(fullName);
        var tip = await git.ResolveAsync(refName, ct) ?? throw new EnvironmentMigrationException("environments.errors.noSuchBranch", branch);
        var @base = await git.MergeBaseAsync(tip, target.HeadCommit!, ct);
        // Every commit the deployment could apply is checked here, again: all of base..tip, not one
        // parent line, since pending follows whichever parent of a merge leads back to the base
        // (MainLine). The dcms/validate status says the same to people, but anyone who may push can
        // also set it.
        var tree = new ConfigTree(_kinds);
        // Part 2: what a commit pushed from outside adds carries the publisher's prefix, as a commit made here must
        // (RequirePrefixAsync). The platform's own commits are those its environment branches hold, which only it writes.
        var prefix = prefixed ? await PrefixAsync(target, ct) : "";
        var platformHeads = prefix.Length == 0 ? [] : await EnvironmentHeadsAsync(target, git, ct);
        foreach (var c in await git.LogAsync(@base is null ? tip : $"{@base}..{tip}", ct))
        {
            var files = await git.ReadTreeAsync(c.Sha, ct);
            if (ConfigPushValidator.Problems(tree, files) is [var first, ..])
            {
                throw new EnvironmentMigrationException("environments.errors.notChecked", $"{c.Sha[..12]} {c.Subject}: {first}");
            }
            if (prefix.Length == 0 || await HeldByAnyAsync(git, c.Sha, platformHeads, ct)) continue;
            var parent = c.Parents.Count == 0 ? [] : tree.Decode(await git.ReadTreeAsync(c.Parents[0], ct)).Items;
            if (ConfigPushValidator.Unprefixed(parent, tree.Decode(files).Items, prefix).FirstOrDefault() is { } bare)
            {
                throw new EnvironmentMigrationException("environments.errors.prefixRequired", bare);
            }
        }
        var source = new TenantEnvironment
        {
            Id = BranchPatterns.IdOf(branch), TenantId = target.TenantId, Name = branch, Branch = branch, HeadCommit = tip,
            Purpose = EnvironmentPurpose.Feature,
        };
        return target.Solution is { IsMain: false } solution
            ? source.ForSolution(solution, new SolutionEnvironment { Branch = branch, HeadCommit = tip })
            : source;
    }

    /// <summary>
    /// A commit's items by kind, every kind in registration order (a kind with no file left is there,
    /// empty, so a diff shows its removals), each carrying its file's id: the same id under a new key
    /// is a rename.
    /// </summary>
    private Dictionary<string, Dictionary<string, EnvironmentConfigItem>> ItemsOf(ConfigTreeRead read) =>
        _kinds.ToDictionary(k => k.Kind, k => (read.Items.GetValueOrDefault(k.Kind) ?? []).ToDictionary(i => i.Key,
            i => i.Value with { LocalId = read.Layout.Ids.GetValueOrDefault((k.Kind, i.Key)) }, StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>
    /// ADR 0045 part 2: what changed between two refs of the view's repository, item by item: two
    /// versions (tags), or a commit and its first parent when <paramref name="fromRef"/> is null.
    /// </summary>
    public async Task<List<ConfigChange>> CompareAsync(TenantEnvironment view, string? fromRef, string toRef, CancellationToken ct)
    {
        if (!InGit(view)) throw new EnvironmentMigrationException("environments.errors.notInGit");
        await using var git = repository.Open(await RepoNameAsync(view, ct));
        var to = await git.ResolveAsync(toRef, ct) ?? throw new EnvironmentMigrationException("environments.errors.noSuchBranch", toRef);
        var from = fromRef is null
            ? await git.ResolveAsync(to + "^", ct)
            : await git.ResolveAsync(fromRef, ct) ?? throw new EnvironmentMigrationException("environments.errors.noSuchBranch", fromRef);
        var after = ItemsOf(await ReadCommitAsync(git, to, view.TenantId, ct));
        if (from is null) return Diff([], after);
        var parent = ItemsOf(await ReadCommitAsync(git, from, view.TenantId, ct));
        return Diff(
            parent.ToDictionary(k => k.Key, k => k.Value.ToDictionary(i => i.Key, i => i.Value.Value, StringComparer.Ordinal), StringComparer.Ordinal),
            after,
            parent.ToDictionary(k => k.Key, k => k.Value.Where(i => i.Value.LocalId is not null)
                .ToDictionary(i => i.Key, i => i.Value.LocalId!.Value, StringComparer.Ordinal), StringComparer.Ordinal));
    }

    /// <summary>A commit's configuration, decoded; a broken file is an error here, not a silent gap.</summary>
    private async Task<ConfigTreeRead> ReadCommitAsync(ConfigRepoGit git, string sha, Guid tenantId, CancellationToken ct)
    {
        var read = (await TreeAsync(tenantId, ct)).Decode(await git.ReadTreeAsync(sha, ct));
        if (read.Errors.Count > 0) throw new EnvironmentMigrationException("environments.errors.badCommit", $"{sha[..12]}: {read.Errors[0]}");
        return read;
    }

    /// <summary>
    /// A new commit on <paramref name="environment"/>'s branch holding <paramref name="items"/>, pushed
    /// only while the branch is still at the head this environment knows; the environment and its
    /// baseline row (tracked, saved by the caller) then name it.
    /// </summary>
    private async Task<string> CommitToBranchAsync(TenantEnvironment environment, ConfigRepoGit git,
        Dictionary<string, Dictionary<string, JsonElement>> items, IReadOnlyList<string> extraParents, string message,
        (string Name, string Email)? author, IEnumerable<ConfigChange> renames, CancellationToken ct)
    {
        var head = environment.HeadCommit!;
        var read = await ReadCommitAsync(git, head, environment.TenantId, ct);
        // A renamed item keeps its id, so it keeps its file.
        foreach (var r in renames.Where(r => r.PreviousKey is not null))
        {
            if (read.Layout.Ids.TryGetValue((r.Kind, r.PreviousKey!), out var id)) read.Layout.Ids[(r.Kind, r.Key)] = id;
        }
        var labels = read.Items.SelectMany(k => k.Value.Values.Where(i => i.Label is not null).Select(i => ((k.Key, i.Key), i.Label!)))
            .ToDictionary(x => x.Item1, x => x.Item2);
        var files = (await TreeAsync(environment.TenantId, ct)).Encode(Items(items, labels), read.Layout);
        await CarryMetaAsync(git, head, files, ct);
        if (environment.Solution is { IsMain: false }) files[ManifestPath] = (await ManifestAsync(environment, items, ct)).Encode();
        var sha = await git.CommitAsync(files, [head, .. extraParents], message, author ?? repository.Bot, repository.Bot, ct);
        if (!await git.PushAsync(environment.BranchName, sha, head, ct))
        {
            throw new EnvironmentMigrationException("environments.errors.branchMoved", environment.BranchName);
        }
        await MoveHeadAsync(environment, sha, ct, git);
        return sha;
    }

    private static bool SameItems(Dictionary<string, Dictionary<string, EnvironmentConfigItem>> a, Dictionary<string, Dictionary<string, EnvironmentConfigItem>> b)
    {
        static IEnumerable<(string Kind, string Key, JsonElement Value)> Flat(Dictionary<string, Dictionary<string, EnvironmentConfigItem>> items) =>
            items.SelectMany(k => k.Value.Select(i => (k.Key, i.Key, i.Value.Value)));
        var left = Flat(a).ToDictionary(x => (x.Kind, x.Key), x => x.Value);
        var right = Flat(b).ToList();
        return left.Count == right.Count && right.All(x => left.TryGetValue((x.Kind, x.Key), out var v) && JsonElement.DeepEquals(v, x.Value));
    }

    /// <summary>Records that <paramref name="environment"/>'s branch is at <paramref name="sha"/>, with whatever else is pending.</summary>
    private async Task MoveHeadAsync(TenantEnvironment environment, string sha, CancellationToken ct, ConfigRepoGit? git = null)
    {
        using var rls = environment.Scope();
        var row = await BranchRowAsync(environment, ct);
        row.HeadCommit = environment.HeadCommit = sha;
        if (git is not null && row is SolutionEnvironment install)
        {
            // ADR 0045: an install is at the version whose items its branch holds -- a deployment of
            // it, a rollback to it -- and at none once it has moved past it. Items, not files: a file
            // names its environment's own row.
            // shortcut: only the newest versions are weighed; an install rolled back past ten shows none.
            install.Version = null;
            var head = (await ReadCommitAsync(git, sha, environment.TenantId, ct)).Items;
            foreach (var v in await db.SolutionVersions.IgnoreTenantFilter().AsNoTracking()
                         .Where(v => v.SolutionId == install.SolutionId).OrderByDescending(v => v.CreatedAt).Take(10).ToListAsync(ct))
            {
                if (!SameItems(head, (await ReadCommitAsync(git, v.CommitSha, environment.TenantId, ct)).Items)) continue;
                install.Version = v.Version;
                break;
            }
        }
        var solutionId = SolutionIdOf(environment);
        var baseline = await db.EnvironmentBaselines.IgnoreTenantFilter().FirstOrDefaultAsync(b => b.EnvironmentId == environment.Id && b.SolutionId == solutionId, ct);
        if (baseline is not null) baseline.CommitSha = sha;
        // Saved here, in the environment's scope: row security hides its baseline from any other.
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The source's line since <paramref name="base"/>, oldest first: from the tip, parent by parent,
    /// the first parent where it leads back to the base, else the parent that does. A merge that joins
    /// lines for several targets (a converted source deploying to two environments) is then read along
    /// the target's own line, not a sibling's; each entry's chosen parent comes first, so a step's
    /// changes are what it changed on that line.
    /// </summary>
    /// <summary>
    /// The first-parent chain from <paramref name="tip"/> within <paramref name="range"/>, back to
    /// <paramref name="fork"/> (not included), oldest first.
    /// </summary>
    public static List<ConfigRepoGit.LogEntry> OwnLine(IReadOnlyList<ConfigRepoGit.LogEntry> range, string tip, string? fork)
    {
        var bySha = range.ToDictionary(c => c.Sha, StringComparer.Ordinal);
        var line = new List<ConfigRepoGit.LogEntry>();
        for (var at = tip; at != fork && bySha.TryGetValue(at, out var c); at = c.Parents.Count > 0 ? c.Parents[0] : "")
        {
            line.Add(c);
        }
        line.Reverse();
        return line;
    }

    public static List<ConfigRepoGit.LogEntry> MainLine(IReadOnlyList<ConfigRepoGit.LogEntry> range, string tip, string? @base)
    {
        var bySha = range.ToDictionary(c => c.Sha, StringComparer.Ordinal);
        var leads = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool LeadsToBase(string sha)
        {
            if (@base is null || sha == @base) return true;
            if (leads.TryGetValue(sha, out var known)) return known;
            leads[sha] = false; // a cycle cannot happen in git; this only guards the recursion
            return leads[sha] = bySha.TryGetValue(sha, out var c) && c.Parents.Any(LeadsToBase);
        }
        var line = new List<ConfigRepoGit.LogEntry>();
        for (var sha = tip; sha != @base && bySha.TryGetValue(sha, out var c);)
        {
            var next = c.Parents.FirstOrDefault(LeadsToBase) ?? (c.Parents.Count > 0 ? c.Parents[0] : null);
            line.Add(next is null ? c : c with { Parents = [next, .. c.Parents.Where(p => p != next)] });
            if (next is null) break;
            sha = next;
        }
        line.Reverse();
        return line;
    }

    /// <summary>
    /// What <paramref name="target"/> has not yet taken from <paramref name="source"/>, from git: the
    /// commits of the source's branch since the two last met, first parent only — a deployment is one
    /// merge there, and what that environment left out is not passed on — each as the migration of
    /// what it changed. A source that merges only its own changes offers no merges.
    /// </summary>
    private async Task<List<EnvironmentMigration>> GitPendingAsync(TenantEnvironment target, TenantEnvironment source, CancellationToken ct)
    {
        await using var git = await OpenGitAsync(target, ct);
        var tip = source.HeadCommit!;
        List<ConfigRepoGit.LogEntry> commits;
        if (source.MergesOwnChangesOnly)
        {
            // A feature's own work is its branch's first-parent chain since it forked (the platform
            // commits on top of the head): what it inherited, and the other side of a deployment it
            // took, are not its to merge -- nor is anything the target already holds, by any merge.
            commits = OwnLine(await git.LogAsync($"{target.HeadCommit}..{tip}", ct), tip, source.ForkCommit);
        }
        else
        {
            var @base = await git.MergeBaseAsync(tip, target.HeadCommit!, ct);
            commits = MainLine(await git.LogAsync(@base is null ? tip : $"{@base}..{tip}", ct), tip, @base);
        }
        // What the target rolled back and has not taken again is offered again, first, as the
        // migrations' engine did: git's merge base is past it, so the log is what remembers it.
        List<string> rolledBack;
        using (target.Scope())
        {
            var solutionId = SolutionIdOf(target);
            var rows = await db.EnvironmentMigrations.IgnoreTenantFilter().AsNoTracking()
                .Where(m => m.EnvironmentId == target.Id && m.SolutionId == solutionId && m.CommitSha != null)
                .OrderBy(m => m.Order).Select(m => new { m.MigrationId, m.CommitSha, m.RolledBackAt }).ToListAsync(ct);
            var live = rows.Where(r => r.RolledBackAt == null).Select(r => r.MigrationId).ToHashSet();
            rolledBack = rows.Where(r => r.RolledBackAt != null && !live.Contains(r.MigrationId)).Select(r => r.CommitSha!).Distinct().ToList();
        }
        if (rolledBack.Count > 0)
        {
            var again = new List<ConfigRepoGit.LogEntry>();
            foreach (var sha in rolledBack) again.AddRange(await git.LogAsync(sha, ct, max: 1));
            commits = [.. again, .. commits.Where(c => !rolledBack.Contains(c.Sha))];
        }
        var trees = new Dictionary<string, Dictionary<string, Dictionary<string, EnvironmentConfigItem>>>(StringComparer.Ordinal);
        var layouts = new Dictionary<string, ConfigLayout>(StringComparer.Ordinal);
        async Task<Dictionary<string, Dictionary<string, EnvironmentConfigItem>>> At(string sha)
        {
            if (trees.TryGetValue(sha, out var items)) return items;
            var read = await ReadCommitAsync(git, sha, target.TenantId, ct);
            layouts[sha] = read.Layout;
            // The file's id is the item's identity: the same id under a new key is a rename. Every kind,
            // in registration order, as an export has them: the diff walks these kinds, so one whose last
            // file went must still be here to show the removal, and a deployment writes in this order --
            // an app's instance before its model, its model before its rows.
            return trees[sha] = ItemsOf(read);
        }
        var pending = new List<EnvironmentMigration>();
        // A cut withdrawn before anyone took it is not offered, nor is its withdrawal -- only a pair
        // that truly cancels out: its one parent is the commit it names, and it holds the tree from
        // before that commit. A message alone (anyone can name a cut "Withdrawn …") hides nothing.
        var withdrawn = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in commits.Where(c => c.Subject.StartsWith(WithdrawnPrefix, StringComparison.Ordinal)))
        {
            var named = c.Subject[WithdrawnPrefix.Length..].Trim();
            if (c.Parents is [var only] && only == named
                && await git.TreeAsync(c.Sha, ct) is { } tree && tree == await git.TreeAsync(named + "^", ct))
            {
                withdrawn.Add(c.Sha);
                withdrawn.Add(named);
            }
        }
        foreach (var c in commits)
        {
            if (withdrawn.Contains(c.Sha)) continue;
            if (source.MergesOwnChangesOnly && c.Parents.Count > 1) continue;
            var after = await At(c.Sha);
            Dictionary<string, Dictionary<string, JsonElement>> before = [];
            Dictionary<string, Dictionary<string, Guid>> ids = [];
            if (c.Parents.Count > 0)
            {
                var parent = await At(c.Parents[0]);
                before = parent.ToDictionary(k => k.Key, k => k.Value.ToDictionary(i => i.Key, i => i.Value.Value, StringComparer.Ordinal), StringComparer.Ordinal);
                ids = parent.ToDictionary(k => k.Key, k => k.Value.Where(i => i.Value.LocalId is not null)
                    .ToDictionary(i => i.Key, i => i.Value.LocalId!.Value, StringComparer.Ordinal), StringComparer.Ordinal);
            }
            var changes = Diff(before, after, ids);
            if (changes.Count == 0) continue;
            pending.Add(new EnvironmentMigration
            {
                Id = Guid.Empty, TenantId = source.TenantId, EnvironmentId = source.Id, MigrationId = IdOf(c.Sha),
                OriginEnvironmentId = source.Id, Name = c.Subject, AuthorEmail = c.AuthorEmail, CreatedAt = c.At,
                ChangesJson = JsonSerializer.Serialize(changes.Select(ToJson)), CommitSha = c.Sha,
            });
        }
        return pending;
    }

    /// <summary>
    /// After a deployment's writes: the target's branch merges the last commit deployed, its tree
    /// what the target now holds as deployed — so what was left out stays out, and is not offered again.
    /// </summary>
    private async Task GitMergeAsync(TenantEnvironment target, TenantEnvironment source, EnvironmentMigration upTo,
        IReadOnlyList<EnvironmentMigration> deployed, CancellationToken ct)
    {
        await using var git = await OpenGitAsync(target, ct);
        var items = await DeployedItemsAsync(target, ct);
        var names = string.Join("; ", deployed.Select(m => m.Name));
        await CommitToBranchAsync(target, git, items, [upTo.CommitSha!], $"Deploy from {source.Name}: {names}", null, [], ct);
    }

    /// <summary>After a rollback's writes: a commit taking the target's branch back to what it now holds as deployed.</summary>
    private async Task GitRevertAsync(TenantEnvironment target, EnvironmentMigration rolledBack, CancellationToken ct)
    {
        await using var git = await OpenGitAsync(target, ct);
        await CommitToBranchAsync(target, git, await DeployedItemsAsync(target, ct), [], $"Roll back {rolledBack.Name}", null,
            Changes(rolledBack).Select(c => c.Inverse()), ct);
    }

    /// <summary>The target's baseline as its writes left it (tracked, not yet saved).</summary>
    private async Task<Dictionary<string, Dictionary<string, JsonElement>>> DeployedItemsAsync(TenantEnvironment target, CancellationToken ct)
    {
        using var rls = target.Scope();
        var solutionId = SolutionIdOf(target);
        var row = await db.EnvironmentBaselines.IgnoreTenantFilter().FirstAsync(b => b.EnvironmentId == target.Id && b.SolutionId == solutionId, ct);
        var items = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(row.ItemsJson) ?? [];
        // ADR 0045: what another solution took over here is not committed here again.
        var owners = await OwnersAsync(target, ct);
        if (owners.Rows.Count == 0) return items;
        var (owns, ids) = (Owns(target, owners, orMain: false), IdsOf(row));
        foreach (var (kind, held) in items)
        {
            foreach (var key in held.Keys.Where(k => !owns(kind, k, ids.GetValueOrDefault(kind)?.GetValueOrDefault(k))).ToList()) held.Remove(key);
        }
        return items;
    }

    /// <summary>A cut: a commit of the chosen changes, by whoever cut them.</summary>
    private async Task<string> GitCommitCutAsync(TenantEnvironment environment, Dictionary<string, Dictionary<string, JsonElement>> items,
        IReadOnlyList<ConfigChange> changes, string name, string? description, string? email, CancellationToken ct)
    {
        await using var git = await OpenGitAsync(environment, ct);
        var message = description is { Length: > 0 } ? $"{name}\n\n{description}" : name;
        var sha = await CommitToBranchAsync(environment, git, items, [], message, email is null ? null : (email, email), changes, ct);
        if (environment.Purpose == EnvironmentPurpose.Feature) await CarryToFollowedBranchAsync(environment, git, sha, ct);
        return sha;
    }

    /// <summary>
    /// A preview follows its change's branch: what is committed in it goes onto that branch as well,
    /// so the change carries it into wherever it is merged. Only as a fast-forward: a branch someone
    /// pushed to since keeps their work, and the commit stays the preview's until the next push.
    /// </summary>
    private async Task CarryToFollowedBranchAsync(TenantEnvironment preview, ConfigRepoGit git, string sha, CancellationToken ct)
    {
        string? follows;
        using (preview.Scope())
        {
            follows = (await BranchRowAsync(preview, ct)).AutoDeployFrom;
        }
        if (follows is null || !BranchPatterns.IsBranchName(follows) || follows == preview.BranchName) return;
        var at = await git.ResolveAsync(follows, ct);
        if (at is not null && !await git.IsAncestorAsync(at, sha, ct)) return;
        await git.PushAsync(follows, sha, at, ct);
    }

    /// <summary>The subject of a commit taking back <paramref name="sha"/>; pending skips both.</summary>
    private const string WithdrawnPrefix = "Withdrawn ";

    /// <summary>
    /// A withdrawn cut, only while it is the branch's head: a new commit holding the tree from before
    /// it. The branch only ever moves forward (nobody, the bot included, rewrites an environment's
    /// branch), and what is pending leaves out the cut and its withdrawal together.
    /// </summary>
    private async Task GitWithdrawAsync(TenantEnvironment environment, EnvironmentMigration row, CancellationToken ct)
    {
        if (row.CommitSha != environment.HeadCommit) throw new EnvironmentMigrationException("environments.errors.withdrawNotLast");
        await using var git = await OpenGitAsync(environment, ct);
        var parents = (await git.LogAsync(row.CommitSha!, ct, max: 1)).Single().Parents;
        var parent = (parents.Count > 0 ? parents[0] : null)
                     ?? throw new EnvironmentMigrationException("environments.errors.withdrawNotLast");
        var sha = await git.CommitAsync(await git.ReadTreeAsync(parent, ct), [row.CommitSha!],
            $"{WithdrawnPrefix}{row.CommitSha}\n\n{row.Name}", repository.Bot, repository.Bot, ct);
        if (!await git.PushAsync(environment.BranchName, sha, row.CommitSha, ct))
        {
            throw new EnvironmentMigrationException("environments.errors.branchMoved", environment.BranchName);
        }
        await MoveHeadAsync(environment, sha, ct, git);
    }

    /// <summary>
    /// A new environment copied from one held in git gets its own branch, from the source's head:
    /// one commit there holds the copy as it was written here (a site's release is this
    /// environment's commit until code repositories are shared). Its branch is the bot's.
    /// </summary>
    /// <summary>
    /// ADR 0045 part 2: an empty environment of a workspace in git gets a branch of its own that
    /// shares no history -- a root commit holding only the workspace's meta files -- so a deployment
    /// from anywhere finds everything pending, as a solution's first install does. Its baseline
    /// lists every kind empty.
    /// </summary>
    public async Task StartEmptyAsync(TenantEnvironment environment, TenantEnvironment source, CancellationToken ct)
    {
        if (!InGit(source) || InGit(environment)) return;
        await EnsureLaneRepoAsync(environment, ct);
        await using var git = await OpenGitAsync(environment, ct);
        var branch = environment.Branch ?? environment.Name;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        // The source may be another lane's, in another repository (ADR 0048).
        var shared = await RepoNameAsync(source, ct) == await RepoNameAsync(environment, ct);
        await using var from = shared ? null : await OpenGitAsync(source, ct);
        await CarryMetaAsync(from ?? git, source.HeadCommit!, files, ct);
        var sha = await git.CommitAsync(files, [], $"{environment.Name}, empty", repository.Bot, repository.Bot, ct);
        if (!await StartBranchAsync(git, environment, await RepoNameAsync(environment, ct), branch, sha, ct))
        {
            throw new EnvironmentMigrationException("environments.errors.branchMoved", branch);
        }
        using var rls = environment.Scope();
        var row = await db.Environments.IgnoreTenantFilter().FirstAsync(e => e.TenantId == environment.TenantId && e.Id == environment.Id, ct);
        row.Branch = environment.Branch = branch;
        row.HeadCommit = environment.HeadCommit = sha;
        row.CodeBranch ??= $"env/{environment.Name}";
        db.EnvironmentBaselines.Add(new EnvironmentBaseline
        {
            Id = Guid.NewGuid(), TenantId = environment.TenantId, EnvironmentId = environment.Id, CommitSha = sha,
            ItemsJson = Serialize(_kinds.ToDictionary(k => k.Kind, _ => new Dictionary<string, JsonElement>())),
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Puts a new environment's first commit on its branch. Locked before it exists (a rule needs no
    /// branch): who may push the repository's other branches never gets a moment on this one.
    /// A branch of that name already there is taken over only when it was a deleted environment's:
    /// locked, as only environments' are, and no environment's now. Never one a renamed environment
    /// still uses, nor one somebody pushed. Its lock refuses the overwrite even to the bot, so that is
    /// lifted for the push.
    /// </summary>
    private async Task<bool> StartBranchAsync(ConfigRepoGit git, TenantEnvironment environment, string repo, string branch, string sha, CancellationToken ct)
    {
        var left = await git.ResolveAsync(branch, ct);
        if (left is null)
        {
            await repository.ProtectAsync(repo, branch, ct);
            return await git.PushAsync(branch, sha, null, ct);
        }
        if (await BranchUsedAsync(environment, repo, branch, ct) || !await repository.IsProtectedAsync(repo, branch, ct))
        {
            throw new EnvironmentMigrationException("environments.errors.branchTaken", branch);
        }
        return await repository.UnprotectedAsync(repo, branch, () => git.PushAsync(branch, sha, left, ct), ct);
    }

    /// <summary>Whether another environment, of the workspace or of the solution in view, has its configuration on this branch.</summary>
    private async Task<bool> BranchUsedAsync(TenantEnvironment environment, string repo, string branch, CancellationToken ct)
    {
        List<TenantEnvironment> all;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(environment.TenantId))
        {
            all = await db.Environments.IgnoreTenantFilter().AsNoTracking().Where(e => e.TenantId == environment.TenantId && e.Id != environment.Id).ToListAsync(ct);
        }
        foreach (var other in all)
        {
            if (other.BranchName == branch && await RepoNameAsync(other, ct) == repo) return true;
            if (environment.Solution is { IsMain: false } solution)
            {
                using var there = Dcms.Shared.Data.Rls.RlsScope.Environment(environment.TenantId, other.Id);
                if (await db.SolutionEnvironments.IgnoreTenantFilter().AnyAsync(s => s.SolutionId == solution.Id && s.EnvironmentId == other.Id && s.Branch == branch, ct)) return true;
            }
        }
        return false;
    }

    private async Task GitBranchCopyAsync(TenantEnvironment target, TenantEnvironment source,
        Dictionary<string, Dictionary<string, JsonElement>> items, CancellationToken ct)
    {
        await EnsureLaneRepoAsync(target, ct);
        await using var git = await OpenGitAsync(target, ct);
        var branch = target.Branch ?? target.Name;
        // A stage of another lane copies from another repository (ADR 0048): the same files, as a
        // root commit naming where they came from; history is shared only within a lane.
        var shared = await RepoNameAsync(source, ct) == await RepoNameAsync(target, ct);
        await using var from = shared ? null : await OpenGitAsync(source, ct);
        var read = await ReadCommitAsync(from ?? git, source.HeadCommit!, target.TenantId, ct);
        var labels = read.Items.SelectMany(k => k.Value.Values.Where(i => i.Label is not null).Select(i => ((k.Key, i.Key), i.Label!)))
            .ToDictionary(x => x.Item1, x => x.Item2);
        var files = (await TreeAsync(target.TenantId, ct)).Encode(Items(items, labels), read.Layout);
        await CarryMetaAsync(from ?? git, source.HeadCommit!, files, ct);
        if (target.Solution is { IsMain: false }) files[ManifestPath] = (await ManifestAsync(target, items, ct)).Encode();
        var sha = shared
            ? await git.CommitAsync(files, [source.HeadCommit!], $"{target.Name}, copied from {source.Name}", repository.Bot, repository.Bot, ct)
            : await git.CommitAsync(files, [], $"{target.Name}, copied from {source.Name} ({source.HeadCommit![..12]})", repository.Bot, repository.Bot, ct);
        if (!await StartBranchAsync(git, target, await RepoNameAsync(target, ct), branch, sha, ct))
        {
            throw new EnvironmentMigrationException("environments.errors.branchMoved", branch);
        }
        using var rls = target.Scope();
        var row = await BranchRowAsync(target, ct);
        row.Branch = target.Branch = branch;
        row.HeadCommit = target.HeadCommit = sha;
        if (row is TenantEnvironment own) own.CodeBranch ??= $"env/{target.Name}";
        if (target.ForkedFrom == source.Id && shared) row.ForkCommit = target.ForkCommit = source.HeadCommit;
    }

    /// <summary>
    /// GC1.6: whether each of the workspace's environments held in git still knows where its branch
    /// is. A job that pushed and then failed to record it left the branch ahead of the environment:
    /// when the branch's head holds exactly what the environment has as deployed, the environment
    /// takes it. Anything else — someone pushing past the bot's protection, a branch removed — is
    /// reported, never "fixed": the console's uncommitted edits are the environment's own.
    /// </summary>
    /// <returns>Each environment whose branch disagrees and was not taken, as <c>name: reason</c>.</returns>
    public async Task<List<string>> ReconcileAsync(Guid tenantId, CancellationToken ct)
    {
        List<TenantEnvironment> environments;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId))
        {
            environments = await db.Environments.IgnoreTenantFilter().AsNoTracking()
                .Where(e => e.TenantId == tenantId && e.HeadCommit != null).ToListAsync(ct);
        }
        var problems = new List<string>();
        if (environments.Count == 0) return problems;
        // ADR 0045: every solution's branch in each environment too, repository by repository.
        var views = new List<TenantEnvironment>(environments);
        foreach (var e in environments) views.AddRange((await SolutionViewsAsync(e, ct)).Where(InGit));
        // Solutions have a repository each, and so (ADR 0048) has each lane.
        var byRepo = new Dictionary<string, List<TenantEnvironment>>(StringComparer.Ordinal);
        foreach (var v in views)
        {
            var name = await RepoNameAsync(v, ct);
            if (!byRepo.TryGetValue(name, out var list)) byRepo[name] = list = [];
            list.Add(v);
        }
        foreach (var repo in byRepo.Values)
        {
            await ReconcileRepoAsync(repo, problems, ct);
        }
        return problems;
    }

    private static string Named(TenantEnvironment e) => e.Solution is { } s ? $"{e.Name} ({s.UniqueName})" : e.Name;

    private async Task ReconcileRepoAsync(List<TenantEnvironment> environments, List<string> problems, CancellationToken ct)
    {
        await using var git = await OpenGitAsync(environments[0], ct);
        foreach (var e in environments)
        {
            var remote = await git.ResolveAsync(e.BranchName, ct);
            if (remote == e.HeadCommit) continue;
            if (remote is null)
            {
                problems.Add($"{Named(e)}: its branch {e.BranchName} is gone");
                continue;
            }
            var read = await ReadCommitAsync(git, remote, e.TenantId, ct);
            var deployed = await DeployedItemsAsync(e, ct);
            var same = read.Items.All(k => k.Value.All(i => deployed.TryGetValue(k.Key, out var d) && d.TryGetValue(i.Key, out var v)
                                                           && JsonElement.DeepEquals(v, i.Value.Value)))
                       && deployed.All(k => read.Items.TryGetValue(k.Key, out var items) ? k.Value.Keys.All(items.ContainsKey) : k.Value.Count == 0);
            if (same && await git.IsAncestorAsync(e.HeadCommit!, remote, ct))
            {
                await MoveHeadAsync(e, remote, ct, git);
                await db.SaveChangesAsync(ct);
                continue;
            }
            problems.Add($"{Named(e)}: its branch {e.BranchName} is at {remote[..12]}, not {e.HeadCommit![..12]} as recorded");
        }
    }
}

