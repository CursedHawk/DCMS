using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Propagation;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Analytics;
using Microsoft.EntityFrameworkCore;
using Dcms.Shared.Data.Rls;

namespace Dcms.AdminApi.Analytics;

/// <summary>
/// Deletes raw analytics events older than the retention window, keeping the daily rollups
/// forever.
///
/// <para><b>Why this exists.</b> <c>analytics.events</c> had no retention at all. Every
/// pageview from every tenant site accumulated indefinitely on a host with 40 GB free, and
/// nothing in the platform would have said so until Postgres could not write. The rollups next
/// to it already hold the aggregate — that is what <c>daily_rollups</c> is for — so keeping raw
/// rows past the window the dashboards query buys precision nobody asks for at a cost that
/// compounds daily.</para>
///
/// <para><b>What is kept.</b> Rollups, permanently. The visitor-traffic view reads from those,
/// which is why the analytics dashboards still answer questions about last year while raw
/// events are pruned at 90 days. Dimensional breakdowns — country, device, browser, UTM — come
/// from raw events and therefore stop at the window; that is the trade, and it is stated on the
/// dashboard.</para>
///
/// <para><b>Deleted in bounded batches, not one statement.</b> A single
/// <c>DELETE FROM analytics.events WHERE "OccurredAt" &lt; …</c> on a first run against years
/// of rows would hold one transaction open across the whole table, block the ingest consumer
/// behind it, and generate more WAL than the disk this is protecting can spare. Ten thousand
/// rows at a time, with a ceiling per pass, means the first run takes several days to catch up
/// and never once holds a long transaction.</para>
///
/// <para><b>What the audit log gets.</b> A set-based delete leaves no before-image, and there
/// will not be one — reading ten thousand rows purely to log that they were deleted would
/// double the cost of the job that exists to protect the disk. So the per-statement capture is
/// suppressed and one <c>analytics.retention.pruned</c> record is written for the whole pass,
/// carrying the policy, the cutoff and the count. Twenty records saying "a table got shorter"
/// is strictly less informative than one saying what removed how much and why, and the batching
/// is an implementation detail of not holding a long transaction.</para>
///
/// <para><b>One replica per pass</b>, elected by a Postgres advisory lock. The batching above
/// exists to cap the WAL a single run generates; N replicas each running the full pass would
/// multiply that by N, which defeats the cap on the exact resource the job protects.</para>
/// </summary>
public sealed class AnalyticsRetentionWorker(
    IServiceProvider services,
    IConfiguration configuration,
    ILogger<AnalyticsRetentionWorker> logger) : IJobHandler<RecurringTick>
{
    /// <summary>
    /// One statement's worth. Small enough that the lock it takes is uninteresting to the
    /// ingest consumer running alongside it.
    /// </summary>
    private const int BatchSize = 10_000;

    /// <summary>
    /// Ceiling per pass. Caps the WAL a single run can generate, so catching up on a large
    /// backlog is spread across passes instead of landing as one disk-filling burst — which
    /// would be an ironic way for a disk-protection job to take the host down.
    /// </summary>
    private const int MaxBatchesPerPass = 20;

    // rls: RlsScope.Platform, every tenant's overrides.
    private const string ShortestSql = """
        SELECT MIN((t."Limits" ->> {0})::int) AS "Value" FROM tenancy.tenants t WHERE jsonb_exists(t."Limits", {0})
        """;

    // rls: RlsScope.Platform, every tenant's events, each against its own workspace's days.
    private const string DeleteSql = """
        DELETE FROM analytics.events WHERE "Id" IN (
            SELECT e."Id" FROM analytics.events e
            LEFT JOIN tenancy.tenants t ON t."Id" = e."TenantId"::text
            WHERE e."OccurredAt" < {0}
              AND e."OccurredAt" < now() - make_interval(days => COALESCE((t."Limits" ->> {1})::int, {2}))
            ORDER BY e."Id" LIMIT {3})
        """;

    /// <summary>One pass, as a recurring ledger job (ADR 0036): scheduled in JobsWorkerServices.</summary>
    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context)
    {
        await RunOnceAsync(context.Cancellation);
        return null;
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
    // Retention is cross-tenant by nature (ADR 0015).
    using var rls = RlsScope.Platform();
        var connectionString = configuration.GetConnectionString("Postgres");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            logger.LogWarning("ConnectionStrings:Postgres is not configured; skipping analytics retention.");
            return;
        }

        // Whichever replica gets here first does this pass; the others skip and retry next
        // interval. Six-hourly work with a 90-day window loses nothing by waiting.
        await using var leadership = await PostgresAdvisoryLock.TryAcquireAsync(
            connectionString, PostgresAdvisoryLock.AnalyticsRetentionLockKey, logger, ct);

        if (leadership is null)
        {
            logger.LogDebug("Another replica is running analytics retention; skipping this pass.");
            return;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
        var recorder = scope.ServiceProvider.GetRequiredService<IAuditRecorder>();
        var auditScope = scope.ServiceProvider.GetRequiredService<AuditScope>();
        var ambient = scope.ServiceProvider.GetRequiredService<AuditAmbient>();
        using var ambientScope = ambient.Enter(auditScope);

        // One record for the pass instead of one per batch. See the class remarks.
        using var bulkSuppressed = auditScope.SuppressBulkCapture();

        // Each workspace keeps its own number of days (ADR 0043, a per-tenant limit). Rows newer
        // than the shortest of them can be nobody's to delete, which keeps the scan on the index.
        var days = (int)TenantLimits.Get(TenantLimits.AnalyticsRetentionDays).Default!.Value;
        var shortest = (await db.Database.SqlQueryRaw<int?>(ShortestSql, TenantLimits.AnalyticsRetentionDays).ToListAsync(ct))
            .FirstOrDefault() is { } least && least < days ? least : days;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-shortest);

        var total = 0;
        for (var batch = 0; batch < MaxBatchesPerPass && !ct.IsCancellationRequested; batch++)
        {
            var deleted = await db.Database.ExecuteSqlRawAsync(DeleteSql, [cutoff, TenantLimits.AnalyticsRetentionDays, days, BatchSize], ct);

            total += deleted;
            if (deleted < BatchSize)
            {
                break;
            }
        }

        if (total > 0)
        {
            recorder.Record(AuditActions.AnalyticsPruned)
                .Platform()
                .As(AuditCategory.TenantState)
                .For("analytics", "events", $"raw events older than {days} days")
                .With("cutoff", cutoff.ToString("O"))
                .With("retentionDays", days)
                .With("rowsDeleted", total);

            await recorder.FlushAsync(ct);

            logger.LogInformation(
                "Analytics retention removed {Rows} raw event(s) past their workspace's retention (default {Days} days). Daily rollups are unaffected and are kept indefinitely.",
                total,
                days);
        }
    }
}
