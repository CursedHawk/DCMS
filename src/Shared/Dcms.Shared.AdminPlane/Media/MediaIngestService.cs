using System.Security.Cryptography;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Community;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Data.Media;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Media;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;
using Dcms.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Media;

/// <summary>
/// Takes an upload into tenant media: sniff the real type, store the bytes exactly as they
/// arrived, record the asset, and hand every derived output to the media queue.
///
/// <para><b>Nothing is decoded, re-encoded or resized here.</b> It used to be: an image was run
/// through ImageSharp on the request thread to strip metadata and neutralise polyglots, which
/// meant a full decode plus a full re-encode of up to 50 MB before the caller got a response —
/// on a four-core host whose cores are also serving every other request. One large upload was
/// seconds of CPU inside the request, and a handful at once starved the rest of the platform.
///
/// <para>That work did not become optional; it moved. <c>ImageProcessingConsumer</c> now
/// sanitises the stored original <i>before</i> it generates the webp ladder — in the worker
/// that already exists for exactly this kind of CPU, with its own concurrency limit, its own
/// failure recording and its own metrics. Until that pass has run the asset is
/// <see cref="MediaStatus.Processing"/> and its original is not servable; see the
/// <c>/content</c> endpoint, which refuses anything that is not <see cref="MediaStatus.Ready"/>
/// rather than hand out bytes that have not been through the sanitiser.</para>
///
/// <para>Shared with the Meta feed sync, which pulls images off Meta's CDN. Sharing is the
/// point rather than a convenience: third-party bytes are exactly the ones that most need the
/// sanitising pass, and a second "just save it" path would quietly skip it.</para>
/// </summary>
public sealed class MediaIngestService(
    MediaDbContext db,
    CommunityDbContext community,
    TenancyDbContext tenancy,
    IObjectStorage storage,
    IOptions<StorageOptions> storageOptions,
    IEventPublisher events,
    ITenantContext tenant,
    IJobQueue jobs,
    JobLedger ledger,
    ITenantLimits limits)
{
    /// <summary>
    /// The largest file the library takes. Never held in memory on this side: a form upload is
    /// spooled to disk by ASP.NET, and a Drive or plugin import by <see cref="AdminPluginMedia"/>.
    /// </summary>
    public const long MaxUploadBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// Images (SVG included) stay at the old ceiling. The worker decodes a raster image whole, in
    /// memory, four at a time, and SVG is sanitised as one XML document — a 1 GB image is an
    /// out-of-memory kill, not a picture. Video and audio go through ffmpeg from a temp file.
    /// </summary>
    public const long MaxImageBytes = 50L * 1024 * 1024;

    /// <summary>
    /// How much of the file the sniffer sees. Wider than any magic number needs, because SVG is
    /// text: an <c>&lt;?xml …?&gt;</c> prolog or a leading comment has to fit before the root
    /// element for it to be recognised at all.
    /// </summary>
    private const int SniffWindow = 1024;

    public const string TooLarge = "File exceeds the 1 GB upload limit.";

    /// <summary>Why an ingest was refused. The upload endpoint turns these into 400s.</summary>
    public sealed record Result(Guid? AssetId, MediaCategory? Category, string? ContentType, MediaStatus Status, string? Error)
    {
        public bool Ok => Error is null;
        public static Result Failed(string error) => new(null, null, null, MediaStatus.Uploaded, error);
    }

    /// <summary>
    /// Ingests one file from a <b>seekable</b> stream, which is read twice — once to hash, once
    /// to upload — and never copied into a byte array. ASP.NET has already buffered a form file
    /// (to memory or to disk) by the time a handler runs, so its stream always seeks; a stream
    /// that does not is buffered here rather than rejected.
    ///
    /// <para>Two passes and no copy, rather than one pass over a 50 MB array: SHA-256 runs at
    /// gigabytes a second, so the second read costs milliseconds, while the array cost the same
    /// bytes again in the request's own working set. <paramref name="length"/> is required
    /// because MinIO wants the object size before the first byte.</para>
    ///
    /// <para><paramref name="tenantId"/> is explicit because the Meta sync worker runs on a
    /// timer with no request and therefore no ambient tenant.</para>
    /// </summary>
    public async Task<Result> IngestAsync(
        Stream source,
        long length,
        string fileName,
        Guid? folderId,
        Guid? createdBy,
        CancellationToken ct,
        Guid? tenantId = null,
        Guid? parentJobId = null,
        string? originSha256 = null,
        Guid? assetId = null)
    {
        // A caller retrying the same work names the asset: what an earlier attempt stored is the
        // answer, rather than a second copy counted twice against the quota.
        if (assetId is { } given && (tenantId ?? tenant.TenantId) is { } forTenant
            && await db.Assets.IgnoreTenantFilter().AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == given && a.TenantId == forTenant, ct) is { } stored)
        {
            return new Result(stored.Id, stored.Category, stored.ContentType, stored.Status, null);
        }
        if (length <= 0) return Result.Failed("Empty file.");
        if (length > MaxUploadBytes) return Result.Failed(TooLarge);
        // The workspace's own limit (ADR 0042), under the platform's hard cap above.
        if ((tenantId ?? tenant.TenantId) is { } owner
            && await limits.GetAsync(owner, TenantLimits.UploadMb, ct) is { } maxMb && length > maxMb * 1024 * 1024)
        {
            return Result.Failed($"File exceeds this workspace's {maxMb:N0} MB upload limit.");
        }

        MemoryStream? buffered = null;
        MemoryStream? sanitizedSvg = null;
        try
        {
            if (!source.CanSeek)
            {
                buffered = new MemoryStream();
                await source.CopyToAsync(buffered, ct);
                source = buffered;
            }

            source.Position = 0;
            var header = new byte[(int)Math.Min(length, SniffWindow)];
            var headerLength = await ReadAtLeastAsync(source, header, ct);
            if (headerLength == 0) return Result.Failed("Empty file.");

            var sniff = ContentSniffer.Sniff(header.AsSpan(0, headerLength));
            if (sniff is null) return Result.Failed("Unsupported or unrecognized file type.");
            if (sniff.Category == MediaCategory.Image && length > MaxImageBytes)
            {
                return Result.Failed("Images can be at most 50 MB.");
            }

            // SEC-12: an SVG is script-capable, and the delivery endpoints serve the original
            // inline as image/svg+xml with no status gate. Sanitizing only in the async media
            // worker left a window — and, if the process message was lost, a permanent hole —
            // where the raw attacker SVG was served. XML sanitization is cheap (unlike raster
            // transcoding), so do it here, before the bytes are ever stored.
            var storeStream = source;
            var storeLength = length;
            if (sniff.ContentType == "image/svg+xml")
            {
                source.Position = 0;
                using var raw = new MemoryStream();
                await source.CopyToAsync(raw, ct);
                byte[] cleaned;
                try
                {
                    cleaned = SvgSanitizer.Sanitize(raw.ToArray());
                }
                catch (MediaSanitizationException ex)
                {
                    return Result.Failed(ex.Message);
                }
                sanitizedSvg = new MemoryStream(cleaned, writable: false);
                storeStream = sanitizedSvg;
                storeLength = cleaned.Length;
            }

            storeStream.Position = 0;
            using var hasher = SHA256.Create();
            var digest = await hasher.ComputeHashAsync(storeStream, ct);

            var effectiveTenantId = tenantId ?? tenant.TenantId!.Value;
            if (await OverQuotaAsync(effectiveTenantId, storeLength, ct) is { } full) return Result.Failed(full);

            var newId = assetId ?? Guid.NewGuid();
            var key = StorageKeys.MediaOriginal(
                effectiveTenantId, newId, MediaFileExtensions.ToExtension(sniff.ContentType));

            storeStream.Position = 0;
            try
            {
                await storage.PutAsync(storageOptions.Value.MediaBucket, key, storeStream, storeLength, sniff.ContentType, ct);

                var result = await RecordAsync(
                    newId, effectiveTenantId, sniff, key, storeLength, Convert.ToHexStringLower(digest),
                    fileName, folderId, createdBy, parentJobId, ct, originSha256);
                if (!result.Ok) await DiscardAsync(newId, effectiveTenantId, key);
                return result;
            }
            catch
            {
                await DiscardAsync(newId, effectiveTenantId, key);
                throw;
            }
        }
        finally
        {
            if (buffered is not null) await buffered.DisposeAsync();
            if (sanitizedSvg is not null) await sanitizedSvg.DisposeAsync();
        }
    }

    /// <summary>Byte-array overload, for callers that already hold the whole file — the Meta
    /// feed sync, which fetched it over HTTP.</summary>
    public async Task<Result> IngestAsync(
        byte[] bytes,
        string fileName,
        Guid? folderId,
        Guid? createdBy,
        CancellationToken ct,
        Guid? tenantId = null)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return await IngestAsync(stream, bytes.Length, fileName, folderId, createdBy, ct, tenantId);
    }

    /// <summary>
    /// Removes a stored original that was not recorded, which nobody's storage would count: refused,
    /// failed, or canceled by the caller. Kept when a row names it (an earlier attempt's, or a commit
    /// whose answer was lost). Never throws: the caller's own error is the one worth reporting.
    /// </summary>
    private async Task DiscardAsync(Guid assetId, Guid tenantId, string key)
    {
        try
        {
            if (!await db.Assets.IgnoreTenantFilter().AnyAsync(a => a.Id == assetId && a.TenantId == tenantId, CancellationToken.None))
            {
                await storage.DeleteAsync(storageOptions.Value.MediaBucket, key, CancellationToken.None);
            }
        }
        catch { /* orphaned original; nothing references it */ }
    }

    private async Task<Result> RecordAsync(
        Guid assetId, Guid tenantId, SniffResult sniff, string key, long sizeBytes, string sha256,
        string fileName, Guid? folderId, Guid? createdBy, Guid? parentJobId, CancellationToken ct, string? originSha256 = null)
    {
        // Everything with a processing pass to run starts in Processing and goes to the worker.
        // SVG is in that set now: it has no raster ladder, but it does need the XML sanitiser,
        // and that is CPU on somebody's thread either way — so it is the worker's. Only File
        // (pdf/zip, stored verbatim, never decoded) is Ready on arrival.
        var subject = MediaExtensions.ProcessSubject(sniff.Category);
        var needsProcessing = sniff.Category != MediaCategory.File;

        var asset = new MediaAsset
        {
            Id = assetId,
            TenantId = tenantId,
            Category = sniff.Category,
            FileName = Path.GetFileName(fileName),
            ContentType = sniff.ContentType,
            SizeBytes = sizeBytes,
            Sha256 = sha256,
            OriginSha256 = originSha256 == sha256 ? null : originSha256,
            OriginalKey = key,
            FolderId = folderId,
            Status = needsProcessing ? MediaStatus.Processing : MediaStatus.Ready,
            CreatedBy = createdBy,
        };
        // The row and its processing job stand or fall together. Committed first and published
        // second, a refused publish (JetStream full, 2026-10-06) left a row stuck in Processing
        // forever, a 500 for the caller — and a "media.imported: success" audit record, because
        // that record commits with the row. Now the publish happens inside the transaction: if
        // it is refused, the row and its audit record roll back together and the stored object
        // is removed. The worker may see the job a moment before the commit lands; the image
        // consumer, the only one that reads the row first, waits for it.
        await using var tx = await WorkspaceStorage.BeginRecordingAsync(db.Database, tenantId, ct);
        // Again, now that no other upload can record: another may have taken the space meanwhile.
        if (await OverQuotaAsync(tenantId, sizeBytes, ct) is { } full) return Result.Failed(full);
        db.Assets.Add(asset);
        await db.SaveChangesAsync(ct);

        if (needsProcessing && !string.IsNullOrEmpty(subject))
        {
            // The conversion, on the jobs ledger (ADR 0024): created before the request goes out,
            // so media-worker's first progress report always finds its row. Its own queue runs
            // it; the ledger only shows it. Not cancelable: a half-converted asset is worse than
            // a finished one.
            var job = await jobs.EnqueueAsync(new JobSpec(
                $"media.process.{sniff.Category.ToString().ToLowerInvariant()}", tenantId, null,
                "jobs.kinds.mediaProcess.title", new { name = asset.FileName },
                RequiredPermission: PlatformPermissions.MediaRead, ParentId: parentJobId,
                Cancelable: false, Lane: "media",
                Links: [new JobLink(JobLinkRels.Result, "/media", asset.FileName)],
                DedupeKey: $"media:{assetId}"), ct);
            try
            {
                await events.PublishAsync(subject, new MediaProcessRequested(
                    Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId, assetId, sniff.Category, key, sniff.ContentType,
                    job.Id), ct,
                    // One upload, one processing request (ADR 0024).
                    messageId: $"media:{assetId}");
            }
            catch
            {
                // Nothing will ever run it: say so on the ledger rather than leaving it queued.
                await ledger.ApplyReportAsync(new JobStateReported(Guid.NewGuid(), DateTimeOffset.UtcNow, job.Id, tenantId,
                    nameof(JobStatus.Failed), null, null, null, "jobs.error.enqueueFailed", null, null), CancellationToken.None);
                throw;
            }
        }

        await tx.CommitAsync(ct);
        return new Result(assetId, sniff.Category, sniff.ContentType, asset.Status, null);
    }

    /// <summary>
    /// What the workspace stores, media and chat files, across its environments: the number the cap
    /// is measured against.
    /// </summary>
    public Task<long> UsedBytesAsync(Guid tenantId, CancellationToken ct) =>
        WorkspaceStorage.UsedAsync(db, community, tenantId, ct);

    public Task<long> QuotaBytesAsync(Guid tenantId, CancellationToken ct) =>
        MediaFootprint.QuotaAsync(tenancy, tenantId, ct);

    /// <summary>
    /// The refusal message when <paramref name="incoming"/> does not fit under the cap, else null.
    /// Renditions are not known yet and are not reserved for, so the worker can carry a tenant a
    /// little past its cap; the next upload is what gets refused.
    /// </summary>
    private async Task<string?> OverQuotaAsync(Guid tenantId, long incoming, CancellationToken ct)
    {
        var quota = await QuotaBytesAsync(tenantId, ct);
        var used = await UsedBytesAsync(tenantId, ct);
        if (used + incoming <= quota) return null;
        return $"Storage limit reached: this workspace uses {Gigabytes(used)} of its {Gigabytes(quota)}. "
            + "Delete files to make room, or ask the platform operator for more space.";
    }

    private static string Gigabytes(long bytes) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024 * 1024):0.##} GB");

    /// <summary>
    /// Fills <paramref name="buffer"/> as far as the stream allows. One ReadAsync is entitled to
    /// return a single byte, and a sniffer handed one byte of a PNG answers "unsupported file
    /// type" — a rejection whose cause nobody could find.
    /// </summary>
    private static async Task<int> ReadAtLeastAsync(Stream source, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await source.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}
