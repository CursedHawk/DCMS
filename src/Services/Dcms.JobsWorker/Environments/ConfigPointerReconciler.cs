using Dcms.AdminApi.Environments.Config;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC1.6: every workspace held in git, its environments checked against their branches
/// (<see cref="EnvironmentMigrator.ReconcileAsync"/>). What disagrees is logged as an error, so an
/// alert on this service's error log reaches someone; one workspace failing does not stop the rest.
/// A workspace not in git yet (GC2.6: its conversion at creation failed, or never ran) gets its
/// conversion queued again, unless its dry run names blockers, which only a person can clear.
/// Each workspace's site and app rows are also moved onto their environment's own branches
/// (<see cref="CodeBranchHomes"/>, ADR 0045).
/// </summary>
public sealed class ConfigPointerReconciler(IServiceProvider services, ILogger<ConfigPointerReconciler> logger)
    : IJobHandler<RecurringTick>
{
    public const string Kind = "environments.git-reconcile";

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context)
    {
        List<Guid> tenants;
        List<Guid> outside;
        using (var scope = services.CreateScope())
        using (RlsScope.Platform())
        {
            // rls: platform -- which tenants are held in git, nothing about them.
            var all = await scope.ServiceProvider.GetRequiredService<TenancyDbContext>().Tenants.IgnoreQueryFilters().AsNoTracking()
                .Select(t => new { t.Id, t.GitConfigAt }).ToListAsync(context.Cancellation);
            tenants = [.. all.Where(t => t.GitConfigAt != null).Select(t => Guid.Parse(t.Id))];
            outside = [.. all.Where(t => t.GitConfigAt == null).Select(t => Guid.Parse(t.Id))];
        }
        var queued = 0;
        bool gitOn;
        using (var scope = services.CreateScope()) gitOn = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Enabled;
        if (outside.Count > 0 && gitOn)
        {
            foreach (var tenantId in outside)
            {
                try
                {
                    using var scope = services.CreateScope();
                    var plan = await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().PlanConversionAsync(tenantId, context.Cancellation);
                    if (plan.Blockers.Count > 0)
                    {
                        logger.LogWarning("Workspace {Tenant} is not in git and cannot be converted: {Blockers}", tenantId, string.Join("; ", plan.Blockers));
                        continue;
                    }
                    await scope.ServiceProvider.GetRequiredService<IJobQueue>().EnqueueAsync(new JobSpec(
                        EnvironmentJobKinds.GitConvert, tenantId, new EnvironmentGitConvertPayload(null),
                        "jobs.kinds.environmentGitConvert.title",
                        RequiredPermission: Dcms.Shared.Security.PlatformPermissions.EnvironmentsManage, MaxAttempts: 1,
                        LinkPath: "/settings/environments"), context.Cancellation);
                    queued++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Could not queue the git conversion of workspace {Tenant}.", tenantId);
                }
            }
        }
        var disagreeing = 0;
        var rehomed = 0;
        var laneRepos = 0;
        foreach (var tenantId in tenants)
        {
            try
            {
                using var scope = services.CreateScope();
                // ADR 0048: a repository per lane (a no-op once the workspace has them).
                if (await scope.ServiceProvider.GetRequiredService<LaneRepoConversion>().ConvertAsync(tenantId, context.Cancellation)) laneRepos++;
                // Hooks made before they heard branch deletions (a no-op once they do).
                List<string> repos;
                using (RlsScope.Platform())
                {
                    // rls: platform -- this one tenant's configuration and solution repository names.
                    var tenancy = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
                    var id = tenantId.ToString();
                    repos = [.. await tenancy.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => t.Id == id && t.ConfigRepoFullName != null)
                            .Select(t => t.ConfigRepoFullName!).ToListAsync(context.Cancellation),
                        .. await tenancy.EnvironmentLanes.IgnoreQueryFilters().AsNoTracking().Where(l => l.TenantId == tenantId && l.RepoFullName != null)
                            .Select(l => l.RepoFullName!).ToListAsync(context.Cancellation),
                        .. await tenancy.Solutions.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId && s.RepoFullName != null)
                            .Select(s => s.RepoFullName!).ToListAsync(context.Cancellation)];
                }
                await scope.ServiceProvider.GetRequiredService<ConfigRepository>().EnsureHooksAsync(repos, context.Cancellation);
                // ADR 0045: each environment's code on its own branches (a no-op once they are).
                rehomed += await scope.ServiceProvider.GetRequiredService<CodeBranchHomes>().RehomeAsync(tenantId, context.Cancellation);
                foreach (var problem in await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().ReconcileAsync(tenantId, context.Cancellation))
                {
                    disagreeing++;
                    logger.LogError("Configuration branch disagrees in workspace {Tenant}: {Problem}", tenantId, problem);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not check the configuration branches of workspace {Tenant}.", tenantId);
            }
        }
        return new { tenants = tenants.Count, disagreeing, conversionsQueued = queued, rehomed, laneRepos };
    }
}
