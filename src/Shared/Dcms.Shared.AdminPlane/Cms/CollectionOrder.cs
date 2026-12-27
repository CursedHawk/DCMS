using System.Text.Json;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Propagation;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Cms;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Cms;

/// <summary>
/// A collection's manual order (<see cref="ContentItem.Position"/>): live as soon as it is written,
/// because the delivery API lists by it.
/// </summary>
public static class CollectionOrder
{
    /// <summary>One change to a collection's order at a time (<c>BeginExclusiveAsync</c>).</summary>
    public static string LockKey(Guid instanceId, string contentType) => $"content-order:{instanceId}:{contentType}";

    /// <summary>
    /// As the delivery API lists it, drafts after what is published: the placed ones, then newest
    /// first. <c>ContentListQueries.Sort.Manual</c> is the same in SQL.
    /// </summary>
    public static IOrderedQueryable<ContentItem> InOrder(this IQueryable<ContentItem> items) => items
        .OrderBy(c => c.Position == null).ThenBy(c => c.Position)
        .ThenBy(c => c.PublishedAt == null).ThenByDescending(c => c.PublishedAt)
        .ThenBy(c => c.Id);

    public static Task<bool> IsManualAsync(CmsDbContext db, Guid instanceId, string contentType, CancellationToken ct) =>
        db.ContentItems.AnyAsync(c => c.PluginInstanceId == instanceId && c.ContentType == contentType && c.Position != null, ct);

    /// <summary>
    /// Gives <paramref name="ordered"/> their places and every other item of the collection none;
    /// an empty list is newest first again.
    /// </summary>
    public static async Task WriteAsync(
        CmsDbContext db, AuditScope audit, Guid tenantId, Guid instanceId, string contentType, IEnumerable<Guid> ordered, CancellationToken ct)
    {
        var ids = ordered.ToArray();
        // The caller's own record says what was done; a list of row numbers would not.
        using (audit.SuppressBulkCapture())
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE cms.content_items i SET "Position" = o.n
                FROM (
                    SELECT c."Id", u.n::int AS n
                    FROM cms.content_items c
                    LEFT JOIN unnest({ids}) WITH ORDINALITY AS u(id, n) ON u.id = c."Id"
                    WHERE c."TenantId" = {tenantId} AND c."PluginInstanceId" = {instanceId} AND c."ContentType" = {contentType}
                ) o
                WHERE i."Id" = o."Id" AND i."Position" IS DISTINCT FROM o.n
                """, ct);
        }
        db.Outbox.Add(new ContentOutboxMessage
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Subject = Subjects.ContentReordered,
            PayloadJson = JsonSerializer.Serialize(new ContentReordered(Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId, instanceId, contentType)),
            ContextJson = AuditPropagation.CaptureJson(audit),
        });
        await db.SaveChangesAsync(ct);
    }
}
