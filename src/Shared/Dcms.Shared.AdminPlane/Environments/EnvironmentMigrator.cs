using Dcms.Shared.Security.Authorization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.AdminApi.Environments.Config;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Environments;

/// <summary>One configuration change of a migration (ADR 0026). A null before is an add, a null after a delete.</summary>
public sealed record ConfigChange(string Kind, string Key, string? Label, JsonElement? Before, JsonElement? After)
{
    public string Op => Before is null ? "add" : After is null ? "delete" : "update";
    public string Id => $"{Kind}/{Key}";

    /// <summary>The key the item had before this change renamed it (ADR 0044); null when not a rename.</summary>
    public string? PreviousKey { get; init; }

    /// <summary>The change undone: a rename back under its old key.</summary>
    public ConfigChange Inverse() => this with
    {
        Key = PreviousKey ?? Key, PreviousKey = PreviousKey is null ? null : Key, Before = After, After = Before,
    };
}

/// <summary>What applying one change to the target will do, as the review screen shows it.</summary>
public enum ChangeOutcome
{
    /// <summary>The target holds the change's before: it applies cleanly.</summary>
    Apply,
    /// <summary>The target already holds the change's after: nothing to do.</summary>
    Already,
    /// <summary>
    /// The target changed the item too, elsewhere: the change merges into it field by field
    /// (<see cref="JsonMerge"/>), keeping what the target did.
    /// </summary>
    Merge,
    /// <summary>
    /// Both changed the same field differently (<see cref="ReviewedChange.Conflicts"/>), or one
    /// side added or deleted the item: the reviewer chooses, per path or for the whole change.
    /// </summary>
    Conflict,
    /// <summary>The target owns this item itself (<see cref="EnvironmentOwnership.Local"/>): skipped.</summary>
    Local,
}

/// <param name="Value">
/// What applying writes: the change's after, or the merge of it into <paramref name="Current"/>
/// — for a conflict, with the migration's side taken wherever both changed.
/// </param>
public sealed record ReviewedChange(ConfigChange Change, ChangeOutcome Outcome, JsonElement? Current, JsonElement? Value, IReadOnlyList<MergeConflict> Conflicts)
{
    /// <summary>What its kind says the reviewer must know or decide before it applies here.</summary>
    public string? Notice { get; init; }
}

/// <summary>A change as it will be written, after the reviewer's choices.</summary>
public sealed record ChangeWrite(ConfigChange Change, JsonElement? Value, string? Choice = null);

/// <summary>Who a deployment runs for, captured when it was asked for; checked again when it runs.</summary>
public sealed record EnvironmentApplier(Guid? UserId, bool IsSuperAdmin);

public sealed record PendingMigration(EnvironmentMigration Migration, IReadOnlyList<ReviewedChange> Changes);

/// <summary>
/// Configuration migrations between a tenant's environments (ADR 0026, on ADR 0028's dimension), on EF's model: each
/// environment keeps a baseline of its configuration; <see cref="CutAsync"/> records what changed
/// since as a named migration; <see cref="PendingAsync"/> lists what a source has applied that the
/// target has not, each change reviewed against what the target holds now; <see cref="ApplyAsync"/>
/// applies them in the source's order; <see cref="RollbackAsync"/> reverts the target's last one.
///
/// <para>Every query names its environment and runs inside that environment's database scope: this
/// reads and writes environments other than the request's. A kind is called inside that scope with
/// the tenant's id, so what it reads and writes stays in the environment.</para>
/// </summary>
public sealed partial class EnvironmentMigrator(
    IEnumerable<IEnvironmentConfigKind> kinds, TenancyDbContext db, Dcms.Shared.Security.Authorization.IPermissionResolver permissions,
    Dcms.Shared.Vault.ITransitEncryptor transit, Dcms.Shared.Audit.AuditScope audit, Config.ConfigRepository repository)
{
    /// <summary>The Transit key environment secrets are kept under (ADR 0044).</summary>
    public const string SecretsKey = "dcms-environment-secrets";

    private readonly IReadOnlyList<IEnvironmentConfigKind> _kinds = kinds.OrderBy(k => k.Order).ToList();

    private readonly Dictionary<Guid, Func<string, string, bool>> _gitScopes = [];

    /// <summary>
    /// ADR 0044 GC5.1: what of a workspace's configuration git holds -- everything but content, and
    /// of content only the <c>{app}/{type}</c> its <see cref="Tenant.ContentInGit"/> names.
    /// </summary>
    internal async Task<Func<string, string, bool>> GitScopeAsync(Guid tenantId, CancellationToken ct)
    {
        if (_gitScopes.TryGetValue(tenantId, out var known)) return known;
        string? patterns;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId))
        {
            patterns = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString()).Select(t => t.ContentInGit).FirstOrDefaultAsync(ct);
        }
        // A collection's order goes where its items go.
        return _gitScopes[tenantId] = (kind, key) => kind is not ("content" or "content-order")
            || (key.Split('/', 3) is [var app, var type, ..] && Config.BranchPatterns.Matches(patterns, $"{app}/{type}"));
    }

    private async Task<ConfigTree> TreeAsync(Guid tenantId, CancellationToken ct) => new(_kinds, await GitScopeAsync(tenantId, ct));

    /// <summary><c>{kind: {key: item}}</c>, in kind registration order; in git, only what git holds unless <paramref name="whole"/>.</summary>
    /// <remarks>Of a solution's view (ADR 0045), the items it owns there; <paramref name="whole"/> is every item of every solution.</remarks>
    public Task<Dictionary<string, Dictionary<string, EnvironmentConfigItem>>> ExportAsync(TenantEnvironment environment, CancellationToken ct, bool whole = false) =>
        ExportAsync(environment, whole ? Owned.All : Owned.Own, ct);

    private async Task<Dictionary<string, Dictionary<string, EnvironmentConfigItem>>> ExportAsync(TenantEnvironment environment, Owned owned, CancellationToken ct)
    {
        var snapshot = new Dictionary<string, Dictionary<string, EnvironmentConfigItem>>(StringComparer.Ordinal);
        var scope = InGit(environment) && owned != Owned.All ? await GitScopeAsync(environment.TenantId, ct) : null;
        var owns = owned == Owned.All ? null : Owns(environment, await OwnersAsync(environment, ct), owned == Owned.OwnOrMain);
        foreach (var kind in _kinds)
        {
            using var rls = environment.Scope();
            var items = await kind.ExportAsync(environment.TenantId, ct);
            snapshot[kind.Kind] = items.Where(i => (scope?.Invoke(kind.Kind, i.Key) ?? true) && (owns?.Invoke(kind.Kind, i.Key, i.LocalId) ?? true))
                .ToDictionary(i => i.Key, StringComparer.Ordinal);
        }
        // What came from a variable is configuration's expression again, while it still agrees.
        var bindings = await BindingsAsync(environment, ct);
        if (bindings.Count == 0) return snapshot;
        var vars = await VarsAsync(environment, ct);
        foreach (var bound in bindings.GroupBy(b => (b.Kind, b.Key)))
        {
            if (snapshot.TryGetValue(bound.Key.Kind, out var items) && items.TryGetValue(bound.Key.Key, out var item))
            {
                items[bound.Key.Key] = item with { Value = ConfigVariables.Template(item.Value, bound.Select(b => (b.Path, b.Expression)), vars) };
            }
        }
        return snapshot;
    }

    /// <summary>What changed in <paramref name="environment"/> since its baseline, leaving out what it owns itself.</summary>
    public async Task<List<ConfigChange>> UnpublishedAsync(TenantEnvironment environment, CancellationToken ct)
    {
        await SyncOwnersAsync(environment, ct);
        var current = await ExportAsync(environment, ct);
        var baseline = await BaselineAsync(environment, current, ct);
        var policies = await PoliciesAsync(environment, ct);
        return Diff(baseline.Items, current, baseline.Ids)
            .Where(c => Ownership(policies, c) != EnvironmentOwnership.Local)
            .ToList();
    }

    /// <summary>Records the unpublished changes as a migration and moves the baseline past them; null when there are none.</summary>
    /// <param name="only">
    /// The changes to cut, by id (<c>kind/key</c>); null for all of them. The rest stay
    /// unpublished, for a later migration -- one feature's changes, not everything done since.
    /// </param>
    public async Task<EnvironmentMigration?> CutAsync(
        TenantEnvironment environment, string name, string? description, Guid? userId, string? email, CancellationToken ct,
        IReadOnlyCollection<string>? only = null)
    {
        await SyncOwnersAsync(environment, ct);
        var current = await ExportAsync(environment, ct);
        var baseline = await BaselineAsync(environment, current, ct);
        var policies = await PoliciesAsync(environment, ct);
        var changes = Diff(baseline.Items, current, baseline.Ids)
            .Where(c => Ownership(policies, c) != EnvironmentOwnership.Local)
            .Where(c => only is null || only.Contains(c.Id))
            .ToList();
        if (changes.Count == 0) return null;
        await RequireGitAsync(environment, ct);
        await RequirePrefixAsync(environment, changes, ct);

        using var rls = environment.Scope();
        var migration = new EnvironmentMigration
        {
            Id = Guid.NewGuid(),
            TenantId = environment.TenantId,
            EnvironmentId = environment.Id,
            MigrationId = Guid.NewGuid(),
            OriginEnvironmentId = environment.Id,
            Name = name,
            Description = description,
            AuthorUserId = userId,
            AuthorEmail = email,
            ChangesJson = JsonSerializer.Serialize(changes.Select(ToJson)),
            Order = await NextOrderAsync(environment, ct),
            AppliedBy = userId,
            SolutionId = SolutionIdOf(environment),
        };
        db.EnvironmentMigrations.Add(migration);
        foreach (var change in changes) Set(baseline.Items, change, change.After);
        Store(baseline.Row, baseline.Items, current);
        // ADR 0044: the cut is a commit; the row is its entry in the deployment log.
        var sha = await GitCommitCutAsync(environment, baseline.Items, changes, name, description, email, ct);
        (migration.MigrationId, migration.CommitSha) = (IdOf(sha), sha);
        await db.SaveChangesAsync(ct);
        return migration;
    }

    /// <summary>
    /// Gives a new environment the source's configuration: every item applied as it is in the
    /// source, the source's history adopted as its own (what it applied is in the copy, so none of
    /// it is pending), and the copy as its baseline.
    /// </summary>
    /// <summary>The kinds of configuration, in the order they are applied (and copied).</summary>
    public IEnumerable<string> KindNames => _kinds.Select(k => k.Kind);

    /// <param name="progress">Told (kind, items done, items of the kind, the item about to be copied) as the copy goes.</param>
    public async Task CopyAsync(TenantEnvironment target, TenantEnvironment sourceEnvironment, CancellationToken ct,
        Func<string, int, int, string?, Task>? progress = null)
    {
        // A copy brings everything, published content included, as before git; the branch it gets holds what git does.
        var source = await ExportAsync(sourceEnvironment, ct, whole: true);
        await CopyVariablesAsync(sourceEnvironment, target, ct);
        foreach (var kind in _kinds)
        {
            var ofKind = source[kind.Kind].Values.OrderBy(i => i.Key, StringComparer.Ordinal).ToList();
            var done = 0;
            foreach (var item in ofKind)
            {
                if (progress is not null) await progress(kind.Kind, done++, ofKind.Count, item.Label ?? item.Key);
                using var scope = target.Scope();
                try
                {
                    await ApplyItemAsync(target, kind, item.Key, item.Value, new EnvironmentApplyContext(null), ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Which item, in words the job can show: the source has something this one refuses.
                    throw new EnvironmentMigrationException("environments.errors.copyRemoved", $"{kind.Kind} '{item.Key}': {e.GetBaseException().Message}");
                }
            }
            if (progress is not null) await progress(kind.Kind, ofKind.Count, ofKind.Count, null);
        }

        List<EnvironmentMigration> history;
        using (sourceEnvironment.Scope())
        {
            history = await db.EnvironmentMigrations.IgnoreTenantFilter().AsNoTracking()
                .Where(m => m.EnvironmentId == sourceEnvironment.Id && m.RolledBackAt == null)
                .OrderBy(m => m.Order)
                .ToListAsync(ct);
        }
        // ADR 0045: the solutions the source holds, and what each owns there, come along.
        var owners = await OwnersAsync(sourceEnvironment, ct);
        var sourceViews = await SolutionViewsAsync(sourceEnvironment, ct);
        using var rls = target.Scope();
        var order = await NextOrderAsync(target, ct);
        foreach (var m in history)
        {
            db.EnvironmentMigrations.Add(new EnvironmentMigration
            {
                Id = Guid.NewGuid(), TenantId = target.TenantId, EnvironmentId = target.Id, MigrationId = m.MigrationId, OriginEnvironmentId = m.OriginEnvironmentId,
                Name = m.Name, Description = m.Description, AuthorUserId = m.AuthorUserId, AuthorEmail = m.AuthorEmail,
                CreatedAt = m.CreatedAt, ChangesJson = m.ChangesJson, Order = order++, AppliedBy = m.AppliedBy, SolutionId = m.SolutionId,
            });
        }
        // The baseline is the source's configuration, as written here: a site's release is the
        // commit this environment's repository got, not the source's, or every site would read
        // as changed here the moment the copy is done.
        var copied = await ExportAsync(target, ct, whole: true);
        Dictionary<string, Dictionary<string, JsonElement>> ItemsOf(Guid? solution) => source.ToDictionary(
            k => k.Key, k => k.Value.Where(i => owners.Of(k.Key, i.Key, i.Value.LocalId) == solution)
                .ToDictionary(i => i.Key, i => AsWritten(k.Key, i.Key, i.Value.Value, copied)!.Value, StringComparer.Ordinal),
            StringComparer.Ordinal);
        db.SolutionComponents.AddRange(owners.Rows.Select(r => new SolutionComponent
        {
            Id = Guid.CreateVersion7(), TenantId = target.TenantId, EnvironmentId = target.Id, SolutionId = r.SolutionId, Kind = r.Kind, Key = r.Key,
        }));
        var items = ItemsOf(null);
        var baseline = await db.EnvironmentBaselines.IgnoreTenantFilter().FirstOrDefaultAsync(b => b.EnvironmentId == target.Id && b.SolutionId == null, ct);
        if (baseline is null)
        {
            baseline = new EnvironmentBaseline { Id = Guid.NewGuid(), TenantId = target.TenantId, EnvironmentId = target.Id };
            db.EnvironmentBaselines.Add(baseline);
        }
        Store(baseline, items, copied);
        // A workspace not in git yet gets this environment's branch when it is converted.
        await FreshHeadAsync(sourceEnvironment, ct);
        if (InGit(sourceEnvironment))
        {
            await GitBranchCopyAsync(target, sourceEnvironment, items, ct);
            baseline.CommitSha = target.HeadCommit;
        }
        await db.SaveChangesAsync(ct);

        // Each solution gets its branch here from its source's, its pipeline starting as this environment's own.
        foreach (var from in sourceViews)
        {
            var solution = from.Solution!;
            var state = new SolutionEnvironment
            {
                Id = Guid.CreateVersion7(), TenantId = target.TenantId, EnvironmentId = target.Id, SolutionId = solution.Id,
                PromotesFrom = [.. target.PromotesFrom], RequiredApprovals = target.RequiredApprovals,
                BranchSources = target.BranchSources, AutoDeployFrom = target.AutoDeployFrom,
            };
            var own = ItemsOf(solution.Id);
            var row = new EnvironmentBaseline { Id = Guid.NewGuid(), TenantId = target.TenantId, EnvironmentId = target.Id, SolutionId = solution.Id };
            Store(row, own, copied);
            db.SolutionEnvironments.Add(state);
            db.EnvironmentBaselines.Add(row);
            await db.SaveChangesAsync(ct);
            if (InGit(from))
            {
                var view = target.ForSolution(solution, state);
                await GitBranchCopyAsync(view, from, own, ct);
                row.CommitSha = view.HeadCommit;
                await db.SaveChangesAsync(ct);
            }
        }
    }

    /// <summary>The target's history, newest first.</summary>
    public async Task<List<EnvironmentMigration>> HistoryAsync(TenantEnvironment environment, CancellationToken ct)
    {
        using var rls = environment.Scope();
        var solutionId = SolutionIdOf(environment);
        return await db.EnvironmentMigrations.IgnoreTenantFilter().AsNoTracking()
            .Where(m => m.EnvironmentId == environment.Id && m.SolutionId == solutionId)
            .OrderByDescending(m => m.Order)
            .ToListAsync(ct);
    }

    /// <summary>
    /// What <paramref name="source"/> has applied and <paramref name="target"/> has not, in the
    /// source's order, each change reviewed against the target as it will be by then: an earlier
    /// pending change to the same item counts as applied. A source that merges its own changes
    /// only (a feature environment) offers just the migrations it cut, so its target gains exactly
    /// the feature and nothing it inherited.
    /// </summary>
    public async Task<List<PendingMigration>> PendingAsync(TenantEnvironment target, TenantEnvironment source, CancellationToken ct)
    {
        await RequireGitAsync(target, ct);
        await RequireGitAsync(source, ct);
        // ADR 0044: git says what is pending; what the target already took is behind the merge base.
        var sourceHistory = await GitPendingAsync(target, source, ct);

        // A solution may take over what main holds here (ADR 0045), so main's items are reviewed too.
        var current = await ExportAsync(target, Owned.OwnOrMain, ct);
        var (policies, _) = await DeployPoliciesAsync(target, source, sourceHistory, ct);
        var deployed = (await BaselineAsync(target, current, ct)).Items;
        var pending = new List<PendingMigration>();
        foreach (var migration in sourceHistory)
        {
            var reviewed = await NoticedAsync(target, await ReviewAsync(target, Changes(migration), current, policies, forward: true, ct, deployed), ct);
            pending.Add(new PendingMigration(migration, reviewed));
            // Later migrations are reviewed against the target as this one will leave it.
            foreach (var r in reviewed.Where(r => r.Outcome is ChangeOutcome.Apply or ChangeOutcome.Merge or ChangeOutcome.Conflict))
            {
                SetItem(current, r.Change, r.Value);
            }
        }
        return pending;
    }

    /// <summary>
    /// Applies the pending migrations from <paramref name="source"/> up to and including
    /// <paramref name="upTo"/>, in order, each recorded in the target's history once all of its
    /// changes are in. A conflict needs a resolution in <paramref name="resolutions"/>
    /// (<c>overwrite</c> or <c>skip</c> keyed <c>{migrationId}/{changeId}</c>, or <c>ours</c> or
    /// <c>theirs</c> per conflicting path keyed <c>{migrationId}/{changeId}#{path}</c>), except in an
    /// item the target lets migrations own, where overwrite is the rule. Every write is authorised for
    /// <paramref name="applier"/> before the first one is made.
    /// </summary>
    /// <returns>How many migrations were applied.</returns>
    public async Task<int> ApplyAsync(
        TenantEnvironment target, TenantEnvironment source, Guid upTo, IReadOnlyDictionary<string, string> resolutions,
        EnvironmentApplier applier, CancellationToken ct)
    {
        var pending = await PendingAsync(target, source, ct);
        var last = pending.FindIndex(p => p.Migration.MigrationId == upTo);
        if (last < 0) throw new EnvironmentMigrationException("environments.errors.migrationNotPending");
        if (target.RequiredApprovals > 0 && !applier.IsSuperAdmin)
        {
            await RequireApprovalsAsync(target, source, pending[last].Migration.CommitSha!, applier, ct);
        }

        // Reviewed again here, in order, against what the target really holds and will hold: the
        // review screen assumed every conflict overwritten, and a skipped one leaves the item as it
        // was for every later change — to the outcome of those changes and to what they add.
        var (policies, movedAway) = await DeployPoliciesAsync(target, source, pending.Take(last + 1).Select(p => p.Migration), ct);
        var state = await ExportAsync(target, Owned.OwnOrMain, ct);
        var before = Copy(state);
        var deployed = (await BaselineAsync(target, state, ct)).Items;
        var plans = new List<(EnvironmentMigration Migration, List<ReviewedChange> Changes, List<ChangeWrite> Writes, Dictionary<string, string> Chosen)>();
        foreach (var p in pending.Take(last + 1))
        {
            var reviewed = await ReviewAsync(target, Changes(p.Migration), state, policies, forward: true, ct, deployed);
            var (writes, chosen) = Choose(p.Migration.MigrationId, reviewed, resolutions, policies);
            foreach (var w in writes) SetItem(state, w.Change, w.Value);
            plans.Add((p.Migration, reviewed, writes, chosen));
        }
        // An item a later migration of this deployment deletes needs none of the writes before it:
        // a site deleted at its source took the commits its earlier changes name with it.
        var deletedAt = plans.SelectMany((p, i) => p.Writes.Where(w => w.Value is null).Select(w => (w.Change.Id, i)))
            .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Max(x => x.i), StringComparer.Ordinal);
        for (var i = 0; i < plans.Count; i++)
        {
            plans[i].Writes.RemoveAll(w => deletedAt.TryGetValue(w.Change.Id, out var at) && at > i);
        }
        var context = await AuthorizeAsync(target, applier, plans.SelectMany(p => p.Writes), ct);

        var started = DateTimeOffset.UtcNow;
        await AllOrNothingAsync(target, before, plans.SelectMany(p => p.Writes), context, async () =>
        {
            foreach (var (migration, reviewed, writes, chosen) in plans)
            {
                await WriteAsync(target, writes, context, ct);
                await RecordAsync(target, migration, reviewed, writes, chosen, applier.UserId, forward: true, ct);
            }
            await GitMergeAsync(target, source, plans[^1].Migration, [.. plans.Select(p => p.Migration)], ct);
            await ReleaseAsync(target, movedAway, ct);
            await db.SaveChangesAsync(ct);
        }, async () =>
        {
            var ids = plans.Select(p => p.Migration.MigrationId).ToList();
            db.EnvironmentMigrations.RemoveRange(await db.EnvironmentMigrations.IgnoreTenantFilter()
                .Where(m => m.EnvironmentId == target.Id && ids.Contains(m.MigrationId) && m.AppliedAt >= started && m.RolledBackAt == null)
                .ToListAsync(CancellationToken.None));
        });
        if (last == pending.Count - 1 && InGit(target))
        {
            await repository.CloseDeployRequestsAsync(await RepoNameAsync(target, ct), source.BranchName, target.BranchName, ct);
        }
        return plans.Count;
    }

    /// <summary>Reverts the target's most recent migration, change by change in reverse, the same way.</summary>
    public async Task<EnvironmentMigration> RollbackAsync(
        TenantEnvironment target, Guid migrationId, IReadOnlyDictionary<string, string> resolutions,
        EnvironmentApplier applier, CancellationToken ct)
    {
        var (row, reviewed) = await RollbackPlanAsync(target, migrationId, ct);
        var before = await ExportAsync(target, Owned.OwnOrMain, ct);
        // A rollback restores what the migration replaced; no item is the target's to keep here.
        var (writes, chosen) = Choose(row.MigrationId, reviewed, resolutions, []);
        var context = await AuthorizeAsync(target, applier, writes, ct);
        await AllOrNothingAsync(target, before, writes, context, async () =>
        {
            await WriteAsync(target, writes, context, ct);
            await RecordAsync(target, row, reviewed, writes, chosen, applier.UserId, forward: false, ct);
            await GitRevertAsync(target, row, ct);
            await db.SaveChangesAsync(ct);
        }, async () =>
        {
            var held = await db.EnvironmentMigrations.IgnoreTenantFilter()
                .FirstAsync(m => m.EnvironmentId == target.Id && m.Id == row.Id, CancellationToken.None);
            held.RolledBackAt = null;
        });
        return row;
    }

    /// <summary>
    /// Runs a deployment's (or a rollback's) writes as all or nothing: when one fails, every item it
    /// touched is put back as it was before it started -- newest kinds first, each through its kind,
    /// as a deployment would write it -- and its history and baseline with them. Git and published
    /// content cannot share a transaction, so this is an undo, not a rollback of one: what could not
    /// be put back is named in the failure.
    /// </summary>
    private async Task AllOrNothingAsync(
        TenantEnvironment target, Dictionary<string, Dictionary<string, EnvironmentConfigItem>> before,
        IEnumerable<ChangeWrite> touched, EnvironmentApplyContext context, Func<Task> work, Func<Task> unrecord)
    {
        string baseline;
        using (target.Scope())
        {
            baseline = (await BaselineAsync(target, before, CancellationToken.None)).Row.ItemsJson;
        }
        var owners = await OwnersAsync(target, CancellationToken.None);
        // For a solution's deployment: what the environment held before, whoever owned it.
        var existed = SolutionIdOf(target) is null ? null : await ExportAsync(target, Owned.All, CancellationToken.None);
        var items = touched.Select(w => (w.Change.Kind, w.Change.Key, w.Change.PreviousKey)).Distinct().ToList();
        try
        {
            await work();
        }
        catch (Exception failure)
        {
            var reason = failure is EnvironmentMigrationException m ? m.Detail ?? m.Key : failure.Message;
            db.ChangeTracker.Clear();
            var left = new List<string>();
            var now = await ExportAsync(target, Owned.OwnOrMain, CancellationToken.None);
            var order = _kinds.Select((k, i) => (k.Kind, i)).ToDictionary(x => x.Kind, x => x.i, StringComparer.Ordinal);
            foreach (var (kind, key, previous) in items.OrderByDescending(x => order.GetValueOrDefault(x.Kind)))
            {
                // A rename is undone by renaming back: the item keeps whatever points at it.
                var at = previous ?? key;
                JsonElement? was = Value(before, kind, at);
                JsonElement? @is = Value(now, kind, at);
                string? back = null;
                if (previous is not null && @is is null && Value(now, kind, key) is { } renamed)
                {
                    (@is, back) = (renamed, key);
                }
                if (Same(was, @is) && back is null) continue;
                try
                {
                    using var rls = target.Scope();
                    await ApplyItemAsync(target, KindOf(kind), at, was, context with { Before = @is, PreviousKey = back }, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    left.Add($"{kind}/{key}: {ex.Message}");
                }
            }
            try
            {
                using var rls = target.Scope();
                db.ChangeTracker.Clear();
                await unrecord();
                await RestoreOwnersAsync(target, owners, existed, items.SelectMany(i => i.PreviousKey is { } p ? new[] { (i.Kind, i.Key), (i.Kind, p) } : [(i.Kind, i.Key)]));
                var solutionId = SolutionIdOf(target);
                var row = await db.EnvironmentBaselines.IgnoreTenantFilter()
                    .FirstAsync(r => r.EnvironmentId == target.Id && r.SolutionId == solutionId, CancellationToken.None);
                var (held, after) = await LeftoversAsync(target, before,
                    [.. items.SelectMany(i => i.PreviousKey is { } p ? new[] { (i.Kind, i.Key), (i.Kind, p) } : [(i.Kind, i.Key)])], baseline);
                Store(row, held, after);
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                left.Add($"history: {ex.Message}");
            }
            throw left.Count == 0
                ? new EnvironmentMigrationException("environments.errors.undone", reason)
                : new EnvironmentMigrationException("environments.errors.partlyApplied", $"{reason}; not put back: {string.Join("; ", left)}");
        }
    }

    /// <summary>
    /// The baseline as it was before a failed deployment, with what its undo could not put back
    /// exactly (an added app is switched off, never deleted) recorded as what it left, as a
    /// rollback records it: else a retry would review that leftover as this environment's own
    /// work, a conflict. An item already changed here before the deployment keeps its baseline.
    /// </summary>
    private async Task<(Dictionary<string, Dictionary<string, JsonElement>> Held, Dictionary<string, Dictionary<string, EnvironmentConfigItem>> Left)> LeftoversAsync(
        TenantEnvironment target, Dictionary<string, Dictionary<string, EnvironmentConfigItem>> before,
        List<(string Kind, string Key)> items, string baseline)
    {
        var held = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(baseline) ?? [];
        var left = await ExportAsync(target, CancellationToken.None);
        foreach (var (kind, key) in items)
        {
            JsonElement? was = before.TryGetValue(kind, out var b) && b.TryGetValue(key, out var bi) ? bi.Value : null;
            JsonElement? got = held.TryGetValue(kind, out var h) && h.TryGetValue(key, out var hi) ? hi : null;
            JsonElement? now = left.TryGetValue(kind, out var n) && n.TryGetValue(key, out var ni) ? ni.Value : null;
            if (!Same(was, now) && Same(got, was)) Set(held, kind, key, now);
        }
        return (held, left);
    }

    /// <summary>
    /// <paramref name="value"/> with what its kind merged itself taken from what the write left in
    /// the environment (<paramref name="current"/>): git's commit, not the source's.
    /// </summary>
    private JsonElement? AsWritten(string kind, string key, JsonElement? value,
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>> current)
    {
        // A removal the kind turns into something else (an app is switched off, never deleted) is
        // recorded as what it left: else the next cut would offer it as this environment's own.
        if (value is null)
        {
            return current.TryGetValue(kind, out var left) && left.TryGetValue(key, out var kept) ? kept.Value : null;
        }
        if (value is not { ValueKind: JsonValueKind.Object } || !current.TryGetValue(kind, out var now)
            || !now.TryGetValue(key, out var written) || written.Value.ValueKind != JsonValueKind.Object)
        {
            return value;
        }
        var properties = KindOf(kind).SelfMergedProperties;
        if (properties.Count == 0) return value;
        var node = JsonNode.Parse(value.Value.GetRawText())!.AsObject();
        foreach (var property in properties)
        {
            node[property] = written.Value.TryGetProperty(property, out var p) ? JsonNode.Parse(p.GetRawText()) : null;
        }
        return JsonSerializer.SerializeToElement(node);
    }

    private static Dictionary<string, Dictionary<string, EnvironmentConfigItem>> Copy(
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>> items) =>
        items.ToDictionary(k => k.Key, k => new Dictionary<string, EnvironmentConfigItem>(k.Value, StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>
    /// What each change writes once the reviewer's choices are in: a whole-change choice keyed
    /// <c>{migrationId}/{changeId}</c> (<c>overwrite</c> or <c>skip</c>), or one per conflicting path
    /// keyed <c>{migrationId}/{changeId}#{path}</c> (<c>ours</c> or <c>theirs</c>) — one item can
    /// change in several pending migrations, and each is decided on its own. Overwrite where the
    /// target lets migrations own the item. The choices come back keyed by change id (and path),
    /// as the history records them.
    /// </summary>
    private (List<ChangeWrite> Writes, Dictionary<string, string> Chosen) Choose(
        Guid migrationId, IEnumerable<ReviewedChange> reviewed, IReadOnlyDictionary<string, string> resolutions,
        List<EnvironmentPolicy> policies)
    {
        var writes = new List<ChangeWrite>();
        var chosen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in reviewed)
        {
            if (r.Outcome is ChangeOutcome.Apply or ChangeOutcome.Merge)
            {
                // Any change may be left out here by the reviewer: a site whose code clashes only
                // shows when git lays it on, and need not hold back everything after it.
                var choice = resolutions.GetValueOrDefault($"{migrationId}/{r.Change.Id}");
                if (choice == "skip") chosen[r.Change.Id] = "skip";
                else if (choice == "overwrite" && r.Outcome == ChangeOutcome.Merge)
                {
                    // Asked for the incoming item as it is (a package's "take", ADR 0048): an edit
                    // made here is replaced, not merged into it.
                    chosen[r.Change.Id] = "overwrite";
                    writes.Add(new ChangeWrite(r.Change, r.Change.After));
                }
                else
                {
                    if (choice == ClearLinks) chosen[r.Change.Id] = ClearLinks;
                    writes.Add(new ChangeWrite(r.Change, r.Value, choice == ClearLinks ? ClearLinks : null));
                }
                continue;
            }
            if (r.Outcome != ChangeOutcome.Conflict) continue;

            var whole = resolutions.GetValueOrDefault($"{migrationId}/{r.Change.Id}")
                ?? (Ownership(policies, r.Change) == EnvironmentOwnership.Managed ? "overwrite" : null);
            if (whole is not null)
            {
                if (whole is not ("overwrite" or "skip" or ClearLinks)) throw new EnvironmentMigrationException("environments.errors.conflictUnresolved", r.Change.Id);
                chosen[r.Change.Id] = whole;
                if (whole != "skip") writes.Add(new ChangeWrite(r.Change, r.Value, whole == ClearLinks ? ClearLinks : null));
                continue;
            }
            // The item as a whole (added on both sides, deleted on one) has no paths to choose between.
            if (r.Conflicts.Any(c => c.Path.Length == 0)) throw new EnvironmentMigrationException("environments.errors.conflictUnresolved", r.Change.Id);
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var conflict in r.Conflicts)
            {
                var choice = resolutions.GetValueOrDefault($"{migrationId}/{r.Change.Id}#{conflict.Path}");
                if (choice is not ("ours" or "theirs")) throw new EnvironmentMigrationException("environments.errors.conflictUnresolved", $"{r.Change.Id}#{conflict.Path}");
                paths[conflict.Path] = choice;
                chosen[$"{r.Change.Id}#{conflict.Path}"] = choice;
            }
            var own = SelfMerged(r.Change.Kind);
            var value = MergedValue(r.Change, r.Current, path => paths.GetValueOrDefault(path) ?? own(path));
            if (!Same(value, r.Current)) writes.Add(new ChangeWrite(r.Change, value));
        }
        return (writes, chosen);
    }

    /// <summary>The change merged into <paramref name="current"/>, conflicts settled by <paramref name="choose"/>.</summary>
    private static JsonElement? MergedValue(ConfigChange change, JsonElement? current, Func<string, string?> choose)
    {
        var (merged, _) = JsonMerge.ThreeWay(Node(change.Before), Node(current), Node(change.After), choose);
        return merged is null ? null : JsonSerializer.SerializeToElement(merged);
    }

    private static JsonNode? Node(JsonElement? element) => element is { } e ? JsonNode.Parse(e.GetRawText()) : null;

    /// <summary>A change's resolution: apply it, and clear what still points at what it takes away.</summary>
    public const string ClearLinks = "clear-links";

    /// <summary>The reviewed changes with what each kind says the reviewer must know first.</summary>
    private async Task<List<ReviewedChange>> NoticedAsync(TenantEnvironment target, List<ReviewedChange> reviewed, CancellationToken ct)
    {
        for (var i = 0; i < reviewed.Count; i++)
        {
            var r = reviewed[i];
            if (r.Outcome is not (ChangeOutcome.Apply or ChangeOutcome.Merge or ChangeOutcome.Conflict)) continue;
            using var rls = target.Scope();
            if (await KindOf(r.Change.Kind).NoticeAsync(target.TenantId, r.Change.Key, WithoutSecrets(r.Value), ct) is { } notice)
            {
                reviewed[i] = r with { Notice = notice };
            }
        }
        return reviewed;
    }

    /// <summary>"theirs" for a top-level property the kind merges itself, else no say.</summary>
    private Func<string, string?> SelfMerged(string kind)
    {
        var properties = _kinds.FirstOrDefault(k => k.Kind == kind)?.SelfMergedProperties ?? [];
        return path => properties.Any(p => path == "/" + p) ? "theirs" : null;
    }

    /// <summary>
    /// Refuses the whole deployment unless the applier could make every one of its writes by hand
    /// in the target: each kind's own permission, and for roles every permission a change adds —
    /// the rule that stops a role editor from minting a role beyond their own (SEC-06).
    /// </summary>
    private async Task<EnvironmentApplyContext> AuthorizeAsync(TenantEnvironment target, EnvironmentApplier applier, IEnumerable<ChangeWrite> writes, CancellationToken ct)
    {
        if (applier.IsSuperAdmin) return new EnvironmentApplyContext(null);
        IReadOnlySet<string> held = new HashSet<string>();
        if (applier.UserId is { } userId)
        {
            using var scope = target.Scope();
            // Owner of the target environment itself (roles are per environment) holds everything
            // here, and every action on each plugin instance the deployment creates (plugin
            // permissions are held per instance), which it cannot hold yet.
            if (await db.MemberRoles.IgnoreTenantFilter().AnyAsync(r => r.TenantId == target.TenantId && r.EnvironmentId == target.Id && r.Role!.EnvironmentId == target.Id
                    && r.Membership!.UserId == userId
                    && r.Role!.IsSystem && r.Role.Name == Tenancy.TenantProvisioning.OwnerRole, ct))
            {
                return new EnvironmentApplyContext(null) { UserId = userId };
            }
            held = await permissions.GetPermissionsAsync(target.TenantId, userId, ct);
        }
        // What each role really holds as the writes go in: the live export, moved only by them.
        var state = await ExportAsync(target, Owned.OwnOrMain, ct);
        foreach (var w in writes)
        {
            var kind = KindOf(w.Change.Kind);
            // A plugin's kind: its permission on the item's instance, or on any where the item has none.
            if (kind.Permission is { } needed
                && (kind.InstanceOf(w.Change.Key) is { } slug
                    ? !held.Contains(PluginPermissions.ForInstance(needed, slug))
                    : !new PermissionRequirement(needed, anyInstance: true).IsMetBy(held)))
            {
                throw new EnvironmentMigrationException("environments.errors.notAllowed", needed);
            }
            // Which secrets an item takes decides where they go: changing that is using them.
            if (!JsonEquals(SecretsOf(Value(state, w.Change)), SecretsOf(w.Value)) && !held.Contains(Dcms.Shared.Security.PlatformPermissions.EnvironmentsSecrets))
            {
                throw new EnvironmentMigrationException("environments.errors.notAllowed", Dcms.Shared.Security.PlatformPermissions.EnvironmentsSecrets);
            }
            if (w.Value is { } after)
            {
                using var rls = target.Scope();
                if ((await kind.PermissionsForAsync(target.TenantId, w.Change.Key, WithoutSecrets(after)!.Value, ct)).FirstOrDefault(p => !held.Contains(p)) is { } lacking)
                {
                    throw new EnvironmentMigrationException("environments.errors.notAllowed", lacking);
                }
            }
            if (w.Change.Kind == "roles")
            {
                var now = Value(state, w.Change);
                if (Kinds.RolesConfigKind.Added(now, w.Value).FirstOrDefault(p => !held.Contains(p)) is { } beyond)
                {
                    throw new EnvironmentMigrationException("environments.errors.notAllowed", beyond);
                }
            }
            SetItem(state, w.Change, w.Value);
        }
        return new EnvironmentApplyContext(held) { UserId = applier.UserId };
    }

    private async Task WriteAsync(TenantEnvironment target, IEnumerable<ChangeWrite> writes, EnvironmentApplyContext context, CancellationToken ct)
    {
        foreach (var w in InKindOrder(writes))
        {
            using var rls = target.Scope();
            try
            {
                await ApplyItemAsync(target, KindOf(w.Change.Kind), w.Change.Key, w.Value, context with { Before = w.Change.Before, Choice = w.Choice, PreviousKey = w.Change.PreviousKey }, ct);
            }
            catch (EnvironmentConfigException ex)
            {
                throw new EnvironmentMigrationException("environments.errors.cannotApply", $"{w.Change.Id}: {ex.Message}");
            }
        }
    }

    /// <summary>Each run of one kind's writes in the order that kind applies them (ApplyOrder).</summary>
    private IEnumerable<ChangeWrite> InKindOrder(IEnumerable<ChangeWrite> writes)
    {
        var run = new List<ChangeWrite>();
        foreach (var w in writes.Append(null))
        {
            if (run.Count > 0 && w?.Change.Kind != run[0].Change.Kind)
            {
                var order = KindOf(run[0].Change.Kind).ApplyOrder([.. run.Select(r => (r.Change.Key, r.Value))]);
                foreach (var i in order) yield return run[i];
                run.Clear();
            }
            if (w is not null) run.Add(w);
        }
    }

    /// <summary>
    /// Takes back a migration this environment cut and nobody has deployed: it stops being offered,
    /// and its changes are this environment's changes not yet cut again. Nothing in the environment
    /// changes. Only the latest, as with a rollback, so no later migration was cut on top of it.
    /// </summary>
    public async Task WithdrawAsync(TenantEnvironment environment, Guid migrationId, CancellationToken ct)
    {
        await RequireGitAsync(environment, ct);
        using var rls = environment.Scope();
        var solutionId = SolutionIdOf(environment);
        var row = await db.EnvironmentMigrations.IgnoreTenantFilter()
            .Where(m => m.EnvironmentId == environment.Id && m.SolutionId == solutionId && m.RolledBackAt == null)
            .OrderByDescending(m => m.Order)
            .FirstOrDefaultAsync(ct);
        if (row is null || row.MigrationId != migrationId)
        {
            throw new EnvironmentMigrationException("environments.errors.withdrawNotLast");
        }
        if (row.OriginEnvironmentId != environment.Id)
        {
            throw new EnvironmentMigrationException("environments.errors.withdrawNotCutHere");
        }
        // Deployed somewhere (or copied with a new environment), it is that environment's history now.
        // Row security shows each environment only its own history: ask each in its own scope.
        var others = await db.Environments.IgnoreTenantFilter().AsNoTracking()
            .Where(e => e.TenantId == environment.TenantId && e.Id != environment.Id).ToListAsync(ct);
        foreach (var other in others)
        {
            using var scope = other.Scope();
            if (await db.EnvironmentMigrations.IgnoreTenantFilter().AnyAsync(
                    m => m.EnvironmentId == other.Id && m.MigrationId == migrationId && m.RolledBackAt == null, ct))
            {
                throw new EnvironmentMigrationException("environments.errors.withdrawDeployed");
            }
        }
        var current = await ExportAsync(environment, ct);
        var baseline = await BaselineAsync(environment, current, ct);
        foreach (var change in Changes(row).AsEnumerable().Reverse()) Set(baseline.Items, change.Inverse(), change.Before);
        Store(baseline.Row, baseline.Items, current);
        await GitWithdrawAsync(environment, row, ct);
        db.EnvironmentMigrations.Remove(row);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>What rolling back the target's last migration would do: its changes inverted, reviewed.</summary>
    public async Task<(EnvironmentMigration Row, List<ReviewedChange> Changes)> RollbackPlanAsync(
        TenantEnvironment target, Guid migrationId, CancellationToken ct)
    {
        await RequireGitAsync(target, ct);
        EnvironmentMigration? row;
        using (target.Scope())
        {
            var solutionId = SolutionIdOf(target);
            row = await db.EnvironmentMigrations.IgnoreTenantFilter().AsNoTracking()
                .Where(m => m.EnvironmentId == target.Id && m.SolutionId == solutionId && m.RolledBackAt == null)
                .OrderByDescending(m => m.Order)
                .FirstOrDefaultAsync(ct);
        }
        if (row is null || row.MigrationId != migrationId)
        {
            throw new EnvironmentMigrationException("environments.errors.rollbackNotLast");
        }
        // Cut here, its changes are this environment's own work: inverting them would undo it.
        // Withdraw it instead (WithdrawAsync).
        if (row.OriginEnvironmentId == target.Id)
        {
            throw new EnvironmentMigrationException("environments.errors.rollbackCutHere");
        }
        var inverse = Changes(row).AsEnumerable().Reverse().Select(c => c.Inverse()).ToList();
        var current = await ExportAsync(target, Owned.OwnOrMain, ct);
        var policies = await PoliciesAsync(target, ct);
        return (row, await NoticedAsync(target, await ReviewAsync(target, inverse, current, policies, forward: false, ct), ct));
    }

    private async Task RecordAsync(
        TenantEnvironment target, EnvironmentMigration migration, IReadOnlyList<ReviewedChange> reviewed, IReadOnlyList<ChangeWrite> writes,
        Dictionary<string, string> chosen, Guid? userId, bool forward, CancellationToken ct)
    {
        // ADR 0045: what a solution's deployment brought, or found already here, is that solution's now.
        await StampOwnersAsync(target, [.. writes, .. reviewed.Where(r => r.Outcome == ChangeOutcome.Already).Select(r => new ChangeWrite(r.Change, r.Change.After))], ct);
        using var rls = target.Scope();
        var current = await ExportAsync(target, ct);
        var baseline = await BaselineAsync(target, current, ct);
        // The baseline takes what the migration changed, so that is not mistaken for a local edit
        // and cut again here. Only the migration's own change, merged into the baseline: the
        // target's edits not yet cut stay a difference, as does whatever was skipped or kept.
        var wrote = writes.Select(w => w.Change.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var r in reviewed.Where(r => r.Outcome == ChangeOutcome.Already || wrote.Contains(r.Change.Id)))
        {
            var held = Value(baseline.Items, r.Change);
            var value = r.Change.Before is null || r.Change.After is null || held is null ? r.Change.After : MergedValue(r.Change, held, _ => "theirs");
            Set(baseline.Items, r.Change, AsWritten(r.Change.Kind, r.Change.Key, value, current));
        }
        Store(baseline.Row, baseline.Items, current);

        if (forward)
        {
            db.EnvironmentMigrations.Add(new EnvironmentMigration
            {
                Id = Guid.NewGuid(),
                TenantId = target.TenantId,
                EnvironmentId = target.Id,
                MigrationId = migration.MigrationId,
                OriginEnvironmentId = migration.OriginEnvironmentId,
                Name = migration.Name,
                Description = migration.Description,
                AuthorUserId = migration.AuthorUserId,
                AuthorEmail = migration.AuthorEmail,
                CreatedAt = migration.CreatedAt,
                // What this environment took: a change the reviewer left out here is not passed on
                // from here either -- the next stage is offered what this one has.
                ChangesJson = JsonSerializer.Serialize(Changes(migration).Where(c => chosen.GetValueOrDefault(c.Id) != "skip").Select(ToJson)),
                Order = await NextOrderAsync(target, ct),
                AppliedBy = userId,
                ResolutionsJson = JsonSerializer.Serialize(chosen),
                CommitSha = migration.CommitSha,
                SolutionId = SolutionIdOf(target),
            });
        }
        else
        {
            var row = await db.EnvironmentMigrations.IgnoreTenantFilter()
                .FirstAsync(m => m.EnvironmentId == target.Id && m.Id == migration.Id, ct);
            row.RolledBackAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// <see cref="Review"/>, with the code the changes and the target name read as what it holds:
    /// a site here at another environment's commit copied, its files the same, is the same site --
    /// never a change, never a conflict.
    /// </summary>
    private async Task<List<ReviewedChange>> ReviewAsync(
        TenantEnvironment target, List<ConfigChange> changes, Dictionary<string, Dictionary<string, EnvironmentConfigItem>> current,
        List<EnvironmentPolicy> policies, bool forward, CancellationToken ct, Dictionary<string, Dictionary<string, JsonElement>>? baseline = null)
    {
        var values = changes.SelectMany(c => new[] { c.Before, c.After, Value(current, c), baseline is null ? null : Value(baseline, c) }
            .Select(v => (c.Kind, c.Key, v)));
        return Review(changes, current, policies, forward, baseline, await CodeContentAsync(target, values, ct));
    }

    /// <summary>The git tree of each commit the code-pointing properties of <paramref name="values"/> name, as their kinds know it.</summary>
    private async Task<Dictionary<string, string>> CodeContentAsync(
        TenantEnvironment target, IEnumerable<(string Kind, string Key, JsonElement? Value)> values, CancellationToken ct)
    {
        var trees = new Dictionary<string, string>(StringComparer.Ordinal);
        var asked = new HashSet<string>(StringComparer.Ordinal);
        using var rls = target.Scope();
        foreach (var (kindName, key, value) in values)
        {
            if (value is not { ValueKind: JsonValueKind.Object } v || _kinds.FirstOrDefault(k => k.Kind == kindName) is not { SelfMergedProperties.Count: > 0 } kind) continue;
            foreach (var property in kind.SelfMergedProperties)
            {
                if (!v.TryGetProperty(property, out var p) || p.ValueKind != JsonValueKind.String || p.GetString() is not { } commit || !asked.Add(commit)) continue;
                if (await kind.ContentOfAsync(target.TenantId, key, commit, ct) is { } tree) trees[commit] = tree;
            }
        }
        return trees;
    }

    /// <summary>Whether <paramref name="target"/>'s value of an item is <paramref name="other"/>, its code compared by what it holds.</summary>
    public async Task<bool> SameItemAsync(TenantEnvironment target, string kind, string key, JsonElement held, JsonElement other, CancellationToken ct) =>
        Same(kind, held, other, await CodeContentAsync(target, [(kind, key, held), (kind, key, other)], ct));

    /// <summary>Whether two values of an item are the same, its code compared by what it holds (<see cref="CodeContentAsync"/>).</summary>
    private bool Same(string kind, JsonElement? a, JsonElement? b, IReadOnlyDictionary<string, string>? code)
    {
        if (Same(a, b)) return true;
        if (code is not { Count: > 0 } || a is not { ValueKind: JsonValueKind.Object } x || b is not { ValueKind: JsonValueKind.Object } y) return false;
        var properties = KindOf(kind).SelfMergedProperties;
        if (properties.Count == 0) return false;
        JsonElement Canonical(JsonElement value)
        {
            var node = JsonNode.Parse(value.GetRawText())!.AsObject();
            foreach (var property in properties)
            {
                if (node[property] is JsonValue p && p.TryGetValue<string>(out var commit) && code.TryGetValue(commit, out var tree)) node[property] = "tree:" + tree;
            }
            return JsonSerializer.SerializeToElement(node);
        }
        return JsonElement.DeepEquals(Canonical(x), Canonical(y));
    }

    private List<ReviewedChange> Review(
        IEnumerable<ConfigChange> changes,
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>> current,
        List<EnvironmentPolicy> policies,
        bool forward,
        Dictionary<string, Dictionary<string, JsonElement>>? baseline = null,
        IReadOnlyDictionary<string, string>? code = null)
    {
        var reviewed = new List<ReviewedChange>();
        foreach (var change in changes)
        {
            var now = Value(current, change);
            if (forward && Ownership(policies, change) == EnvironmentOwnership.Local)
            {
                reviewed.Add(new ReviewedChange(change, ChangeOutcome.Local, now, now, []));
            }
            else if (Same(change.Kind, now, change.After, code))
            {
                reviewed.Add(new ReviewedChange(change, ChangeOutcome.Already, now, now, []));
            }
            else if (Same(change.Kind, now, change.Before, code))
            {
                reviewed.Add(new ReviewedChange(change, ChangeOutcome.Apply, now, change.After, []));
            }
            else if (forward && change.Before is null && now is { } there && baseline is not null
                     && baseline.TryGetValue(change.Kind, out var deployed) && deployed.TryGetValue(change.Key, out var left) && Same(change.Kind, there, left, code))
            {
                // Added again over what a deployment left here (an app a rollback switched off),
                // untouched since: nobody here made it, so there is nothing of theirs to keep.
                reviewed.Add(new ReviewedChange(change, ChangeOutcome.Apply, now, change.After, []));
            }
            else if (now is null || change.Before is null || change.After is null)
            {
                // Added on both sides, or deleted on one side and changed on the other: the whole item.
                reviewed.Add(new ReviewedChange(change, ChangeOutcome.Conflict, now, change.After,
                    [new MergeConflict("", Node(now), Node(change.After))]));
            }
            else
            {
                // What the kind merges itself (a site's code, by git) is the migration's to bring.
                var own = SelfMerged(change.Kind);
                var (_, conflicts) = JsonMerge.ThreeWay(Node(change.Before), Node(now), Node(change.After), own);
                reviewed.Add(new ReviewedChange(change, conflicts.Count == 0 ? ChangeOutcome.Merge : ChangeOutcome.Conflict,
                    now, MergedValue(change, now, _ => "theirs"), conflicts));
            }
        }
        return reviewed;
    }

    /// <summary>
    /// Every added, changed and removed item between two snapshots, in kind order then key. An
    /// item whose key changed (its <see cref="EnvironmentConfigItem.LocalId"/> is the row a removed
    /// key was, by <paramref name="ids"/>) is one change carrying <see cref="ConfigChange.PreviousKey"/>,
    /// not a removal and an add: the row, and whatever points at it, stays.
    /// </summary>
    public static List<ConfigChange> Diff(
        Dictionary<string, Dictionary<string, JsonElement>> from,
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>> to,
        Dictionary<string, Dictionary<string, Guid>>? ids = null)
    {
        var changes = new List<ConfigChange>();
        foreach (var (kind, items) in to)
        {
            var before = from.GetValueOrDefault(kind) ?? [];
            var gone = new Dictionary<Guid, string>();
            foreach (var (key, row) in ids?.GetValueOrDefault(kind) ?? [])
            {
                if (before.ContainsKey(key) && !items.ContainsKey(key)) gone.TryAdd(row, key);
            }
            var renamed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, item) in items.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                JsonElement? old = before.TryGetValue(key, out var b) ? b : null;
                if (old is null && item.LocalId is { } row && gone.Remove(row, out var was))
                {
                    renamed.Add(was);
                    changes.Add(new ConfigChange(kind, key, item.Label, before[was], item.Value) { PreviousKey = was });
                }
                else if (!Same(old, item.Value)) changes.Add(new ConfigChange(kind, key, item.Label, old, item.Value));
            }
            foreach (var (key, old) in before.Where(b => !items.ContainsKey(b.Key) && !renamed.Contains(b.Key)).OrderBy(b => b.Key, StringComparer.Ordinal))
            {
                changes.Add(new ConfigChange(kind, key, null, old, null));
            }
        }
        return changes;
    }

    private static bool Same(JsonElement? a, JsonElement? b) =>
        a is null ? b is null : b is not null && JsonElement.DeepEquals(a.Value, b.Value);

    /// <summary>
    /// Writes one item through its kind as this environment resolves it (ADR 0044): variables
    /// replaced by its own values, its secrets handed to the kind's store, and where each came
    /// from kept, so it is exported as configuration said it. The one way anything is written.
    /// </summary>
    private async Task ApplyItemAsync(TenantEnvironment target, IEnvironmentConfigKind kind, string key, JsonElement? value,
        EnvironmentApplyContext context, CancellationToken ct)
    {
        if (value is null)
        {
            await kind.ApplyAsync(target.TenantId, key, null, context, ct);
            await RebindAsync(target, kind.Kind, key, context.PreviousKey, [], ct);
            return;
        }
        var (resolved, secrets, templates) = ConfigVariables.Resolve(value.Value, await VarsAsync(target, ct));
        var plain = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, expression) in secrets) plain[name] = await SecretAsync(target, ConfigVariables.SecretName(expression)!, ct);
        await kind.ApplyAsync(target.TenantId, key, resolved, context, ct);
        foreach (var (name, secret) in plain) await kind.ApplySecretAsync(target.TenantId, key, name, secret, ct);
        await RebindAsync(target, kind.Kind, key, context.PreviousKey,
            [.. templates, .. secrets.Select(s => (ConfigVariables.SecretPath(s.Key), s.Value))], ct);
    }

    private async Task RebindAsync(TenantEnvironment target, string kind, string key, string? previousKey,
        List<(string Path, string Template)> bindings, CancellationToken ct)
    {
        using var rls = target.Scope();
        // Bookkeeping beside a write the deployment or the variable route already records.
        using (audit.SuppressBulkCapture())
        {
            await db.ConfigBindings.IgnoreTenantFilter()
                .Where(b => b.EnvironmentId == target.Id && b.Kind == kind && (b.Key == key || b.Key == previousKey))
                .ExecuteDeleteAsync(ct);
        }
        if (bindings.Count == 0) return;
        db.ConfigBindings.AddRange(bindings.Select(b => new ConfigBinding
        {
            Id = Guid.CreateVersion7(), TenantId = target.TenantId, EnvironmentId = target.Id,
            Kind = kind, Key = key, Path = b.Path, Expression = b.Template,
        }));
        await db.SaveChangesAsync(ct);
    }

    private async Task<List<ConfigBinding>> BindingsAsync(TenantEnvironment environment, CancellationToken ct)
    {
        using var rls = environment.Scope();
        return await db.ConfigBindings.IgnoreTenantFilter().AsNoTracking()
            .Where(b => b.EnvironmentId == environment.Id).ToListAsync(ct);
    }

    /// <summary>The environment's plain variables, by name.</summary>
    private async Task<Dictionary<string, string>> VarsAsync(TenantEnvironment environment, CancellationToken ct)
    {
        using var rls = environment.Scope();
        return await db.EnvironmentVariables.IgnoreTenantFilter().AsNoTracking()
            .Where(v => v.EnvironmentId == environment.Id && !v.IsSecret)
            .ToDictionaryAsync(v => v.Name, v => v.Value ?? "", StringComparer.Ordinal, ct);
    }

    private async Task<string> SecretAsync(TenantEnvironment environment, string name, CancellationToken ct)
    {
        string? ciphertext;
        using (environment.Scope())
        {
            ciphertext = await db.EnvironmentVariables.IgnoreTenantFilter().AsNoTracking()
                .Where(v => v.EnvironmentId == environment.Id && v.IsSecret && v.Name == name)
                .Select(v => v.Ciphertext).FirstOrDefaultAsync(ct);
        }
        if (ciphertext is null) throw new EnvironmentMigrationException("environments.errors.missingVariable", $"secret {name} is not set in this environment");
        return System.Text.Encoding.UTF8.GetString(await transit.DecryptAsync(SecretsKey, ciphertext, ct));
    }

    /// <summary>
    /// A new environment starts with its source's plain variables, each its own to change after.
    /// Never its secrets: whoever makes an environment manages it, and could point a copied secret
    /// anywhere there. Configuration naming one fails to apply until it is set, and says which.
    /// </summary>
    private async Task CopyVariablesAsync(TenantEnvironment source, TenantEnvironment target, CancellationToken ct)
    {
        List<EnvironmentVariable> from;
        using (source.Scope())
        {
            from = await db.EnvironmentVariables.IgnoreTenantFilter().AsNoTracking().Where(v => v.EnvironmentId == source.Id && !v.IsSecret).ToListAsync(ct);
        }
        using var rls = target.Scope();
        var have = (await db.EnvironmentVariables.IgnoreTenantFilter().Where(v => v.EnvironmentId == target.Id).Select(v => v.Name).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        db.EnvironmentVariables.AddRange(from.Where(v => !have.Contains(v.Name)).Select(v => new EnvironmentVariable
        {
            Id = Guid.CreateVersion7(), TenantId = target.TenantId, EnvironmentId = target.Id,
            Name = v.Name, Value = v.Value,
        }));
        await db.SaveChangesAsync(ct);
    }

    private static JsonElement? SecretsOf(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Object } v && v.TryGetProperty(ConfigVariables.SecretsBlock, out var block) ? block : null;

    private static bool JsonEquals(JsonElement? a, JsonElement? b) =>
        a is null ? b is null : b is not null && JsonElement.DeepEquals(a.Value, b.Value);

    /// <summary>Whether <paramref name="applier"/> holds <paramref name="permission"/> in <paramref name="environment"/>.</summary>
    private async Task<bool> HoldsAsync(TenantEnvironment environment, EnvironmentApplier applier, string permission, CancellationToken ct)
    {
        if (applier.IsSuperAdmin) return true;
        if (applier.UserId is not { } userId) return false;
        using var scope = environment.Scope();
        return (await permissions.GetPermissionsAsync(environment.TenantId, userId, ct)).Contains(permission);
    }

    /// <summary>A value as a kind's own checks read it: its secrets are the engine's, not the kind's.</summary>
    private static JsonElement? WithoutSecrets(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } v || !v.TryGetProperty(ConfigVariables.SecretsBlock, out _)) return value;
        var node = JsonNode.Parse(v.GetRawText())!.AsObject();
        node.Remove(ConfigVariables.SecretsBlock);
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>The environment's variables, newest change last; a secret's value is never given.</summary>
    public async Task<List<EnvironmentVariable>> VariablesAsync(TenantEnvironment environment, CancellationToken ct)
    {
        using var rls = environment.Scope();
        return await db.EnvironmentVariables.IgnoreTenantFilter().AsNoTracking()
            .Where(v => v.EnvironmentId == environment.Id).OrderBy(v => v.Name).ToListAsync(ct);
    }

    /// <summary>Where the environment's configuration uses variables.</summary>
    public Task<List<ConfigBinding>> UsesAsync(TenantEnvironment environment, CancellationToken ct) => BindingsAsync(environment, ct);

    /// <summary>
    /// Sets a variable (a secret Transit-encrypted) and writes again every item using it, so what
    /// runs here is what configuration now resolves to — each write authorised as a deployment's is.
    /// </summary>
    public async Task SetVariableAsync(TenantEnvironment environment, string name, string value, bool secret, EnvironmentApplier applier, CancellationToken ct)
    {
        if (!ConfigVariables.IsName(name)) throw new EnvironmentMigrationException("environments.errors.badVariableName", name);
        if ((secret || await IsSecretAsync(environment, name, ct)) && !await HoldsAsync(environment, applier, Dcms.Shared.Security.PlatformPermissions.EnvironmentsSecrets, ct))
        {
            throw new EnvironmentMigrationException("environments.errors.notAllowed", Dcms.Shared.Security.PlatformPermissions.EnvironmentsSecrets);
        }
        // As configuration says it before the value moves: afterwards the live values no longer agree with it.
        var said = await ExportAsync(environment, ct);
        var uses = (await BindingsAsync(environment, ct))
            .Where(b => ConfigVariables.Names(b.Expression).Contains((secret, name)))
            .Select(b => (b.Kind, b.Key)).Distinct().ToList();
        using (environment.Scope())
        {
            var row = await db.EnvironmentVariables.IgnoreTenantFilter().FirstOrDefaultAsync(v => v.EnvironmentId == environment.Id && v.Name == name, ct);
            if (row is null)
            {
                row = new EnvironmentVariable { Id = Guid.CreateVersion7(), TenantId = environment.TenantId, EnvironmentId = environment.Id, Name = name };
                db.EnvironmentVariables.Add(row);
            }
            else if (row.IsSecret != secret && uses.Count > 0)
            {
                throw new EnvironmentMigrationException("environments.errors.variableInUse", name);
            }
            row.IsSecret = secret;
            row.Value = secret ? null : value;
            row.Ciphertext = secret ? await transit.EncryptAsync(SecretsKey, System.Text.Encoding.UTF8.GetBytes(value), ct) : null;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            row.UpdatedBy = applier.UserId;
            await db.SaveChangesAsync(ct);
        }
        var writes = uses.Where(u => said.TryGetValue(u.Kind, out var items) && items.ContainsKey(u.Key))
            .Select(u => said[u.Kind][u.Key] is var item
                ? new ChangeWrite(new ConfigChange(u.Kind, item.Key, item.Label, item.Value, item.Value), item.Value)
                : null!)
            .ToList();
        // The value is the environment's own even where deployments own the items using it.
        await RewriteAsync(environment, writes, applier, ct, configurationChanges: false);
    }

    private async Task<bool> IsSecretAsync(TenantEnvironment environment, string name, CancellationToken ct)
    {
        using var rls = environment.Scope();
        return await db.EnvironmentVariables.IgnoreTenantFilter().AnyAsync(v => v.EnvironmentId == environment.Id && v.Name == name && v.IsSecret, ct);
    }

    /// <summary>Removes a variable nothing here uses.</summary>
    public async Task DeleteVariableAsync(TenantEnvironment environment, string name, EnvironmentApplier applier, CancellationToken ct)
    {
        if (await IsSecretAsync(environment, name, ct) && !await HoldsAsync(environment, applier, Dcms.Shared.Security.PlatformPermissions.EnvironmentsSecrets, ct))
        {
            throw new EnvironmentMigrationException("environments.errors.notAllowed", Dcms.Shared.Security.PlatformPermissions.EnvironmentsSecrets);
        }
        var users = (await BindingsAsync(environment, ct)).Where(b => ConfigVariables.Names(b.Expression).Any(n => n.Name == name)).ToList();
        if (users.Count > 0)
        {
            throw new EnvironmentMigrationException("environments.errors.variableInUse",
                string.Join(", ", users.Select(u => $"{u.Kind}/{u.Key}").Distinct()));
        }
        using var rls = environment.Scope();
        using var _ = audit.SuppressBulkCapture(); // the route records environment.variable.deleted with the name
        await db.EnvironmentVariables.IgnoreTenantFilter().Where(v => v.EnvironmentId == environment.Id && v.Name == name).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Makes one setting of an item come from a variable here: the JSON pointer <paramref name="path"/>
    /// of its value (a text setting) set to <paramref name="expression"/>, or a secret the item keeps,
    /// <c>$secrets/{name}</c>, set to one <c>${{ secrets.NAME }}</c>. Written as the item's own edit,
    /// so a deployment carries the expression and every environment resolves it with its own value.
    /// </summary>
    public async Task BindVariableAsync(TenantEnvironment environment, string kind, string key, string path, string expression,
        EnvironmentApplier applier, CancellationToken ct)
    {
        var said = await ExportAsync(environment, ct);
        if (!said.TryGetValue(kind, out var items) || !items.TryGetValue(key, out var item))
        {
            throw new EnvironmentMigrationException("environments.errors.noSuchPath", $"{kind}/{key}");
        }
        var node = JsonNode.Parse(item.Value.GetRawText())!;
        if (path.StartsWith(ConfigVariables.SecretsBlock + "/", StringComparison.Ordinal))
        {
            if (ConfigVariables.SecretName(expression) is null) throw new EnvironmentMigrationException("environments.errors.secretsBlock", path);
            if (node is not JsonObject obj) throw new EnvironmentMigrationException("environments.errors.noSuchPath", path);
            var block = obj[ConfigVariables.SecretsBlock] as JsonObject ?? [];
            block[path[(ConfigVariables.SecretsBlock.Length + 1)..]] = expression;
            obj[ConfigVariables.SecretsBlock] = block;
        }
        else
        {
            if (ConfigVariables.Get(node, path) is not JsonValue v || !v.TryGetValue<string>(out _))
            {
                throw new EnvironmentMigrationException("environments.errors.noSuchPath", path);
            }
            if (!ConfigVariables.Names(expression).Any()) throw new EnvironmentMigrationException("environments.errors.missingVariable", expression);
            ConfigVariables.Set(node, path, expression);
        }
        var value = JsonSerializer.SerializeToElement(node);
        await RewriteAsync(environment, [new ChangeWrite(new ConfigChange(kind, key, item.Label, item.Value, value), value)], applier, ct);
    }

    /// <summary>Stops a setting coming from a variable: it keeps the value it has, as the item's own.</summary>
    public async Task UnbindVariableAsync(TenantEnvironment environment, string kind, string key, string path, CancellationToken ct)
    {
        using var rls = environment.Scope();
        using var _ = audit.SuppressBulkCapture(); // the route records environment.variable.unbound with the setting
        await db.ConfigBindings.IgnoreTenantFilter()
            .Where(b => b.EnvironmentId == environment.Id && b.Kind == kind && b.Key == key && b.Path == path)
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>Writes items in place here as a person's edit: authorised as a deployment, refused where deployments own the item.</summary>
    private async Task RewriteAsync(TenantEnvironment environment, List<ChangeWrite> writes, EnvironmentApplier applier, CancellationToken ct,
        bool configurationChanges = true)
    {
        if (writes.Count == 0) return;
        var policies = await PoliciesAsync(environment, ct);
        if (configurationChanges && writes.FirstOrDefault(w => Ownership(policies, w.Change) == EnvironmentOwnership.Managed) is { } managed)
        {
            throw new EnvironmentMigrationException("environments.errors.cannotApply", $"{managed.Change.Id} is left to deployments here");
        }
        var context = await AuthorizeAsync(environment, applier, writes, ct);
        foreach (var w in writes)
        {
            using var rls = environment.Scope();
            try
            {
                await ApplyItemAsync(environment, KindOf(w.Change.Kind), w.Change.Key, w.Value, context with { Before = w.Change.Before }, ct);
            }
            catch (EnvironmentConfigException ex)
            {
                throw new EnvironmentMigrationException("environments.errors.cannotApply", $"{w.Change.Id}: {ex.Message}");
            }
        }
    }

    private IEnvironmentConfigKind KindOf(string kind) =>
        _kinds.FirstOrDefault(k => k.Kind == kind)
        ?? throw new EnvironmentMigrationException("environments.errors.unknownKind", kind);

    private sealed record Baseline(
        EnvironmentBaseline Row, Dictionary<string, Dictionary<string, JsonElement>> Items, Dictionary<string, Dictionary<string, Guid>> Ids);

    /// <summary>The environment's baseline, made from <paramref name="current"/> the first time it is asked for.</summary>
    private async Task<Baseline> BaselineAsync(
        TenantEnvironment environment, Dictionary<string, Dictionary<string, EnvironmentConfigItem>> current, CancellationToken ct)
    {
        using var rls = environment.Scope();
        var solutionId = SolutionIdOf(environment);
        var row = await db.EnvironmentBaselines.IgnoreTenantFilter().FirstOrDefaultAsync(b => b.EnvironmentId == environment.Id && b.SolutionId == solutionId, ct);
        if (row is null)
        {
            var items = current.ToDictionary(
                k => k.Key, k => k.Value.ToDictionary(i => i.Key, i => i.Value.Value, StringComparer.Ordinal), StringComparer.Ordinal);
            row = new EnvironmentBaseline { Id = Guid.NewGuid(), TenantId = environment.TenantId, EnvironmentId = environment.Id, SolutionId = solutionId };
            Store(row, items, current);
            db.EnvironmentBaselines.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
                return new Baseline(row, items, IdsOf(row));
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                // Made at the same moment elsewhere — the copy job finishing, a second reader: that one stands.
                db.Entry(row).State = EntityState.Detached;
                row = await db.EnvironmentBaselines.IgnoreTenantFilter().FirstAsync(b => b.EnvironmentId == environment.Id && b.SolutionId == solutionId, ct);
            }
        }
        var held = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(row.ItemsJson) ?? [];
        if (InGit(environment))
        {
            // As the export: what git does not hold is on neither side, so it never reads as removed.
            var scope = await GitScopeAsync(environment.TenantId, ct);
            held = held.ToDictionary(k => k.Key, k => k.Value.Where(i => scope(k.Key, i.Key)).ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal),
                StringComparer.Ordinal);
        }
        // A kind added since the baseline was made starts from what the environment holds now:
        // otherwise everything of it would show as unpublished in every environment at once.
        var added = current.Keys.Where(k => !held.ContainsKey(k)).ToList();
        foreach (var kind in added)
        {
            held[kind] = current[kind].ToDictionary(i => i.Key, i => i.Value.Value, StringComparer.Ordinal);
        }
        // ADR 0045: only what this solution owns here; what another took over is no longer its.
        var ids = IdsOf(row);
        var owners = await OwnersAsync(environment, ct);
        var taken = 0;
        if (owners.Rows.Count > 0)
        {
            var owns = Owns(environment, owners, orMain: false);
            foreach (var (kind, items) in held)
            {
                taken += items.Keys.Where(key => !owns(kind, key, ids.GetValueOrDefault(kind)?.GetValueOrDefault(key))).ToList().Count(items.Remove);
            }
        }
        // A baseline from before renames were told apart learns its rows' ids from what is here now.
        if (added.Count > 0 || taken > 0 || _kinds.Any(k => k.SupportsRename && held.GetValueOrDefault(k.Kind)?.Count > 0 && !ids.ContainsKey(k.Kind)))
        {
            Store(row, held, current);
            await db.SaveChangesAsync(ct);
            ids = IdsOf(row);
        }
        return new Baseline(row, held, ids);
    }

    /// <summary>
    /// The target's policies for a deployment of <paramref name="migrations"/> from <paramref name="source"/>.
    /// ADR 0045: an item that history deletes while the source still holds it under another owner
    /// was moved away (<see cref="MoveAsync"/>), not removed: its new owner brings it here, so this
    /// deployment leaves it be, whichever of the two solutions deploys first.
    /// </summary>
    private async Task<(List<EnvironmentPolicy> Policies, List<(string Kind, string Key)> MovedAway)> DeployPoliciesAsync(
        TenantEnvironment target, TenantEnvironment source, IEnumerable<EnvironmentMigration> migrations, CancellationToken ct)
    {
        var policies = await PoliciesAsync(target, ct);
        var deleted = migrations.SelectMany(Changes).Where(c => c.After is null).Select(c => (c.Kind, c.Key)).Distinct().ToList();
        if (deleted.Count == 0) return (policies, []);
        var held = await ExportAsync(source, Owned.All, ct);
        var owners = await OwnersAsync(source, ct);
        var mine = SolutionIdOf(target);
        var moved = deleted.Where(d => held.GetValueOrDefault(d.Kind)?.GetValueOrDefault(d.Key) is { } item
            && owners.Of(d.Kind, d.Key, item.LocalId) != mine).ToList();
        return ([.. moved.Select(m => new EnvironmentPolicy { Kind = m.Kind, ItemKey = m.Key, Mode = EnvironmentOwnership.Local }), .. policies], moved);
    }

    /// <summary>What moved away is no longer the target's solution's here: main holds it until its new owner deploys.</summary>
    private async Task ReleaseAsync(TenantEnvironment target, List<(string Kind, string Key)> movedAway, CancellationToken ct)
    {
        if (SolutionIdOf(target) is not { } mine || movedAway.Count == 0) return;
        using var rls = target.Scope();
        var rows = await db.SolutionComponents.IgnoreTenantFilter().Where(c => c.EnvironmentId == target.Id && c.SolutionId == mine).ToListAsync(ct);
        db.SolutionComponents.RemoveRange(rows.Where(r => movedAway.Contains((r.Kind, r.Key))));
        await db.SaveChangesAsync(ct);
    }

    private async Task<List<EnvironmentPolicy>> PoliciesAsync(TenantEnvironment environment, CancellationToken ct)
    {
        var owners = await OwnersAsync(environment, ct);
        using var rls = environment.Scope();
        var policies = await db.EnvironmentPolicies.IgnoreTenantFilter().AsNoTracking()
            .Where(p => p.EnvironmentId == environment.Id)
            .ToListAsync(ct);
        // ADR 0045: another solution's item is not this one's to deploy here; first, as an item's own policy wins.
        var mine = SolutionIdOf(environment);
        return [.. owners.Others(mine)
            .Select(r => new EnvironmentPolicy { Kind = r.Kind, ItemKey = r.Key, Mode = EnvironmentOwnership.Local }), .. policies];
    }

    public static EnvironmentOwnership Ownership(IEnumerable<EnvironmentPolicy> policies, string kind, string key) =>
        EnvironmentPolicies.Ownership(policies, kind, key);

    /// <summary>
    /// Who owns the item a change writes. A rename writes both keys, so it is the environment's own
    /// when either is, and left to deployments when either is: a key kept local cannot be renamed
    /// away by a deployment under another name.
    /// </summary>
    public static EnvironmentOwnership Ownership(IEnumerable<EnvironmentPolicy> policies, ConfigChange change)
    {
        var mode = Ownership(policies, change.Kind, change.Key);
        if (change.PreviousKey is not { } previous) return mode;
        var was = Ownership(policies, change.Kind, previous);
        return mode == EnvironmentOwnership.Local || was == EnvironmentOwnership.Local ? EnvironmentOwnership.Local
            : mode == EnvironmentOwnership.Managed || was == EnvironmentOwnership.Managed ? EnvironmentOwnership.Managed
            : EnvironmentOwnership.Mixed;
    }

    private async Task<long> NextOrderAsync(TenantEnvironment environment, CancellationToken ct) =>
        (await db.EnvironmentMigrations.IgnoreTenantFilter()
            .Where(m => m.EnvironmentId == environment.Id)
            .MaxAsync(m => (long?)m.Order, ct) ?? 0) + 1;

    /// <summary>
    /// What the migration changed where this row was recorded: a change the reviewer left out there
    /// is not among them (rows recorded before that was dropped on recording still name it).
    /// </summary>
    public static List<ConfigChange> Changes(EnvironmentMigration migration)
    {
        var skipped = migration.ResolutionsJson is { Length: > 0 } resolutions
            ? (JsonSerializer.Deserialize<Dictionary<string, string>>(resolutions) ?? [])
                .Where(r => r.Value == "skip").Select(r => r.Key).ToHashSet(StringComparer.Ordinal)
            : [];
        return (JsonNode.Parse(migration.ChangesJson)?.AsArray() ?? [])
            .Select(n => new ConfigChange(
                n!["kind"]!.GetValue<string>(),
                n["key"]!.GetValue<string>(),
                n["label"]?.GetValue<string>(),
                Element(n["before"]),
                Element(n["after"]))
            {
                PreviousKey = n["previousKey"]?.GetValue<string>(),
            })
            .Where(c => !skipped.Contains(c.Id))
            .ToList();
    }

    private static JsonElement? Element(JsonNode? node) =>
        node is null ? null : JsonSerializer.SerializeToElement(node);

    private static object ToJson(ConfigChange c) =>
        new { kind = c.Kind, key = c.Key, previousKey = c.PreviousKey, label = c.Label, before = c.Before, after = c.After };

    private static void Set(Dictionary<string, Dictionary<string, JsonElement>> items, string kind, string key, JsonElement? value)
    {
        if (!items.TryGetValue(kind, out var map)) items[kind] = map = new(StringComparer.Ordinal);
        if (value is { } v) map[key] = v;
        else map.Remove(key);
    }

    /// <summary>A change's value set at its key, the key it renamed away from cleared.</summary>
    private static void Set(Dictionary<string, Dictionary<string, JsonElement>> items, ConfigChange change, JsonElement? value)
    {
        if (change.PreviousKey is { } previous) Set(items, change.Kind, previous, null);
        Set(items, change.Kind, change.Key, value);
    }

    private static void SetItem(Dictionary<string, Dictionary<string, EnvironmentConfigItem>> items, ConfigChange change, JsonElement? value)
    {
        if (change.PreviousKey is { } previous) SetItem(items, change.Kind, previous, null, null);
        SetItem(items, change.Kind, change.Key, change.Label, value);
    }

    /// <summary>What <paramref name="items"/> hold for the change's item: at its key, or the key a rename takes it from.</summary>
    private static JsonElement? Value(Dictionary<string, Dictionary<string, EnvironmentConfigItem>> items, ConfigChange change) =>
        Value(items, change.Kind, change.Key) ?? (change.PreviousKey is { } previous ? Value(items, change.Kind, previous) : null);

    private static JsonElement? Value(Dictionary<string, Dictionary<string, JsonElement>> items, ConfigChange change)
    {
        if (items.TryGetValue(change.Kind, out var map) && map.TryGetValue(change.Key, out var v)) return v;
        return change.PreviousKey is { } previous && map is not null && map.TryGetValue(previous, out var p) ? p : null;
    }

    private static JsonElement? Value(Dictionary<string, Dictionary<string, EnvironmentConfigItem>> items, string kind, string key) =>
        items.TryGetValue(kind, out var map) && map.TryGetValue(key, out var item) ? item.Value : null;

    /// <summary>
    /// Writes <paramref name="items"/> as the baseline, with the row each key of a renaming kind is
    /// in <paramref name="current"/> — or was, for a key no longer there.
    /// </summary>
    private void Store(EnvironmentBaseline row, Dictionary<string, Dictionary<string, JsonElement>> items,
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>> current)
    {
        var held = IdsOf(row);
        var ids = new Dictionary<string, Dictionary<string, Guid>>(StringComparer.Ordinal);
        foreach (var kind in _kinds.Where(k => k.SupportsRename).Select(k => k.Kind))
        {
            var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var key in items.GetValueOrDefault(kind)?.Keys ?? Enumerable.Empty<string>())
            {
                if (current.GetValueOrDefault(kind)?.GetValueOrDefault(key)?.LocalId is { } id) map[key] = id;
                else if (held.GetValueOrDefault(kind)?.TryGetValue(key, out var was) == true) map[key] = was;
            }
            ids[kind] = map;
        }
        row.ItemsJson = Serialize(items);
        row.IdsJson = JsonSerializer.Serialize(ids);
        row.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static Dictionary<string, Dictionary<string, Guid>> IdsOf(EnvironmentBaseline row) =>
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Guid>>>(row.IdsJson is { Length: > 0 } json ? json : "{}") ?? [];

    private static void SetItem(
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>> items, string kind, string key, string? label, JsonElement? value)
    {
        if (!items.TryGetValue(kind, out var map)) items[kind] = map = new(StringComparer.Ordinal);
        if (value is { } v) map[key] = new EnvironmentConfigItem(key, v) { Label = label };
        else map.Remove(key);
    }

    private static string Serialize(Dictionary<string, Dictionary<string, JsonElement>> items) => JsonSerializer.Serialize(items);
}

/// <summary>A migration that cannot go ahead as asked; <see cref="Key"/> is an i18n key.</summary>
public sealed class EnvironmentMigrationException(string key, string? detail = null) : Exception(detail ?? key)
{
    public string Key { get; } = key;
    public string? Detail { get; } = detail;
}
