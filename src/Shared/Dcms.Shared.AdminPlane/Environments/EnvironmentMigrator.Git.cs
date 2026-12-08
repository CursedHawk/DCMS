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
        var tree = new ConfigTree(_kinds);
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
            foreach (var source in Sources(input.Environments, x))
            {
                var fork = Copy(input.Baselines[source.Id]);
                foreach (var migration in Enumerable.Reverse(input.Pending[(source.Id, x.Id)]))
                {
                    foreach (var change in Enumerable.Reverse(Changes(migration))) Set(fork, change.Inverse(), change.Before);
                }
                head = await Commit(fork, head is null ? [] : [head], $"{source.Name} as {x.Name} last took it");
                forks[(source.Id, x.Id)] = (head, fork);
            }
            tips[x.Id] = await Commit(mine, head is null ? [] : [head], $"{x.Name} as it was deployed when its configuration moved to git");
        }

        foreach (var x in input.Environments)
        {
            var branch = x.BranchName;
            if (!await git.PushAsync(branch, tips[x.Id], await git.ResolveAsync(branch, ct), ct))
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
                using (x.Scope())
                {
                    var baseline = await db.EnvironmentBaselines.IgnoreTenantFilter().FirstAsync(b => b.EnvironmentId == x.Id, ct);
                    baseline.CommitSha = tips[x.Id];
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
}
