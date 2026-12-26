using System.Text.Json;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Cms;
using Microsoft.EntityFrameworkCore;
using Dcms.Shared.Data.Rls;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Cms;

/// <summary>
/// Publishes due scheduled content. Polls every 15s and claims rows with
/// FOR UPDATE SKIP LOCKED inside a transaction, so multiple admin-api replicas
/// can run this concurrently and each due item publishes exactly once. The
/// content.published event is written to the same outbox as manual publishes.
/// </summary>
public sealed class ScheduledPublishWorker(
    IServiceProvider services, IConfiguration configuration, ILogger<ScheduledPublishWorker> logger)
    : BackgroundService
{
    private readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(configuration.GetValue("Scheduler:PollSeconds", 15));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessDueAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Scheduled-publish poll failed; retrying.");
            }
            await Task.Delay(_pollInterval, stoppingToken);
        }
    }

    private async Task ProcessDueAsync(CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CmsDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Claim due rows; SKIP LOCKED lets sibling replicas grab disjoint sets.
        // Columns are EF's default PascalCase identifiers (only the table name is
        // snake_cased), so they must be double-quoted in raw SQL.
        var due = await db.ScheduledPublishes.FromSqlRaw(
            """
            SELECT * FROM cms.scheduled_publishes
            WHERE "Status" = 'Pending' AND "PublishAt" <= now()
            ORDER BY "PublishAt"
            FOR UPDATE SKIP LOCKED
            LIMIT 50
            """).ToListAsync(ct);

        if (due.Count == 0)
        {
            await tx.RollbackAsync(ct);
            return;
        }

        // The claim above reads cms.scheduled_publishes, which carries no policy (ADR 0005 exempts
        // it: this scan is its whole purpose). Each item is then published as its schedule's own
        // tenant and saved before the next, still inside the claim's transaction -- so an item id
        // that pointed into another tenant is "not found" rather than published (ADR 0015).
        foreach (var schedule in due)
        {
            using var rls = RlsScope.Environment(schedule.TenantId, schedule.EnvironmentId);
            var item = await db.ContentItems.IgnoreTenantFilter()
                .FirstOrDefaultAsync(c => c.Id == schedule.ItemId && c.TenantId == schedule.TenantId, ct);
            if (item is null)
            {
                schedule.Status = ScheduledPublishStatus.Failed;
                schedule.Error = "Content item not found.";
                schedule.ProcessedAt = DateTimeOffset.UtcNow;
                continue;
            }

            item.PublishedVersionId = schedule.VersionId;
            item.Status = ContentStatus.Published;
            item.PublishedAt = DateTimeOffset.UtcNow;
            item.UpdatedAt = item.PublishedAt.Value;

            var evt = new ContentPublished(Guid.NewGuid(), DateTimeOffset.UtcNow,
                schedule.TenantId, item.PluginInstanceId, item.Id, item.ContentType, item.Slug);
            db.Outbox.Add(new ContentOutboxMessage
            {
                Id = Guid.NewGuid(),
                TenantId = schedule.TenantId,
                Subject = Subjects.ContentPublished,
                PayloadJson = JsonSerializer.Serialize(evt),
            });

                schedule.Status = ScheduledPublishStatus.Done;
                schedule.ProcessedAt = DateTimeOffset.UtcNow;
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (!ct.IsCancellationRequested)
                {
                    // Only this one: the save undid itself inside the claim's transaction, and the
                    // others of the batch, any workspace's, still go out.
                    logger.LogError(ex, "Scheduled publish {ScheduleId} of tenant {TenantId} failed.", schedule.Id, schedule.TenantId);
                    foreach (var entry in db.ChangeTracker.Entries().Where(e => e.Entity is not ScheduledPublish).ToList())
                    {
                        entry.State = EntityState.Detached;
                    }
                    schedule.Status = ScheduledPublishStatus.Failed;
                    schedule.Error = "The item could not be published.";
                }
            }

            // What is left is the failed schedules' own rows, in the unpoliced table.
            await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        logger.LogInformation("Published {Count} scheduled item(s).", due.Count);
    }
}
