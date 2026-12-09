using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Every member of every workspace, their git access put in step (<see cref="RepoAccessReconciler"/>):
/// grants are best-effort where they happen (a role change, a conversion), so one that failed, or a
/// repository made or renamed since, is caught here within the hour.
/// </summary>
public sealed class GitAccessSweep(IServiceProvider services) : IJobHandler<RecurringTick>
{
    public const string Kind = "git.access-sweep";

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context)
    {
        List<(Guid TenantId, Guid UserId, string Email)> members;
        using (var scope = services.CreateScope())
        using (RlsScope.Platform())
        {
            // rls: platform -- every membership's user and email, to put their git access in step.
            members = (await scope.ServiceProvider.GetRequiredService<TenancyDbContext>().Memberships.IgnoreQueryFilters().AsNoTracking()
                .Select(m => new { m.TenantId, m.UserId, m.Email }).ToListAsync(context.Cancellation))
                .Select(m => (m.TenantId, m.UserId, m.Email)).ToList();
        }
        foreach (var (tenantId, userId, email) in members)
        {
            using var scope = services.CreateScope();
            // Logs and audits its own failures, one repository at a time.
            await scope.ServiceProvider.GetRequiredService<RepoAccessReconciler>().ReconcileUserAsync(tenantId, userId, email, context.Cancellation);
        }
        return new { members = members.Count };
    }
}
