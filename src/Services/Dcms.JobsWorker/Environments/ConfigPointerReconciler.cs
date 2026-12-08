using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC1.6: every workspace held in git, its environments checked against their branches
/// (<see cref="EnvironmentMigrator.ReconcileAsync"/>). What disagrees is logged as an error, so an
/// alert on this service's error log reaches someone; one workspace failing does not stop the rest.
/// </summary>
public sealed class ConfigPointerReconciler(IServiceProvider services, ILogger<ConfigPointerReconciler> logger)
    : IJobHandler<RecurringTick>
{
    public const string Kind = "environments.git-reconcile";

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context)
    {
        List<Guid> tenants;
        using (var scope = services.CreateScope())
        using (RlsScope.Platform())
        {
            // rls: platform -- which tenants are held in git, nothing about them.
            tenants = (await scope.ServiceProvider.GetRequiredService<TenancyDbContext>().Tenants.IgnoreQueryFilters().AsNoTracking()
                    .Where(t => t.GitConfigAt != null).Select(t => t.Id).ToListAsync(context.Cancellation))
                .Select(Guid.Parse).ToList();
        }
        var disagreeing = 0;
        foreach (var tenantId in tenants)
        {
            try
            {
                using var scope = services.CreateScope();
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
        return new { tenants = tenants.Count, disagreeing };
    }
}
