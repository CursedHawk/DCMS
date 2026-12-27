using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using System.Globalization;
using System.Security.Cryptography;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data;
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

            var assets = await Rows(db, query.OrderByDescending(a => a.CreatedAt))
                .ToListAsync(ct);
            return Results.Ok(assets);
        }).RequirePermission(PlatformPermissions.MediaRead)
          .Cli("media.list", "The media library's files, optionally in one folder.", CliRisk.Read);

        // The console's library: one page of it, searched and sorted here because the browser only
        // ever holds the pages it has loaded. Reads `folderId` as the list above does.
        app.MapGet("/api/admin/media/page", async (
            Guid? folderId, string? search, MediaCategory? category, string? sort, string? dir,
            string? cursor, int? limit, MediaDbContext db, CancellationToken ct) =>
        {
            if (sort is not (null or "" or "created" or "name" or "size"))
            {
                return Results.BadRequest(new { error = "sort is one of created, name, size." });
            }
            if (dir is not (null or "" or "asc" or "desc"))
            {
                return Results.BadRequest(new { error = "dir is asc or desc." });
            }
            sort = string.IsNullOrEmpty(sort) ? "created" : sort;
            // Newest first, biggest first, A to Z: what each order means when nobody says otherwise.
            var descending = string.IsNullOrEmpty(dir) ? sort != "name" : dir == "desc";

            var query = db.Assets.AsQueryable();
            if (folderId is { } fid)
            {
                query = fid == Guid.Empty ? query.Where(a => a.FolderId == null) : query.Where(a => a.FolderId == fid);
            }
            if (category is { } only)
            {
                query = query.Where(a => a.Category == only);
            }
            if (!string.IsNullOrWhiteSpace(search))
            {
                var like = $"%{search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
                query = query.Where(a => EF.Functions.ILike(a.FileName, like, "\\"));
            }
            var total = await query.CountAsync(ct);

            if (!string.IsNullOrEmpty(cursor))
            {
                // {sort}|{a|d}|{id}|{key}; the key last, as a file name may hold the separator.
                var parts = cursor.Split('|', 4);
                if (parts.Length != 4 || parts[0] != sort || parts[1] != (descending ? "d" : "a")
                    || !Guid.TryParse(parts[2], out var id) || After(query, sort, descending, parts[3], id) is not { } rest)
                {
                    return Results.BadRequest(new { error = "The cursor does not belong to this order; start the list again." });
                }
                query = rest;
            }

            var ordered = (sort, descending) switch
            {
                ("name", false) => query.OrderBy(a => a.FileName.ToLower()).ThenBy(a => a.Id),
                ("name", true) => query.OrderByDescending(a => a.FileName.ToLower()).ThenByDescending(a => a.Id),
                ("size", false) => query.OrderBy(a => a.SizeBytes).ThenBy(a => a.Id),
                ("size", true) => query.OrderByDescending(a => a.SizeBytes).ThenByDescending(a => a.Id),
                (_, false) => query.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id),
                _ => query.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id),
            };
            var take = Math.Clamp(limit ?? 60, 1, 200);
            var items = await Rows(db, ordered.Take(take + 1)).ToListAsync(ct);
            string? next = null;
            if (items.Count > take)
            {
                items.RemoveAt(take);
                var last = items[^1];
                // Lowered by the database, whose rules the comparison uses, not by .NET.
                var key = sort switch
                {
                    "name" => await db.Assets.Where(a => a.Id == last.Id).Select(a => a.FileName.ToLower()).FirstAsync(ct),
                    "size" => last.SizeBytes.ToString(CultureInfo.InvariantCulture),
                    _ => last.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
                };
                next = $"{sort}|{(descending ? 'd' : 'a')}|{last.Id}|{key}";
            }
            return Results.Ok(new { items, nextCursor = next, total });
        }).RequirePermission(PlatformPermissions.MediaRead)
          .Cli("media.page", "A sorted, searched page of the media library's files, as the console shows them.", CliRisk.Read);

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
            CreateFolderRequest body, MediaDbContext db, CurrentUser me, ITenantContext tenant, CancellationToken ct) =>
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
            await using var exclusive = await db.Database.BeginExclusiveAsync(FoldersKey(tenant), ct);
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
            await exclusive.CommitAsync(ct);
            return Results.Ok(new { id = folder.Id, name = folder.Name, parentId = folder.ParentId, createdAt = folder.CreatedAt, assetCount = 0 });
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaFolderCreated, "media_folder")
          .Cli("media.create-folder", "Creates a media folder, optionally inside another.", CliRisk.Safe);

        app.MapPatch("/api/admin/media/folders/{id:guid}", async (
            Guid id, RenameFolderRequest body, MediaDbContext db, CancellationToken ct) =>
        {
            var name = body.Name?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return Results.BadRequest(new { error = "A folder name is required." });
            }
            var folder = await db.Folders.FirstOrDefaultAsync(f => f.Id == id, ct);
            if (folder is null)
            {
                return Results.NotFound();
            }
            folder.Name = name.Length > 200 ? name[..200] : name;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaFolderUpdated, "media_folder")
          .Cli("media.rename-folder", "Renames a media folder; what is in it stays where it is.", CliRisk.Safe);

        app.MapPost("/api/admin/media/folders/{id:guid}/move", async (
            Guid id, MoveFolderRequest body, MediaDbContext db, ITenantContext tenant, CancellationToken ct) =>
        {
            // One change to the tree at a time: two moves at once could each put a folder inside the other.
            await using var exclusive = await db.Database.BeginExclusiveAsync(FoldersKey(tenant), ct);
            var folders = await db.Folders.ToDictionaryAsync(f => f.Id, ct);
            if (!folders.TryGetValue(id, out var folder))
            {
                return Results.NotFound();
            }
            if (body.ParentId is { } parentId && !folders.ContainsKey(parentId))
            {
                return Results.BadRequest(new { error = "Unknown parent folder." });
            }
            // Loops could be made before this check existed, so the walk remembers where it has been.
            var seen = new HashSet<Guid>();
            for (var at = body.ParentId; at is { } current && seen.Add(current); at = folders.GetValueOrDefault(current)?.ParentId)
            {
                if (current == id)
                {
                    return Results.BadRequest(new { error = "A folder cannot be moved into itself." });
                }
            }
            folder.ParentId = body.ParentId;
            await db.SaveChangesAsync(ct);
            await exclusive.CommitAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaFolderMoved, "media_folder")
          .Cli("media.move-folder", "Moves a media folder, with all it holds, into another, or to the top level without parentId.", CliRisk.Safe);

        // Deleting a folder keeps what it holds: files and subfolders move up to the folder it was in.
        app.MapDelete("/api/admin/media/folders/{id:guid}", async (
            Guid id, MediaDbContext db, IAuditRecorder audit, AuditScope scope, ITenantContext tenant, CancellationToken ct) =>
        {
            await using var exclusive = await db.Database.BeginExclusiveAsync(FoldersKey(tenant), ct);
            var folder = await db.Folders.FirstOrDefaultAsync(f => f.Id == id, ct);
            if (folder is null)
            {
                return Results.NotFound();
            }

            // The two reparenting statements are part of this delete, not events of their
            // own — but how much they moved is the interesting part, since an emptied folder
            // and a folder holding a thousand assets look identical afterwards.
            using var _ = scope.SuppressBulkCapture();
            var files = await db.Assets.Where(a => a.FolderId == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.FolderId, folder.ParentId), ct);
            var reparented = await db.Folders.Where(f => f.ParentId == id).ExecuteUpdateAsync(s => s.SetProperty(f => f.ParentId, folder.ParentId), ct);

            audit.Declared?.With("assets_moved", files).With("subfolders_reparented", reparented);

            db.Folders.Remove(folder);
            await db.SaveChangesAsync(ct);
            await exclusive.CommitAsync(ct);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.MediaWrite).WithAudit(AuditActions.MediaFolderDeleted, "media_folder")
          .Cli("media.delete-folder", "Deletes a media folder; its files and subfolders move up to the folder it was in.", CliRisk.Dangerous, crossEnvironment: true);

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

    /// <summary>One change to a workspace's folder tree at a time.</summary>
    private static string FoldersKey(ITenantContext tenant) => $"media-folders:{tenant.TenantId}";

    /// <summary>What comes after the row <paramref name="key"/> and <paramref name="id"/> name; null when the key is not one of this order's.</summary>
    private static IQueryable<MediaAsset>? After(IQueryable<MediaAsset> query, string sort, bool descending, string key, Guid id)
    {
        switch (sort)
        {
            case "name":
#pragma warning disable CA1862 // SQL: a comparison with StringComparison has no translation
                return descending
                    ? query.Where(a => string.Compare(a.FileName.ToLower(), key) < 0 || (a.FileName.ToLower() == key && a.Id.CompareTo(id) < 0))
                    : query.Where(a => string.Compare(a.FileName.ToLower(), key) > 0 || (a.FileName.ToLower() == key && a.Id.CompareTo(id) > 0));
#pragma warning restore CA1862
            case "size" when long.TryParse(key, CultureInfo.InvariantCulture, out var size):
                return descending
                    ? query.Where(a => a.SizeBytes < size || (a.SizeBytes == size && a.Id.CompareTo(id) < 0))
                    : query.Where(a => a.SizeBytes > size || (a.SizeBytes == size && a.Id.CompareTo(id) > 0));
            case "created" when DateTimeOffset.TryParse(key, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at):
                return descending
                    ? query.Where(a => a.CreatedAt < at || (a.CreatedAt == at && a.Id.CompareTo(id) < 0))
                    : query.Where(a => a.CreatedAt > at || (a.CreatedAt == at && a.Id.CompareTo(id) > 0));
            default:
                return null;
        }
    }

    private static IQueryable<AssetRow> Rows(MediaDbContext db, IQueryable<MediaAsset> assets) => assets.Select(a => new AssetRow
    {
        Id = a.Id,
        Category = a.Category.ToString(),
        FileName = a.FileName,
        Status = a.Status.ToString(),
        SizeBytes = a.SizeBytes,
        FolderId = a.FolderId,
        CreatedAt = a.CreatedAt,
        VariantBytes = a.Variants.Sum(v => (long?)v.SizeBytes) ?? 0,
        VariantCount = a.Variants.Count,
        OriginalDeleted = a.OriginalDeletedAt != null,
        CanDeleteOriginal = db.Assets.Where(MediaOriginals.Deletable).Any(d => d.Id == a.Id),
        Width = a.Variants.OrderByDescending(v => v.Width).Select(v => v.Width).FirstOrDefault(),
        Height = a.Variants.OrderByDescending(v => v.Width).Select(v => v.Height).FirstOrDefault(),
    });

    /// <summary>A file as the lists show it.</summary>
    private sealed class AssetRow
    {
        public Guid Id { get; init; }
        public required string Category { get; init; }
        public required string FileName { get; init; }
        public required string Status { get; init; }
        public long SizeBytes { get; init; }
        public Guid? FolderId { get; init; }
        public DateTimeOffset CreatedAt { get; init; }

        /// <summary>The "compressed" footprint: total bytes of derived renditions.</summary>
        public long VariantBytes { get; init; }
        public int VariantCount { get; init; }
        public bool OriginalDeleted { get; init; }
        public bool CanDeleteOriginal { get; init; }
        public int? Width { get; init; }
        public int? Height { get; init; }
    }

    private sealed record CreateFolderRequest(string? Name, Guid? ParentId);
    private sealed record RenameFolderRequest(string? Name);
    private sealed record MoveFolderRequest(Guid? ParentId);
    private sealed record RenameAssetRequest(string? FileName);
    private sealed record MoveAssetsRequest(List<Guid>? Ids, Guid? FolderId);
    private sealed record DeleteAssetsRequest(List<Guid>? Ids);
}
