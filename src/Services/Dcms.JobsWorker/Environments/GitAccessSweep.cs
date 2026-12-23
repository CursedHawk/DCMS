using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Every member of every workspace, their git access put in step (<see cref="RepoAccessReconciler"/>):
/// grants are best-effort where they happen (a role change, a conversion), so one that failed, or a
/// repository made or renamed since, is caught here within the hour. So is a removed member whose access stayed.
/// </summary>
public sealed class GitAccessSweep(IServiceProvider services, ILogger<GitAccessSweep> logger) : IJobHandler<RecurringTick>
{
    public const string Kind = "git.access-sweep";

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context)
    {
        List<(Guid TenantId, Guid UserId, string Email)> members;
        List<(Guid Id, string Slug)> workspaces;
        using (var scope = services.CreateScope())
        using (RlsScope.Platform())
        {
            // rls: platform -- every membership's user and email, and every workspace's slug, to put git access in step.
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            workspaces = (await db.Tenants.AsNoTracking().Select(t => new { t.Id, t.Identifier }).ToListAsync(context.Cancellation))
                .Select(t => (Guid.Parse(t.Id!), t.Identifier!)).ToList();
            members = (await db.Memberships.IgnoreQueryFilters().AsNoTracking()
                .Select(m => new { m.TenantId, m.UserId, m.Email }).ToListAsync(context.Cancellation))
                .Select(m => (m.TenantId, m.UserId, m.Email)).ToList();
        }
        foreach (var (tenantId, userId, email) in members)
        {
            using var scope = services.CreateScope();
            // Logs and audits its own failures, one repository at a time.
            await scope.ServiceProvider.GetRequiredService<RepoAccessReconciler>().ReconcileUserAsync(tenantId, userId, email, context.Cancellation);
        }
        foreach (var (id, slug) in workspaces)
        {
            using var scope = services.CreateScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<RepoAccessReconciler>().ReconcileLeaversAsync(id, slug, context.Cancellation);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not check workspace {Slug} for git access of former members.", slug); // the next hour tries again
            }
        }
        return new { members = members.Count };
    }
}
