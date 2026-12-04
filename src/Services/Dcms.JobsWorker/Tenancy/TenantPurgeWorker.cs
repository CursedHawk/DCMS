using Dcms.Shared.Data;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// Purges each deleted workspace once the platform's grace period has passed since it was deleted
/// (ADR 0043). Reads the setting and each row again on every pass, so a restore or a longer grace
/// period set meanwhile is respected; each purge is its own scope, so one failure stops no other.
/// </summary>
public sealed class TenantPurgeWorker(
    IServiceScopeFactory scopes, IPlatformSettings settings, TimeProvider clock, ILogger<TenantPurgeWorker> logger)
    : IJobHandler<RecurringTick>
{
    public const string Kind = "tenants.purge";

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context) =>
        new { purged = await RunOnceAsync(context.Cancellation) };

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        // Never on the defaults alone: a grace period the operator lengthened must not be cut short.
        if (settings.LoadedAt is null)
        {
            logger.LogWarning("Workspace purge skipped: the platform settings have not been read yet.");
            return 0;
        }
        var due = clock.GetUtcNow().AddDays(-settings.Int(PlatformSettings.DeletionGraceDays));
        List<string> ids;
        using (var scope = scopes.CreateScope())
        {
            ids = await scope.ServiceProvider.GetRequiredService<TenancyDbContext>().Tenants.IgnoreTenantFilter()
                .Where(t => t.DeletionScheduledAt != null && t.DeletionScheduledAt <= due)
                .Select(t => t.Id).ToListAsync(ct);
        }

        var purged = 0;
        foreach (var id in ids)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            // Restored since the list was read: leave it.
            if (!await db.Tenants.IgnoreTenantFilter().AnyAsync(t => t.Id == id && t.DeletionScheduledAt != null && t.DeletionScheduledAt <= due, ct))
            {
                continue;
            }
            try
            {
                var result = await scope.ServiceProvider.GetRequiredService<TenantDeleter>().DeleteAsync(Guid.Parse(id), ct);
                if (result is not null) purged++;
                if (result?.StorageFailed == true) logger.LogWarning("Workspace {TenantId} purged, but some stored files could not be removed.", id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Workspace {TenantId} could not be purged; the next pass tries again.", id);
            }
        }
        return purged;
    }
}
