using System.Security.Cryptography;
using System.Text;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Audit;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.AdminApi.Environments.Config;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC4.5: a configuration branch matching the workspace's <see cref="Tenant.PreviewBranches"/>
/// gets an environment of its own. It is a feature environment forked from the first stage's committed
/// state (no data copied), on its own branch <c>preview/&lt;branch&gt;</c>, taking deployments from that
/// branch alone and deploying each checked push of it at once. Deleting the branch deletes it.
/// ADR 0045 part 2: so too a branch of a solution's repository matching its
/// <see cref="Solution.PreviewBranches"/> (or started with a preview): the environment is forked from
/// the first stage that holds the solution, and only that solution follows the branch there. A
/// deployment that takes the whole branch somewhere else (merged) removes it too, and with it go the
/// preview's own branches.
/// </summary>
public sealed class PreviewEnvironments(
    TenancyDbContext db, EnvironmentStore environments, EnvironmentMigrator migrator, WorkspaceMembers members,
    TenantDeleter deleter, ConfigRepository repository, IAuditRecorder audit, ILogger<PreviewEnvironments> logger)
{
    public const string Prefix = PreviewNames.Prefix;

    public static string BranchOf(string branch) => PreviewNames.BranchOf(branch);

    public static string KeyOf(Solution? solution, string branch) => PreviewNames.KeyOf(solution, branch);

    public static string NameOf(string branch) => PreviewNames.NameOf(branch);

    public static bool IsPreviewOf(TenantEnvironment target, string branch) => PreviewNames.IsPreviewOf(target, branch);

    /// <summary>
    /// The branch's preview environment, made now if it has none and its patterns want one, or
    /// <paramref name="from"/> is given (a change started with a preview, forked from there).
    /// </summary>
    /// <param name="lane">ADR 0048: pushed to that lane's own repository, so previewed from one of its stages.</param>
    public async Task<TenantEnvironment?> EnsureAsync(Guid tenantId, string branch, CancellationToken ct, Solution? solution = null, TenantEnvironment? from = null,
        Guid? lane = null)
    {
        if (PreviewNames.IsPreviewBranch(branch) || !BranchPatterns.IsBranchName(branch)) return null;
        if (solution is { IsMain: true }) solution = null;
        var key = KeyOf(solution, branch);
        environments.Evict(tenantId);
        var all = await environments.ListAsync(tenantId, ct);
        if (all.FirstOrDefault(e => e.Name == NameOf(key) && e.Purpose == EnvironmentPurpose.Feature) is { } existing) return existing;
        if (from is null)
        {
            string? patterns;
            using (RlsScope.Tenant(tenantId))
            {
                patterns = solution is not null ? solution.PreviewBranches
                    : await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString()).Select(t => t.PreviewBranches).FirstOrDefaultAsync(ct);
            }
            if (!BranchPatterns.Matches(patterns, branch)) return null;
        }
        // An environment's own branch is no change of anyone's.
        var holding = new List<TenantEnvironment>();
        foreach (var e in all.Where(e => e.HeadCommit is not null && (lane is null || e.Lane == lane)))
        {
            if (solution is null) holding.Add(e);
            else holding.AddRange((await migrator.SolutionViewsAsync(e, ct)).Where(v => v.Solution!.Id == solution.Id && v.HeadCommit is not null));
        }
        if (holding.Any(e => e.BranchName == branch)) return null;
        // The front stage of the main lane holding it, else of another lane (ADR 0046).
        var source = from ?? all.Where(e => e.Purpose == EnvironmentPurpose.Stage && holding.Any(h => h.Id == e.Id))
                         .OrderBy(e => e.LaneId is null ? 0 : 1).ThenBy(e => e.Order).FirstOrDefault()
                     ?? all.SingleOrDefault(e => e.IsProduction && holding.Any(h => h.Id == e.Id));
        if (source is null) return null;
        string? identifier;
        using (RlsScope.Tenant(tenantId))
        {
            identifier = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString()).Select(t => t.Identifier).FirstOrDefaultAsync(ct);
        }
        if (identifier is null || await Dcms.AdminApi.Tenancy.RealmNames.TakenAsync(db, Dcms.AdminApi.Tenancy.RealmNames.Of(identifier, NameOf(key)), ct))
        {
            logger.LogWarning("No preview environment for {Branch} in workspace {Tenant}: another workspace's sign-in realm has its name.", key, tenantId);
            return null;
        }
        var created = new TenantEnvironment
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = NameOf(key), Order = source.Order,
            Purpose = EnvironmentPurpose.Feature, ForkedFrom = source.Id, PromotesFrom = [], LaneId = source.LaneId,
            Branch = PreviewNames.BranchOf(solution, branch),
            // Main follows the branch only in main's preview; in a solution's, only that solution does.
            BranchSources = solution is null ? branch : null, AutoDeployFrom = solution is null ? branch : null,
        };
        using (RlsScope.Tenant(tenantId))
        {
            db.Environments.Add(created);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another push of the same branch made it first.
                db.ChangeTracker.Clear();
                environments.Evict(tenantId);
                return (await environments.ListAsync(tenantId, ct)).FirstOrDefault(e => e.Name == NameOf(key));
            }
        }
        environments.Evict(tenantId);
        try
        {
            await members.SeedAsync(created, source, ct);
            await EnvironmentLock.RunAsync(db, created.Id, ct, async () =>
            {
                await migrator.CopyAsync(created, source, ct);
                return true;
            });
            using (RlsScope.Tenant(tenantId))
            {
                await db.Environments.IgnoreTenantFilter().Where(e => e.TenantId == tenantId && e.Id == created.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.ReadyAt, DateTimeOffset.UtcNow), ct);
            }
            // The copy gave every solution the environment's own pipeline; here only the previewed one follows its branch.
            // (A solution's installs are visible in their environment's scope only.)
            using (created.Scope())
            {
                var followed = solution?.Id;
                await db.SolutionEnvironments.IgnoreTenantFilter().Where(s => s.TenantId == tenantId && s.EnvironmentId == created.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.BranchSources, r => r.SolutionId == followed ? branch : null)
                        .SetProperty(r => r.AutoDeployFrom, r => r.SolutionId == followed ? branch : null), ct);
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            logger.LogWarning(failure, "Preview environment for {Branch} could not be set up; removing it.", key);
            await deleter.DeleteEnvironmentAsync(tenantId, created.Id, CancellationToken.None);
            environments.Evict(tenantId);
            throw;
        }
        audit.Record(AuditActions.EnvironmentCreated).InTenant(tenantId)
            .For("environment", created.Id, created.Name).With("from", source.Name).With("preview", key);
        await audit.FlushAsync(ct);
        environments.Evict(tenantId);
        return (await environments.ListAsync(tenantId, ct)).First(e => e.Id == created.Id);
    }

    /// <summary>
    /// Deletes the preview environment of <paramref name="branch"/> (of <paramref name="solution"/>,
    /// main when null), if it has one, and the branches it kept in every repository.
    /// </summary>
    public async Task<bool> RemoveAsync(Guid tenantId, string branch, CancellationToken ct, Solution? solution = null)
    {
        environments.Evict(tenantId);
        if ((await environments.ListAsync(tenantId, ct)).FirstOrDefault(e => e.Name == NameOf(KeyOf(solution, branch)) && e.Purpose == EnvironmentPurpose.Feature)
            is not { } preview)
        {
            return false;
        }
        var branches = new List<(string Repo, string Branch)>();
        if (preview.HeadCommit is not null)
        {
            branches.Add((await migrator.RepoNameAsync(preview, ct), preview.BranchName));
            foreach (var view in await migrator.SolutionViewsAsync(preview, ct))
            {
                if (view.HeadCommit is not null) branches.Add((await migrator.RepoNameAsync(view, ct), view.BranchName));
            }
        }
        await deleter.DeleteEnvironmentAsync(tenantId, preview.Id, ct);
        environments.Evict(tenantId);
        foreach (var (repo, name) in branches)
        {
            try
            {
                await repository.DeleteBranchAsync(repo, name, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The environment is gone; a branch left behind is only clutter.
                logger.LogWarning(ex, "Branch {Branch} of {Repo} stayed after its preview went.", name, repo);
            }
        }
        return true;
    }
}
