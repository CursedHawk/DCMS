using Dcms.Shared.Data.Community;
using Dcms.Shared.Data.Rls;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Shared.Data.Media;

/// <summary>
/// What a workspace's storage cap is measured against, wherever a file comes in: its media library
/// (originals and renditions) and the chat files of every one of its environments.
/// </summary>
public static class WorkspaceStorage
{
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
