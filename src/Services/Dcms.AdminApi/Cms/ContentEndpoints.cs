using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Audit.Propagation;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.AdminApi.Tenancy;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Platform;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Telemetry;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Cms;

/// <summary>
/// CMS authoring. Versions are immutable: every save creates a new draft version;
/// publishing pins PublishedVersionId to the latest draft and writes a
/// content.published outbox row in the same transaction.
/// </summary>
public static class ContentEndpoints
{
    // Drafts ride along on the picker route, so its page is smaller than the list's maximum.
    private const int DefaultPickerPageSize = 100;

    public static IEndpointRouteBuilder MapContentEndpoints(this IEndpointRouteBuilder app)
    {
        // includeDraft lets an editor pick items of another content type by their
        // authored fields (e.g. an event's line-up listing crew members by name),
        // without a round trip per item.
        //
        // Paged, newest first, on the same (UpdatedAt, Id) keyset and cursor as the console's
        // list (ContentListEndpoints), so ix_content_items_collection_recent serves both. It
        // was unpaged until the 2026-09-26 load test: at 6,400 items each call held every
        // draft in memory, and concurrent pickers crashed admin-api (OutOfMemoryException).
        // Callers that need every item follow nextCursor; the page bounds the memory.
        app.MapGet("/api/admin/content", async (
            Guid instanceId, string? contentType, bool? includeDraft, string? cursor, int? limit, string? render,
            CmsDbContext db, IPluginCatalog catalog, CancellationToken ct) =>
        {
            // render=html: the draft as a site would get it, for the visual builder's canvas.
            var pluginId = render is null ? null : await db.PluginInstances.Where(p => p.Id == instanceId).Select(p => p.PluginId).FirstOrDefaultAsync(ct);
            JsonElement Draft(string json, string type)
            {
                var data = JsonDocument.Parse(json).RootElement;
                return pluginId is not null && RenderedContent.For(render, catalog.Find(pluginId), type) is { } rendered ? rendered(data) : data;
            }
            var take = Math.Clamp(limit ?? DefaultPickerPageSize, 1, ContentListQueries.MaxPageSize);
            var query = db.ContentItems.Where(c => c.PluginInstanceId == instanceId);
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                query = query.Where(c => c.ContentType == contentType);
            }
            // A collection in manual order comes in it, so the builder's canvas shows what the site will.
            // Its cursor is how many came before: places move, and are null for new items.
            var manual = !string.IsNullOrWhiteSpace(contentType) && await CollectionOrder.IsManualAsync(db, instanceId, contentType, ct);
            var skip = manual && cursor?.StartsWith("m|", StringComparison.Ordinal) == true && int.TryParse(cursor[2..], out var n) ? Math.Max(0, n) : 0;
            if (!manual && ContentListEndpoints.ParseCursor(cursor) is { } after)
            {
                query = query.Where(c => EF.Functions.LessThan(
                    ValueTuple.Create(c.UpdatedAt, c.Id), ValueTuple.Create(after.UpdatedAt, after.Id)));
            }

            var rows = await (manual ? query.InOrder().Skip(skip) : query.OrderByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id))
                .Take(take + 1)
                .Select(c => new
                {
                    id = c.Id,
                    contentType = c.ContentType,
                    slug = c.Slug,
                    status = c.Status.ToString(),
                    updatedAt = c.UpdatedAt,
                    publishedAt = c.PublishedAt,
                    draftJson = includeDraft == true
                        ? c.Versions.Where(v => v.Id == c.CurrentDraftVersionId).Select(v => v.DataJson).FirstOrDefault()
                        : null,
                })
                .ToListAsync(ct);

            var hasMore = rows.Count > take;
            if (hasMore)
            {
                rows.RemoveAt(rows.Count - 1);
            }

            // A queued publish is not a ContentStatus — the enum is Draft/Published/
            // Archived and a scheduled item is genuinely still a draft. It is reported
            // alongside the real status so the list can show (and filter on) "waiting
            // to go live" without inventing a fourth state in the database.
            var ids = rows.Select(r => r.id).ToList();
            var pending = await db.ScheduledPublishes
                .Where(sp => ids.Contains(sp.ItemId) && sp.Status == ScheduledPublishStatus.Pending)
                .GroupBy(sp => sp.ItemId)
                .Select(g => new { ItemId = g.Key, PublishAt = g.Min(sp => sp.PublishAt) })
                .ToDictionaryAsync(x => x.ItemId, x => x.PublishAt, ct);

            return Results.Ok(new
            {
                items = rows.Select(r => new
                {
                    r.id,
                    r.contentType,
                    r.slug,
                    r.status,
                    r.updatedAt,
                    r.publishedAt,
                    scheduledPublishAt = pending.TryGetValue(r.id, out var at) ? at : (DateTimeOffset?)null,
                    draft = r.draftJson is null ? (JsonElement?)null : Draft(r.draftJson, r.contentType),
                }),
                nextCursor = !hasMore ? null
                    : manual ? $"m|{skip + take}"
                    : ContentListEndpoints.FormatCursor(new ContentListQueries.Cursor(rows[^1].updatedAt, rows[^1].id)),
            });
        }).RequirePermission(PlatformPermissions.ContentRead)
          .Cli("content.list", "Content items in this workspace, newest first (or in their collection's manual order), one page at a time; filter by type, status or search.", CliRisk.Read);

        app.MapGet("/api/admin/content/{id:guid}", async (Guid id, CmsDbContext db, CancellationToken ct) =>
        {
            var item = await db.ContentItems.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (item is null)
            {
                return Results.NotFound();
            }
            // The draft's data alone; of the history only the list, since every save adds a version.
            var draft = await db.ContentVersions.Where(v => v.Id == item.CurrentDraftVersionId)
                .Select(v => v.DataJson).FirstOrDefaultAsync(ct);
            var versions = await db.ContentVersions.Where(v => v.ItemId == item.Id)
                .OrderByDescending(v => v.VersionNo)
                .Select(v => new { v.Id, v.VersionNo, v.CreatedAt, published = v.Id == item.PublishedVersionId })
                .ToListAsync(ct);
            // A pending schedule is invisible state that changes what happens to this
            // item without anyone touching it, so the editor has to be able to show
            // and cancel it. scheduled_publishes is not tenant-filtered (the worker
            // claims across tenants), so scope it explicitly by item.
            var scheduled = await db.ScheduledPublishes
                .Where(sp => sp.ItemId == item.Id && sp.Status == ScheduledPublishStatus.Pending)
                .OrderBy(sp => sp.PublishAt)
                .Select(sp => new { sp.Id, sp.PublishAt })
                .FirstOrDefaultAsync(ct);

            return Results.Ok(new
            {
                id = item.Id,
                contentType = item.ContentType,
                slug = item.Slug,
                status = item.Status.ToString(),
                draft = draft is null ? (JsonElement?)null : JsonDocument.Parse(draft).RootElement,
                scheduledPublishAt = scheduled?.PublishAt,
                versions,
            });
        }).RequirePermission(PlatformPermissions.ContentRead)
          .Cli("content.get", "One content item in full: slug, status and its current draft field values.", CliRisk.Read);

        /*
         * The tag vocabulary already in use for one field of one content type, most
         * used first.
         *
         * Tags are a free-text string[] inside the version's JSON, with no shared
         * vocabulary — so nothing stops the same idea being entered as "Live", "live"
         * and "live music", which silently splits what should be one group. Feeding
         * these back as suggestions is what actually links items by tag: authors pick
         * an existing tag instead of coining a near-duplicate.
         *
         * Read from the *current draft* of each item rather than the published
         * version: a tag an author added five minutes ago should already be offered.
         */
        // The tag vocabulary an author is offered.
        //
        // Every argument is optional, and that is the feature: with none, this is
        // the *tenant's* whole vocabulary. A tag typed on an event and a tag typed
        // on a gallery item are the same tag to a reader browsing by it, so scoping
        // suggestions to one field of one content type — which is all this used to
        // do — quietly guaranteed every collection would grow its own spelling of
        // the same word.
        app.MapGet("/api/admin/content/tags", async (
            Guid? instanceId, string? contentType, string? field, CmsDbContext db,
            IPluginCatalog catalog, ITenantContext tenant, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId)
            {
                return Results.BadRequest(new { error = "Select a tenant first." });
            }

            // Drafts included: an author should be offered a tag they typed five
            // minutes ago and have not published yet.
            var rows = await TagQueries.OccurrencesAsync(
                db, tenantId, catalog.TagFields(), publishedOnly: false,
                instanceId: instanceId,
                contentType: string.IsNullOrWhiteSpace(contentType) ? null : contentType,
                field: string.IsNullOrWhiteSpace(field) ? null : field,
                ct: ct);

            // Grouped case-insensitively, reported under the spelling used most —
            // suggesting both "Live" and "live" is not a vocabulary, and picking
            // the majority spelling renames nobody's tag.
            var tags = rows
                .GroupBy(r => r.Tag.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    tag = g.OrderByDescending(r => r.Count).First().Tag.Trim(),
                    count = g.Sum(r => r.Count),
                    occurrences = g
                        .Select(r => new { r.InstanceSlug, r.ContentType, r.Field, r.Count })
                        .OrderByDescending(r => r.Count)
                        .ToList(),
                })
                .OrderByDescending(t => t.count)
                .ThenBy(t => t.tag, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Results.Ok(tags);
        }).RequirePermission(PlatformPermissions.ContentRead)
          .Cli("content.tags", "The tags used on content, for filtering and for tagging new items.", CliRisk.Read);

        app.MapPost("/api/admin/content", async (
            CreateContentRequest body, IPluginCatalog catalog, CmsDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var instance = await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == body.PluginInstanceId, ct);
            if (instance is null)
            {
                return Results.BadRequest(new { error = "Unknown plugin instance." });
            }
            if (!ContentRules.PluginDeclaresType(catalog, instance.PluginId, body.ContentType))
            {
                return Results.BadRequest(new { error = $"Plugin does not define content type '{body.ContentType}'." });
            }
            if (await db.ContentItems.AnyAsync(c =>
                c.PluginInstanceId == instance.Id && c.ContentType == body.ContentType && c.Slug == body.Slug, ct))
            {
                return Results.Conflict(new { error = "Slug already exists for this content type." });
            }

            var item = new ContentItem
            {
                Id = Guid.NewGuid(),
                PluginInstanceId = instance.Id,
                ContentType = body.ContentType,
                Slug = body.Slug,
                Status = ContentStatus.Draft,
                CreatedBy = me.UserId,
            };
            // SEC-13: rich-text fields are author-supplied HTML injected into the published
            // site with innerHTML; sanitize on write against the allow-list.
            var data = ContentRules.SanitizeRichText(body.Data, catalog, instance.PluginId, body.ContentType);
            var version = NewVersion(item, 1, data, me.UserId);
            item.CurrentDraftVersionId = version.Id;
            item.Versions.Add(version);
            db.ContentItems.Add(item);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/admin/content/{item.Id}", new { id = item.Id });
        }).RequirePermission(PlatformPermissions.ContentWrite).WithAudit(AuditActions.ContentCreated, "content_item")
            .ManagedByDeployments("content")
            .Cli("content.create", "Creates a content item as a DRAFT: nothing is public until it is published.", CliRisk.Safe);

        app.MapPut("/api/admin/content/order", async (
            CollectionOrderRequest body, CmsDbContext db, ITenantContext tenant, IAuditRecorder audit, AuditScope scope, CancellationToken ct) =>
        {
            await using var exclusive = await db.Database.BeginExclusiveAsync(CollectionOrder.LockKey(body.InstanceId, body.ContentType), ct);
            var manual = await CollectionOrder.IsManualAsync(db, body.InstanceId, body.ContentType, ct);
            // Already so: numbering again would only make the site's cached lists stale.
            if (manual == body.Manual) return Results.NoContent();
            var ids = body.Manual ? await OrderedIdsAsync(db, body.InstanceId, body.ContentType, ct) : [];
            if (body.Manual && ids.Count == 0)
            {
                return Results.BadRequest(new { error = "There is nothing in this collection to put in order yet." });
            }
            audit.Declared?.For("collection", body.InstanceId, body.ContentType).With("manual", body.Manual);
            await CollectionOrder.WriteAsync(db, scope, tenant.TenantId!.Value, body.InstanceId, body.ContentType, ids, ct);
            await exclusive.CommitAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.ContentPublish).WithAudit(AuditActions.ContentOrderChanged, "collection")
            .ManagedByDeployments("content-order")
            .Cli("content.set-order", "Switches a collection between newest first and manual order, which the public API then lists it in. Switching to manual starts from the current order; switching back forgets it.", CliRisk.Dangerous);

        // By neighbour, not by number: the console has only the pages it has loaded.
        app.MapPost("/api/admin/content/order/move", async (
            MoveInCollectionRequest body, CmsDbContext db, ITenantContext tenant, IAuditRecorder audit, AuditScope scope, CancellationToken ct) =>
        {
            await using var exclusive = await db.Database.BeginExclusiveAsync(CollectionOrder.LockKey(body.InstanceId, body.ContentType), ct);
            if (!await CollectionOrder.IsManualAsync(db, body.InstanceId, body.ContentType, ct))
            {
                return Results.Conflict(new { error = "This collection is not in manual order." });
            }
            var ids = await OrderedIdsAsync(db, body.InstanceId, body.ContentType, ct);
            var moved = (body.Ids ?? []).Distinct().ToList();
            var rest = ids.Except(moved).ToList();
            var at = body.BeforeId is { } before ? rest.IndexOf(before)
                : body.AfterId is { } after ? rest.IndexOf(after) is >= 0 and var i ? i + 1 : -1
                : rest.Count;
            if (moved.Count == 0 || at < 0 || rest.Count + moved.Count != ids.Count)
            {
                return Results.BadRequest(new { error = "The items to move, and the one to put them next to, must be in this collection." });
            }
            rest.InsertRange(at, moved);
            audit.Declared?.For("collection", body.InstanceId, body.ContentType).With("moved", moved.Count).With("to", at + 1);
            await CollectionOrder.WriteAsync(db, scope, tenant.TenantId!.Value, body.InstanceId, body.ContentType, rest, ct);
            await exclusive.CommitAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.ContentPublish).WithAudit(AuditActions.ContentReordered, "collection")
            .ManagedByDeployments("content-order")
            .Cli("content.move", "Moves items of a collection in manual order to just before (beforeId) or after (afterId) another one, or to the end with neither. Live at once.", CliRisk.Dangerous);

        app.MapPut("/api/admin/content/{id:guid}", async (
            Guid id, UpdateContentRequest body, IPluginCatalog catalog, CmsDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var item = await db.ContentItems.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (item is null)
            {
                return Results.NotFound();
            }
            var data = await SanitizeRichTextAsync(body.Data, db, catalog, item.PluginInstanceId, item.ContentType, ct);
            var version = await AddDraftVersionAsync(db, item, data, me.UserId, ct);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { versionId = version.Id, versionNo = version.VersionNo });
        }).RequirePermission(PlatformPermissions.ContentWrite).WithAudit(AuditActions.ContentUpdated, "content_item")
            .ManagedByDeployments("content")
            .Cli("content.update", "Changes field values of a content item, as a new draft version; only the fields given change.", CliRisk.Safe);

        // An optional `data` body makes this "save and publish": the edits become a new
        // draft version and that version is published, in one transaction.
        //
        // Without it, publishing pins whatever was last *saved*. An author who types,
        // then clicks Publish, would silently ship the previous revision — the same
        // trap applies to scheduling, which is why it takes `data` too.
        app.MapPost("/api/admin/content/{id:guid}/publish", async (
            Guid id, PublishRequest? body, IPluginCatalog catalog, CmsDbContext db, ITenantContext tenant,
            CurrentUser me, AuditScope scope, DcmsMetrics metrics, CancellationToken ct) =>
        {
            var item = await db.ContentItems.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (item is null)
            {
                return Results.NotFound();
            }
            if (body?.Data is { } edits)
            {
                var clean = await SanitizeRichTextAsync(edits, db, catalog, item.PluginInstanceId, item.ContentType, ct);
                await AddDraftVersionAsync(db, item, clean ?? edits, me.UserId, ct);
            }
            if (item.CurrentDraftVersionId is null)
            {
                return Results.BadRequest(new { error = "Nothing to publish." });
            }
            if (await IncompleteAsync(item, db, catalog, ct) is { } incomplete) return incomplete;
            var instance = await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == item.PluginInstanceId, ct);

            item.PublishedVersionId = item.CurrentDraftVersionId;
            item.Status = ContentStatus.Published;
            item.PublishedAt = DateTimeOffset.UtcNow;
            item.UpdatedAt = item.PublishedAt.Value;

            var evt = new ContentPublished(Guid.NewGuid(), DateTimeOffset.UtcNow,
                tenant.TenantId!.Value, item.PluginInstanceId, item.Id, item.ContentType, item.Slug);
            db.Outbox.Add(new ContentOutboxMessage
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.TenantId!.Value,
                Subject = Subjects.ContentPublished,
                PayloadJson = JsonSerializer.Serialize(evt),
                // Carries the publisher across the dispatcher's two-second gap, so the site
                // build this sets off still names the person who clicked publish.
                ContextJson = AuditPropagation.CaptureJson(scope),
            });
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // A schedule left waiting would later put its older version back.
            await ClearScheduleAsync(db, scope, item.Id, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            // After the commit, not before: the outbox row and the state change land in one
            // transaction, and a counter incremented for a publish that then rolled back is a
            // number no dashboard can reconcile against the content it claims to describe.
            metrics.ContentPublished(tenant.TenantId!.Value, item.ContentType);
            return Results.Ok(new { status = "published", instanceSlug = instance?.Slug });
        }).RequirePermission(PlatformPermissions.ContentPublish).WithAudit(AuditActions.ContentPublished, "content_item")
            .ManagedByDeployments("content")
            .Cli("content.publish", "Publishes a content item: its current draft becomes publicly visible.", CliRisk.Dangerous);

        app.MapPost("/api/admin/content/{id:guid}/schedule", async (
            Guid id, ScheduleRequest body, IPluginCatalog catalog, CmsDbContext db, ITenantContext tenant,
            CurrentUser me, IAuditRecorder audit, AuditScope scope, CancellationToken ct) =>
        {
            var item = await db.ContentItems.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (item is null)
            {
                return Results.NotFound();
            }
            if (body.PublishAt <= DateTimeOffset.UtcNow)
            {
                return Results.BadRequest(new { error = "publishAt must be in the future." });
            }
            if (body.Data is { } edits)
            {
                var clean = await SanitizeRichTextAsync(edits, db, catalog, item.PluginInstanceId, item.ContentType, ct);
                await AddDraftVersionAsync(db, item, clean ?? edits, me.UserId, ct);
            }
            if (item.CurrentDraftVersionId is null)
            {
                return Results.BadRequest(new { error = "Nothing to schedule." });
            }
            if (await IncompleteAsync(item, db, catalog, ct) is { } incomplete) return incomplete;

            // One pending schedule per item. Re-scheduling used to stack a second row,
            // so the item published twice — at the old time with the old version, then
            // again at the new one.
            // Clearing the old row is part of scheduling, not an act of its own; the record
            // below says what the item is scheduled for now, which is the whole story.
            await ClearScheduleAsync(db, scope, item.Id, ct);

            var scheduled = new ScheduledPublish
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.TenantId!.Value,
                ItemId = item.Id,
                VersionId = item.CurrentDraftVersionId.Value,
                PublishAt = body.PublishAt,
            };
            db.ScheduledPublishes.Add(scheduled);

            audit.Declared?
                .For("content_item", item.Id, item.Slug)
                .With("publish_at", body.PublishAt)
                .With("version_id", scheduled.VersionId);

            await db.SaveChangesAsync(ct);
            return Results.Ok(new { scheduleId = scheduled.Id, publishAt = scheduled.PublishAt });
        }).RequirePermission(PlatformPermissions.ContentPublish).WithAudit(AuditActions.ContentScheduled, "content_item")
            .ManagedByDeployments("content")
            .Cli("content.schedule", "Schedules a content item to publish itself at a given time.", CliRisk.Dangerous);

        // Cancel a pending schedule. Scoped by item id rather than schedule id so the
        // editor can cancel from what it displays without holding the row's key.
        app.MapDelete("/api/admin/content/{id:guid}/schedule", async (
            Guid id, CmsDbContext db, IAuditRecorder audit, AuditScope scope, CancellationToken ct) =>
        {
            if (!await db.ContentItems.AnyAsync(c => c.Id == id, ct))
            {
                return Results.NotFound();
            }

            var cancelled = await ClearScheduleAsync(db, scope, id, ct);

            audit.Declared?.With("cancelled", cancelled);

            return Results.Ok(new { cancelled });
        }).RequirePermission(PlatformPermissions.ContentPublish).WithAudit(AuditActions.ContentScheduleCancelled, "content_item")
            .ManagedByDeployments("content")
            .Cli("content.cancel-schedule", "Cancels a scheduled publish; the item stays as it is.", CliRisk.Safe);

        app.MapPost("/api/admin/content/{id:guid}/unpublish", async (
            Guid id, CmsDbContext db, ITenantContext tenant, AuditScope scope,
            DcmsMetrics metrics, CancellationToken ct) =>
        {
            var item = await db.ContentItems.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (item is null)
            {
                return Results.NotFound();
            }
            item.PublishedVersionId = null;
            item.Status = ContentStatus.Draft;
            item.PublishedAt = null;
            item.UpdatedAt = DateTimeOffset.UtcNow;

            var evt = new ContentUnpublished(Guid.NewGuid(), DateTimeOffset.UtcNow,
                tenant.TenantId!.Value, item.PluginInstanceId, item.Id, item.ContentType, item.Slug);
            db.Outbox.Add(new ContentOutboxMessage
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.TenantId!.Value,
                Subject = Subjects.ContentUnpublished,
                PayloadJson = JsonSerializer.Serialize(evt),
                ContextJson = AuditPropagation.CaptureJson(scope),
            });
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Unpublished means off the site: a waiting schedule would bring it back.
            await ClearScheduleAsync(db, scope, item.Id, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            metrics.ContentUnpublished(tenant.TenantId!.Value, item.ContentType);
            return Results.Ok(new { status = "unpublished" });
        }).RequirePermission(PlatformPermissions.ContentPublish).WithAudit(AuditActions.ContentUnpublished, "content_item")
            .ManagedByDeployments("content")
            .Cli("content.unpublish", "Takes a published item off the public site; its draft is kept.", CliRisk.Dangerous);

        // Delete an item for good: its versions cascade, a pending schedule goes with it, and a
        // published one leaves the site first (search, caches) through the same event an
        // unpublish sends — so it needs the publish permission as well. The console's bulk
        // delete called this route before it existed.
        app.MapDelete("/api/admin/content/{id:guid}", async (
            Guid id, HttpContext http, IAuthorizationService authz, CmsDbContext db, ITenantContext tenant,
            AuditScope scope, CancellationToken ct) =>
        {
            var item = await db.ContentItems.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (item is null)
            {
                return Results.NotFound();
            }
            // Deleting a live item takes it off the site: that is unpublishing, and takes its permission too.
            if (item.PublishedVersionId is not null
                && !(await authz.AuthorizeAsync(http.User, null,
                    new Dcms.Shared.Security.Authorization.PermissionRequirement(PlatformPermissions.ContentPublish))).Succeeded)
            {
                return Results.Json(new { error = "This item is published: unpublishing it, or deleting it, needs the content:publish permission." },
                    statusCode: StatusCodes.Status403Forbidden);
            }
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.ScheduledPublishes.Where(sp => sp.ItemId == id).ExecuteDeleteAsync(ct);
            if (item.PublishedVersionId is not null)
            {
                var evt = new ContentUnpublished(Guid.NewGuid(), DateTimeOffset.UtcNow,
                    tenant.TenantId!.Value, item.PluginInstanceId, item.Id, item.ContentType, item.Slug);
                db.Outbox.Add(new ContentOutboxMessage
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenant.TenantId!.Value,
                    Subject = Subjects.ContentUnpublished,
                    PayloadJson = JsonSerializer.Serialize(evt),
                    ContextJson = AuditPropagation.CaptureJson(scope),
                });
            }
            db.ContentItems.Remove(item);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.ContentWrite).WithAudit(AuditActions.ContentDeleted, "content_item")
            .ManagedByDeployments("content")
            .Cli("content.delete", "Deletes a content item for good, every version of it.", CliRisk.Dangerous);

        return app;
    }

    private static Task<List<Guid>> OrderedIdsAsync(CmsDbContext db, Guid instanceId, string contentType, CancellationToken ct) =>
        db.ContentItems.Where(c => c.PluginInstanceId == instanceId && c.ContentType == contentType).InOrder().Select(c => c.Id).ToListAsync(ct);

    private static ContentVersion NewVersion(ContentItem item, int no, JsonElement? data, Guid? user) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = item.TenantId,
        ItemId = item.Id,
        VersionNo = no,
        DataJson = data?.GetRawText() ?? "{}",
        CreatedBy = user,
    };

    /// <summary>
    /// Appends a new draft version and points the item at it, for an edit and for a
    /// publish or schedule carrying the edits being acted on. The caller saves; this
    /// only stages.
    ///
    /// The version is added through the DbSet, not through <c>item.Versions</c>: the
    /// key is assigned here rather than by the store, so a new version reached via a
    /// tracked entity's navigation is attached as an existing row and saved as an
    /// UPDATE that matches nothing.
    /// </summary>
    private static async Task<ContentVersion> AddDraftVersionAsync(CmsDbContext db, ContentItem item, JsonElement? data, Guid? user, CancellationToken ct)
    {
        var last = await db.ContentVersions.Where(v => v.ItemId == item.Id).MaxAsync(v => (int?)v.VersionNo, ct) ?? 0;
        var version = NewVersion(item, last + 1, data, user);
        db.ContentVersions.Add(version);
        item.CurrentDraftVersionId = version.Id;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        return version;
    }

    /// <summary>Drops the item's pending schedule: part of what the caller is doing, which its own record tells.</summary>
    private static async Task<int> ClearScheduleAsync(CmsDbContext db, AuditScope scope, Guid itemId, CancellationToken ct)
    {
        using var _ = scope.SuppressBulkCapture();
        return await db.ScheduledPublishes
            .Where(sp => sp.ItemId == itemId && sp.Status == ScheduledPublishStatus.Pending)
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Sanitizes the <see cref="ContentFieldType.RichText"/> fields of a content data payload
    /// (SEC-13), resolving the item's plugin id from its instance first. Everything else in the
    /// payload — plain text, numbers, refs, admin-defined custom values — is left untouched.
    /// </summary>
    /// <summary>The refusal when the draft about to be published leaves a required field empty, else null.</summary>
    private static async Task<IResult?> IncompleteAsync(ContentItem item, CmsDbContext db, IPluginCatalog catalog, CancellationToken ct)
    {
        var pluginId = await db.PluginInstances.AsNoTracking().Where(p => p.Id == item.PluginInstanceId).Select(p => p.PluginId).FirstOrDefaultAsync(ct);
        // Find looks at what is staged first: the edits being published are not saved yet.
        var draft = (await db.ContentVersions.FindAsync([item.CurrentDraftVersionId], ct))?.DataJson;
        if (pluginId is null || draft is null) return null;
        using var data = JsonDocument.Parse(draft);
        var missing = ContentRules.MissingRequired(data.RootElement, catalog, pluginId, item.ContentType);
        return missing.Count == 0 ? null
            : Results.BadRequest(new { error = $"Fill in {string.Join(", ", missing)} before publishing.", missing });
    }

    private static async Task<JsonElement?> SanitizeRichTextAsync(
        JsonElement? data, CmsDbContext db, IPluginCatalog catalog,
        Guid pluginInstanceId, string contentType, CancellationToken ct)
    {
        if (data is not { ValueKind: JsonValueKind.Object }) return data;
        var pluginId = await db.PluginInstances.AsNoTracking()
            .Where(p => p.Id == pluginInstanceId)
            .Select(p => p.PluginId)
            .FirstOrDefaultAsync(ct);
        return pluginId is null ? data : ContentRules.SanitizeRichText(data, catalog, pluginId, contentType);
    }

    private sealed record CreateContentRequest(Guid PluginInstanceId, string ContentType, string Slug, JsonElement? Data);
    private sealed record UpdateContentRequest(JsonElement? Data);
    private sealed record CollectionOrderRequest(Guid InstanceId, string ContentType, bool Manual);
    private sealed record MoveInCollectionRequest(Guid InstanceId, string ContentType, IReadOnlyList<Guid>? Ids, Guid? BeforeId, Guid? AfterId);
    private sealed record PublishRequest(JsonElement? Data);
    private sealed record ScheduleRequest(DateTimeOffset PublishAt, JsonElement? Data);
}
