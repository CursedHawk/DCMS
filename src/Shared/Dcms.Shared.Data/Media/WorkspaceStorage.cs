using Dcms.Shared.Data.Community;
using Dcms.Shared.Data.Rls;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Dcms.Shared.Data.Media;

/// <summary>
/// What a workspace's storage cap is measured against, wherever a file comes in: its media library
/// (originals and renditions) and the chat files of every one of its environments.
/// </summary>
public static class WorkspaceStorage
{
    /// <summary>
    /// A transaction only one upload of the workspace holds at a time, across replicas: measure and
    /// record the file inside it, so uploads at once cannot all take the last free space.
    /// <para>Asks again rather than waiting in the database: the holder needs a second connection to
    /// finish, and a hundred waiting uploads would have taken every one in the pool.</para>
    /// </summary>
    public static async Task<IDbContextTransaction> BeginRecordingAsync(DatabaseFacade database, Guid tenantId, CancellationToken ct)
    {
        var key = $"storage:{tenantId}";
        while (true)
        {
            var transaction = await database.BeginTransactionAsync(ct);
            if (await database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtextextended({key}, 0)) AS \"Value\"").SingleAsync(ct))
            {
                return transaction;
            }
            await transaction.DisposeAsync();
            await Task.Delay(Random.Shared.Next(20, 100), ct);
        }
    }

    public static async Task<long> UsedAsync(MediaDbContext media, CommunityDbContext community, Guid tenantId, CancellationToken ct)
    {
        // rls: every query names the tenant. Platform scope, because the database shows a request
        // only its own environment's chat files and the cap is the workspace's.
        using var rls = RlsScope.Platform();
        var originals = await media.Assets.IgnoreQueryFilters()
            .Where(a => a.TenantId == tenantId && a.OriginalDeletedAt == null).SumAsync(a => (long?)a.SizeBytes, ct) ?? 0;
        var renditions = await media.Variants.IgnoreQueryFilters()
            .Where(v => v.TenantId == tenantId).SumAsync(v => (long?)v.SizeBytes, ct) ?? 0;
        var chat = await community.Attachments.IgnoreQueryFilters()
            .Where(a => a.TenantId == tenantId).SumAsync(a => (long?)a.Size, ct) ?? 0;
        return originals + renditions + chat;
    }
}
