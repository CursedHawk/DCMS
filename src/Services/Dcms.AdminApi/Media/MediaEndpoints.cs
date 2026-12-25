using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using System.Security.Cryptography;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data.Media;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Media;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;
using Dcms.Shared.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Media;

public static class MediaEndpoints
{
    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/admin/media", async (
            HttpRequest request, MediaIngestService ingest, MediaDbContext db,
            CurrentUser me, CancellationToken ct) =>
        {
            // BUG-02: raise this endpoint's Kestrel body limit (default ~28.6 MB) to the 1 GB
            // the feature advertises, before the multipart body is read. Must precede
            // ReadFormAsync, which is why the handler takes HttpRequest rather than IFormFile
            // (parameter binding would read the form first, under the default limit).
            const long bodyLimit = MediaIngestService.MaxUploadBytes + 1024 * 1024;
            var sizeFeature = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false })
            {
                sizeFeature.MaxRequestBodySize = bodyLimit;
            }
            if (!request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "Expected a multipart file upload." });
            }

            // The form reader has a ceiling of its own (128 MB), separate from Kestrel's. Files
            // past 64 KB are spooled to a temp file, so 1 GB never sits in memory.
            var form = await request.ReadFormAsync(
                new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = bodyLimit }, ct);
            var file = form.Files["file"] ?? (form.Files.Count > 0 ? form.Files[0] : null);
            if (file is null)
            {
                return Results.BadRequest(new { error = "No file was uploaded." });
            }
            Guid? folderId = Guid.TryParse(form["folderId"], out var fParsed) ? fParsed : null;

            if (file.Length > MediaIngestService.MaxUploadBytes)
            {
                return Results.BadRequest(new { error = MediaIngestService.TooLarge });
            }

            // A folder id, if given, must be one of the tenant's own folders.
            if (folderId is { } fid && !await db.Folders.AnyAsync(f => f.Id == fid, ct))
            {
                return Results.BadRequest(new { error = "Unknown folder." });
            }

            // Streamed straight into the ingest service, which hashes it and hands it to MinIO
            // without ever materialising a byte[]. Buffering here (and passing .ToArray()) cost
            // two copies of an upload in the request's working set for no benefit.
            await using var upload = file.OpenReadStream();

            var result = await ingest.IngestAsync(
                upload, file.Length, file.FileName, folderId, me.UserId, ct);

            if (!result.Ok) return Results.BadRequest(new { error = result.Error });

            // The response says Processing for anything with renditions to build, and that is
            // the whole contract: the bytes are stored, the work is queued, and the client
            // polls or waits for the media.processed notification rather than for this request.
            return Results.Created($"/api/admin/media/{result.AssetId}", new
            {
                id = result.AssetId,
                category = result.Category.ToString(),
                contentType = result.ContentType,
                status = result.Status.ToString(),
            });
        }).RequirePermission(PlatformPermissions.MediaWrite).DisableAntiforgery().WithAudit(AuditActions.MediaUploaded, "media_asset")
          .Cli("media.upload", "Uploads one file to the media library (multipart field 'file'; optional form field 'folderId'). Images get web renditions.", CliRisk.Safe, files: ["file"]);

        app.MapGet("/api/admin/media", async (Guid? folderId, MediaDbContext db, CancellationToken ct) =>
        {
            var query = db.Assets.AsQueryable();
            // folderId omitted → whole library; folderId=<empty guid> → unfiled only;
            // otherwise the given folder. (The SPA uses Guid.Empty as the "root/unfiled" tab.)
            if (folderId is { } fid)
            {
                query = fid == Guid.Empty
                    ? query.Where(a => a.FolderId == null)
                    : query.Where(a => a.FolderId == fid);
            }

            var assets = await query
                .OrderByDescending(a => a.CreatedAt)
                .Select(a => new
                {
                    id = a.Id,
                    category = a.Category.ToString(),
                    fileName = a.FileName,
                    status = a.Status.ToString(),
                    sizeBytes = a.SizeBytes,
                    folderId = a.FolderId,
                    createdAt = a.CreatedAt,
                    // "Compressed" footprint: total bytes of derived renditions.
                    variantBytes = a.Variants.Sum(v => (long?)v.SizeBytes) ?? 0,
                    variantCount = a.Variants.Count,
                    originalDeleted = a.OriginalDeletedAt != null,
                    canDeleteOriginal = db.Assets.Where(MediaOriginals.Deletable).Any(d => d.Id == a.Id),
                    width = a.Variants.OrderByDescending(v => v.Width).Select(v => v.Width).FirstOrDefault(),
                    height = a.Variants.OrderByDescending(v => v.Width).Select(v => v.Height).FirstOrDefault(),
                })
                .ToListAsync(ct);
            return Results.Ok(assets);
        }).RequirePermission(PlatformPermissions.MediaRead)
          .Cli("media.list", "The media library's files, optionally in one folder.", CliRisk.Read);

        // Aggregate storage footprint for the whole tenant (originals + renditions),
        // with a per-category breakdown for the usage panel.
        app.MapGet("/api/admin/media/usage", async (
            MediaDbContext db, MediaIngestService ingest, ITenantContext tenant, CancellationToken ct) =>
        {
            // A deleted original (MediaOriginals) takes no space; its web copies are variants.
            var originalBytes = await db.Assets.Where(a => a.OriginalDeletedAt == null)
                .SumAsync(a => (long?)a.SizeBytes, ct) ?? 0;
            var variantBytes = await db.Variants.SumAsync(v => (long?)v.SizeBytes, ct) ?? 0;
            var assetCount = await db.Assets.CountAsync(ct);
            var folderCount = await db.Folders.CountAsync(ct);

            var byCategory = await db.Assets
                .GroupBy(a => a.Category)
                .Select(g => new
                {
                    category = g.Key.ToString(),
                    count = g.Count(),
                    originalBytes = g.Where(a => a.OriginalDeletedAt == null).Sum(a => (long?)a.SizeBytes) ?? 0,
                })
                .ToListAsync(ct);

            return Results.Ok(new
            {
                originalBytes,
                variantBytes,
                // With the chat's files, which the cap counts too: the meter fills up when uploads stop.
                totalBytes = tenant.TenantId is { } owner ? await ingest.UsedBytesAsync(owner, ct) : originalBytes + variantBytes,
                // The cap totalBytes is measured against; uploads are refused once it is reached.
                // A SuperAdmin with no workspace picked has no tenant, and nothing to count.
                quotaBytes = tenant.TenantId is { } tenantId
                    ? await ingest.QuotaBytesAsync(tenantId, ct)
                    : Dcms.Shared.Data.Tenancy.Tenant.DefaultStorageQuotaBytes,
                assetCount,
                folderCount,
                byCategory,
            });
        }).RequirePermission(PlatformPermissions.MediaRead)
          .Cli("media.usage", "The media library's storage use against the workspace's quota.", CliRisk.Read);

        // ---- Folders ----------------------------------------------------------

        app.MapGet("/api/admin/media/folders", async (MediaDbContext db, CancellationToken ct) =>
        {
            var folders = await db.Folders
                .OrderBy(f => f.Name)
                .Select(f => new
                {
                    id = f.Id,
                    name = f.Name,
                    parentId = f.ParentId,
                    createdAt = f.CreatedAt,
                    assetCount = db.Assets.Count(a => a.FolderId == f.Id),
                })
                .ToListAsync(ct);
            return Results.Ok(folders);
        }).RequirePermission(PlatformPermissions.MediaRead)
          .Cli("media.folders", "The media library's folders: id, name, parent and how many files each holds.", CliRisk.Read);

        app.MapPost("/api/admin/media/folders", async (
            CreateFolderRequest body, MediaDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            var name = body.Name?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return Results.BadRequest(new { error = "A folder name is required." });
            }
            if (name.Length > 200)
            {
                name = name[..200];
            }
            if (body.ParentId is { } pid && !await db.Folders.AnyAsync(f => f.Id == pid, ct))
            {
                return Results.BadRequest(new { error = "Unknown parent folder." });
            }

            var folder = new MediaFolder
            {
                Id = Guid.NewGuid(),
                Name = name,
                ParentId = body.ParentId,
                CreatedBy = me.UserId,
            };
            db.Folders.Add(folder);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { id = folder.Id, name = folder.Name, parentId = folder.ParentId, createdAt = folder.CreatedAt, assetCount = 0 });
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaFolderCreated, "media_folder")
          .Cli("media.create-folder", "Creates a media folder, optionally inside another.", CliRisk.Safe);

        app.MapPatch("/api/admin/media/folders/{id:guid}", async (
            Guid id, UpdateFolderRequest body, MediaDbContext db, CancellationToken ct) =>
        {
            var folder = await db.Folders.FirstOrDefaultAsync(f => f.Id == id, ct);
            if (folder is null)
            {
                return Results.NotFound();
            }
            if (!string.IsNullOrWhiteSpace(body.Name))
            {
                folder.Name = body.Name.Trim().Length > 200 ? body.Name.Trim()[..200] : body.Name.Trim();
            }
            // A folder cannot be reparented under itself.
            if (body.ParentId != folder.Id)
            {
                folder.ParentId = body.ParentId;
            }
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaFolderUpdated, "media_folder")
          .Cli("media.rename-folder", "Renames a media folder; what is in it stays where it is.", CliRisk.Safe);

        // Deleting a folder keeps its assets — they fall back to "unfiled" — and
        // reparents any child folders to the root so nothing is orphaned.
        app.MapDelete("/api/admin/media/folders/{id:guid}", async (
            Guid id, MediaDbContext db, IAuditRecorder audit, AuditScope scope, CancellationToken ct) =>
        {
            var folder = await db.Folders.FirstOrDefaultAsync(f => f.Id == id, ct);
            if (folder is null)
            {
                return Results.NotFound();
            }

            // The two reparenting statements are part of this delete, not events of their
            // own — but how much they moved is the interesting part, since an emptied folder
            // and a folder holding a thousand assets look identical afterwards.
            using var _ = scope.SuppressBulkCapture();
            var unfiled = await db.Assets.Where(a => a.FolderId == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.FolderId, (Guid?)null), ct);
            var reparented = await db.Folders.Where(f => f.ParentId == id).ExecuteUpdateAsync(s => s.SetProperty(f => f.ParentId, (Guid?)null), ct);

            audit.Declared?.With("assets_unfiled", unfiled).With("subfolders_reparented", reparented);

            db.Folders.Remove(folder);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaFolderDeleted, "media_folder")
          .Cli("media.delete-folder", "Deletes a media folder (empty it first if the server refuses).", CliRisk.Dangerous, crossEnvironment: true);

        // ---- Asset detail / edit / delete ------------------------------------

        app.MapGet("/api/admin/media/{id:guid}", async (Guid id, MediaDbContext db, CancellationToken ct) =>
        {
            var asset = await db.Assets.Include(a => a.Variants).FirstOrDefaultAsync(a => a.Id == id, ct);
            return asset is null
                ? Results.NotFound()
                : Results.Ok(new
                {
                    id = asset.Id,
                    category = asset.Category.ToString(),
                    fileName = asset.FileName,
                    contentType = asset.ContentType,
                    status = asset.Status.ToString(),
                    error = asset.Error,
                    sizeBytes = asset.SizeBytes,
                    folderId = asset.FolderId,
                    createdAt = asset.CreatedAt,
                    originalDeletedAt = asset.OriginalDeletedAt,
                    canDeleteOriginal = MediaOriginals.CanDelete(asset),
                    variants = asset.Variants
                        .OrderBy(v => v.SizeBytes)
                        .Select(v => new { v.Kind, v.Width, v.Height, v.SizeBytes, v.ContentType }),
                });
        }).RequirePermission(PlatformPermissions.MediaRead)
          .Cli("media.get", "One media file: name, type, size, renditions and where it is used.", CliRisk.Read);

        // Rename an asset (its display file name). Move is a separate bulk endpoint.
        app.MapPatch("/api/admin/media/{id:guid}", async (
            Guid id, RenameAssetRequest body, MediaDbContext db, CancellationToken ct) =>
        {
            var asset = await db.Assets.FirstOrDefaultAsync(a => a.Id == id, ct);
            if (asset is null)
            {
                return Results.NotFound();
            }
            var name = body.FileName?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return Results.BadRequest(new { error = "A file name is required." });
            }
            asset.FileName = Path.GetFileName(name).Length > 512 ? name[..512] : Path.GetFileName(name);
            asset.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaUpdated, "media_asset")
          .Cli("media.rename", "Renames a media file.", CliRisk.Safe);

        // Move one or many assets into a folder (null folderId = back to unfiled).
        app.MapPost("/api/admin/media/move", async (
            MoveAssetsRequest body, MediaDbContext db, IAuditRecorder audit, AuditScope scope, CancellationToken ct) =>
        {
            if (body.Ids is null || body.Ids.Count == 0)
            {
                return Results.BadRequest(new { error = "No assets specified." });
            }
            if (body.FolderId is { } fid && !await db.Folders.AnyAsync(f => f.Id == fid, ct))
            {
                return Results.BadRequest(new { error = "Unknown folder." });
            }
            using var _ = scope.SuppressBulkCapture();
            var moved = await db.Assets
                .Where(a => body.Ids.Contains(a.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.FolderId, body.FolderId), ct);

            // The ids, not just the count: a move is reversible, and only knowing which
            // assets moved makes reversing it possible.
            audit.Declared?
                .With("moved", moved)
                .With("asset_ids", body.Ids)
                .With("folder_id", body.FolderId);

            return Results.Ok(new { moved });
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaMoved, "media_asset")
          .Cli("media.move", "Moves media files into a folder, or to the top level without folderId.", CliRisk.Safe);

        // Delete one or many assets: their DB rows (variants cascade) and every
        // stored object (original + renditions). Storage deletes are best-effort.
        app.MapPost("/api/admin/media/delete", async (
            DeleteAssetsRequest body, MediaDbContext db, IObjectStorage storage,
            IOptions<StorageOptions> storageOptions, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (body.Ids is null || body.Ids.Count == 0)
            {
                return Results.BadRequest(new { error = "No assets specified." });
            }
            var logger = loggers.CreateLogger("MediaDelete");
            var bucket = storageOptions.Value.MediaBucket;
            var assets = await db.Assets.Include(a => a.Variants)
                .Where(a => body.Ids.Contains(a.Id))
                .ToListAsync(ct);

            // The asset's whole prefix, not its recorded keys: a video's HLS segments are no
            // variant's ObjectKey, and deleting key by key left every one of them behind.
            foreach (var asset in assets)
            {
                var prefix = StorageKeys.MediaAssetPrefix(asset.TenantId, asset.Id);
                try
                {
                    await storage.DeletePrefixAsync(bucket, prefix, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to delete media objects under {Prefix}", prefix);
                }
            }

            db.Assets.RemoveRange(assets);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { deleted = assets.Count });
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaDeleted, "media_asset")
          .Cli("media.delete", "Deletes media files for good, with every rendition; anything using them breaks.", CliRisk.Dangerous, crossEnvironment: true);

        // Delete the originals of one or many assets to free space, keeping the assets and the
        // copies the worker made of them. Only what MediaOriginals allows; the rest is skipped and
        // counted, so a mixed selection does what it can and says what it did not.
        app.MapPost("/api/admin/media/delete-originals", async (
            DeleteAssetsRequest body, MediaDbContext db, IObjectStorage storage,
            IOptions<StorageOptions> storageOptions, IAuditRecorder audit, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (body.Ids is null || body.Ids.Count == 0)
            {
                return Results.BadRequest(new { error = "No assets specified." });
            }
            var assets = await db.Assets
                .Where(a => body.Ids.Contains(a.Id))
                .Where(MediaOriginals.Deletable)
                .ToListAsync(ct);

            var now = DateTimeOffset.UtcNow;
            foreach (var asset in assets)
            {
                asset.OriginalDeletedAt = now;
                asset.UpdatedAt = now;
            }
            var freedBytes = assets.Sum(a => a.SizeBytes);
            audit.Declared?
                .With("deleted", assets.Count)
                .With("asset_ids", assets.Select(a => a.Id))
                .With("freed_bytes", freedBytes);
            await db.SaveChangesAsync(ct);

            // After the commit, never before: an object nothing points to any more is only wasted
            // bytes, while a row pointing at an object that is gone would serve nothing.
            //
            // Not cancellable by the caller. These bytes stopped counting toward the cap at the
            // commit; a client that hung up right after it would otherwise keep them stored and
            // uncounted, and doing that repeatedly is a way past the storage limit.
            var logger = loggers.CreateLogger("MediaDeleteOriginals");
            foreach (var asset in assets)
            {
                try
                {
                    await storage.DeleteAsync(storageOptions.Value.MediaBucket, asset.OriginalKey, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to delete media original {Key}", asset.OriginalKey);
                }
            }

            return Results.Ok(new
            {
                deleted = assets.Count,
                skipped = body.Ids.Distinct().Count() - assets.Count,
                freedBytes,
            });
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaOriginalsDeleted, "media_asset")
          .Cli("media.delete-originals", "Deletes images' uploaded originals, keeping their web renditions, to free storage.", CliRisk.Dangerous, crossEnvironment: true);

        // Streams the original (or a named variant, e.g. ?variant=thumb / webp-640)
        // so the admin SPA can render previews behind the bearer token. No public
        // MinIO; bytes flow through admin-api like the content-api delivery path.
        app.MapGet("/api/admin/media/{id:guid}/content", async (
            Guid id, string? variant, HttpContext http, MediaDbContext db, IObjectStorage storage,
            IOptions<StorageOptions> storageOptions, CancellationToken ct) =>
        {
            var asset = await db.Assets.Include(a => a.Variants).FirstOrDefaultAsync(a => a.Id == id, ct);
            if (asset is null)
            {
                return Results.NotFound();
            }

            string key;
            string contentType;
            if (!string.IsNullOrEmpty(variant))
            {
                var v = asset.Variants.FirstOrDefault(x => x.Kind == variant);
                if (v is null)
                {
                    return Results.NotFound();
                }
                key = v.ObjectKey;
                contentType = v.ContentType;
            }
            else
            {
                // The original is only servable once the worker has been over it. Sanitising
                // moved off the request path (see MediaIngestService), so between the upload
                // returning and media-worker finishing, the stored original is exactly the
                // bytes the uploader sent -- EXIF, polyglot payloads and all. Serving those is
                // the one thing that would turn "upload is fast now" into a vulnerability.
                //
                // 409 rather than 404: the asset exists and this will succeed shortly, which is
                // a different thing for a client to do with than "no such asset". Failed says
                // so explicitly, because that one never becomes servable.
                if (asset.Status is MediaStatus.Uploaded or MediaStatus.Processing)
                {
                    return Results.Json(
                        new { error = "This asset is still being processed.", status = asset.Status.ToString() },
                        statusCode: StatusCodes.Status409Conflict);
                }
                if (asset.Status == MediaStatus.Failed)
                {
                    return Results.Json(
                        new { error = asset.Error ?? "This asset could not be processed.", status = "Failed" },
                        statusCode: StatusCodes.Status409Conflict);
                }
                if (asset.OriginalDeletedAt is not null)
                {
                    // Deleted to free space: the copy that answers for it on the site, here too.
                    var standIn = MediaOriginals.StandIn(asset.Category, asset.Variants);
                    if (standIn is null)
                    {
                        return Results.NotFound();
                    }
                    key = standIn.ObjectKey;
                    contentType = standIn.ContentType;
                }
                else
                {
                    key = asset.OriginalKey;
                    contentType = asset.ContentType;
                }
            }

            // Bytes are content-addressed by asset id (+ variant kind), so they're
            // immutable — let the browser cache repeats. Private: it's bearer-gated.
            http.Response.Headers.CacheControl = "private, max-age=86400, immutable";
            return await ObjectStreaming.WriteObjectAsync(
                http, storage, storageOptions.Value.MediaBucket, key, contentType, ct);
        }).RequirePermission(PlatformPermissions.MediaRead)
          .Cli("media.content", "A media file's bytes, or one of its renditions.", CliRisk.Read);

        return app;
    }

    private sealed record CreateFolderRequest(string? Name, Guid? ParentId);
    private sealed record UpdateFolderRequest(string? Name, Guid? ParentId);
    private sealed record RenameAssetRequest(string? FileName);
    private sealed record MoveAssetsRequest(List<Guid>? Ids, Guid? FolderId);
    private sealed record DeleteAssetsRequest(List<Guid>? Ids);
}
