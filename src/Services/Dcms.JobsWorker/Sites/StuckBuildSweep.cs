using Dcms.Shared.Audit;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Jobs;
using Dcms.Shared.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Sites;

/// <summary>
/// Ends builds whose builder died, or could not write down that they failed: a site's next publish
/// does it too (<see cref="SiteBuilds.ReapStaleBuildsAsync"/>), but until one comes nobody was told.
/// </summary>
public sealed class StuckBuildSweep(IServiceScopeFactory scopes, IEventPublisher events, IJobReporter reporter) : IJobHandler<RecurringTick>
{
    public const string Kind = "sites.stuck-builds";

    // Far past what a build may take. A queued one may only be waiting for its turn, and is given
    // what the job ledger gives it.
    private static readonly TimeSpan Building = TimeSpan.FromHours(1);
    private static readonly TimeSpan Queued = TimeSpan.FromHours(3);
    private const string Reason = "Build timed out: the builder stopped without a result.";

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context) =>
        new { failed = await RunOnceAsync(context.Cancellation) };

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
        // Each ended build is announced and reported on the jobs ledger: no per-statement record as well.
        using var quiet = scope.ServiceProvider.GetRequiredService<AuditScope>().SuppressBulkCapture();
        var (building, queued) = (now - Building, now - Queued);
        var stuck = db.Builds.IgnoreTenantFilter().Where(b =>
            (b.Status == SiteBuildStatus.Building && b.CreatedAt < building) || (b.Status == SiteBuildStatus.Queued && b.CreatedAt < queued));
        List<(Guid Id, Guid TenantId, Guid EnvironmentId, Guid SiteId, bool Audit)> found;
        using (RlsScope.Platform())
        {
            // rls: platform -- which builds of any workspace are stuck; each is ended as its own.
            found = (await stuck.Select(b => new { b.Id, b.TenantId, b.EnvironmentId, b.SiteId, b.AuditToken }).ToListAsync(ct))
                .Select(b => (b.Id, b.TenantId, b.EnvironmentId, b.SiteId, b.AuditToken != null)).ToList();
        }
        var failed = 0;
        foreach (var build in found)
        {
            using var rls = RlsScope.Environment(build.TenantId, build.EnvironmentId);
            // Committed only once announced, so a build whose event did not go out is found again.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Still stuck: the builder may have finished it since.
            if (await stuck.Where(b => b.Id == build.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(b => b.Status, SiteBuildStatus.Failed)
                    .SetProperty(b => b.Error, Reason)
                    .SetProperty(b => b.CompletedAt, now), ct) == 0)
            {
                continue;
            }
            // An audit build's failure is the audit's to report (#649).
            if (!build.Audit)
            {
                await events.PublishAsync(Subjects.SiteBuildFailed, new SiteBuildFailed(
                    Guid.NewGuid(), now, build.TenantId, build.SiteId, build.Id, Reason, build.EnvironmentId), ct);
            }
            await tx.CommitAsync(ct);
            await reporter.FailedAsync(build.Id, build.TenantId, "jobs.error.buildFailed", Reason, ct);
            failed++;
        }
        return failed;
    }
}
