using System.Diagnostics;
using Dcms.Shared.Audit;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Media;
using Dcms.Shared.Jobs;
using Dcms.Shared.Media;
using Dcms.Shared.Messaging;
using Dcms.Shared.Storage;
using Dcms.Shared.Telemetry;
using FFMpegCore.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Dcms.Shared.Data.Rls;

using Dcms.Shared.Data;
namespace Dcms.MediaWorker;

/// <summary>
/// Shared JetStream work-queue loop for media processing: resilient connect,
/// explicit ack, failure recording, and MinIO download/upload helpers. Each
/// concrete consumer binds one subject and implements <see cref="ProcessAsync"/>.
/// </summary>
public abstract class MediaConsumerBase(
    INatsJSContext jetStream,
    IServiceProvider services,
    IObjectStorage storage,
    IOptions<StorageOptions> storageOptions,
    IEventPublisher events,
    DcmsMetrics metrics,
    ILogger logger) : BackgroundService
{
    protected abstract string Subject { get; }
    protected abstract string DurableName { get; }

    /// <summary>
    /// How many messages this consumer handles <b>at the same time</b>.
    ///
    /// <para>This used to be called <c>MaxAckPending</c> and was passed straight to
    /// <see cref="ConsumerConfig"/>, which made it look like a concurrency setting when it was
    /// nothing of the kind: <c>MaxAckPending</c> is JetStream's bound on how many messages may
    /// be outstanding un-acked, and the loop below awaited each handler inline, so exactly one
    /// job ran at a time no matter what the number said. <c>ImageProcessingConsumer</c> asking
    /// for 4 therefore got 1, and a load test measured a 17.5-second p95 queue while three of
    /// the host's four cores sat idle.</para>
    ///
    /// <para>It is now the degree of parallelism <i>and</i> the ack-pending bound, deliberately
    /// the same number: there is no reason to let JetStream hand out more work than there are
    /// handlers to run it, and keeping one number means the two cannot drift apart again.</para>
    /// </summary>
    protected virtual int MaxConcurrency => 2;

    // Transcoding a video takes minutes and the JetStream default AckWait is 30 SECONDS, so a
    // healthy job was redelivered mid-flight and processed again -- publishing media.processed
    // once per run. That was invisible until MEDIA_EVENTS gained a consumer; the same bug in
    // site-builder is what made one site publish produce three "your site is live"
    // notifications. AckHeartbeat renews the lease while the work is genuinely running, so the
    // deadline can stay short enough to still notice a dead worker.
    private static readonly TimeSpan AckWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AckHeartbeatInterval = TimeSpan.FromSeconds(40);
    private const int MaxDeliverLimit = 3;

    protected IServiceProvider Services => services;
    protected IObjectStorage Storage => storage;
    protected string Bucket => storageOptions.Value.MediaBucket;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var consumer = await jetStream.CreateOrUpdateConsumerAsync(
                    Streams.Media,
                    new ConsumerConfig(DurableName)
                    {
                        FilterSubject = Subject,
                        AckPolicy = ConsumerConfigAckPolicy.Explicit,
                        // Same number as the parallelism below -- see MaxConcurrency.
                        MaxAckPending = MaxConcurrency,
                        AckWait = AckWait,
                        MaxDeliver = MaxDeliverLimit,
                    },
                    stoppingToken);

                // Parallel.ForEachAsync over the consume stream, rather than `await foreach`
                // with an inline `await HandleAsync(...)`. The latter is what made every media
                // job serial. HandleAsync is safe to run concurrently: it opens its own DI
                // scope per message, catches everything ProcessAsync can throw, and acks on
                // both paths, so one failing job cannot take the loop down with it.
                await Parallel.ForEachAsync(
                    consumer.ConsumeAsync<MediaProcessRequested>(cancellationToken: stoppingToken),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = MaxConcurrency,
                        CancellationToken = stoppingToken,
                    },
                    async (msg, ct) => await HandleAsync(msg, ct));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{Consumer} unavailable; retrying in 5s.", DurableName);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task HandleAsync(INatsJSMsg<MediaProcessRequested> msg, CancellationToken ct)
    {
        var job = msg.Data;
        if (job is null)
        {
            // A message this consumer cannot read. Previously this acked and returned in
            // silence, which is the worst available behaviour: the job disappears, the asset
            // stays in Processing forever, and nothing anywhere records that it happened.
            // The upload looks successful to the tenant and the media never appears.
            //
            // It also made the failure undiagnosable. Every outward signal was healthy -- the
            // stream held the message, the consumer existed with the right filter, delivery
            // and ack counters were clean -- because the message really had been delivered
            // and really had been acked. Three runs of a test went into establishing that
            // nothing had gone wrong, which is exactly what a silent branch buys you.
            //
            // So: say what happened, mark the asset, and only then ack. Still ack, because
            // the message is genuinely unreadable and redelivering it forever would block the
            // work queue behind a poison message.
            var reason = msg.Error?.Message ?? "message payload could not be deserialized";
            logger.LogError(
                "{Consumer} received a message on {Subject} it could not deserialize ({Reason}); " +
                "acking to avoid a poison message. Sequence {Sequence}.",
                DurableName, msg.Subject, reason, msg.Metadata?.Sequence.Stream);
            await msg.AckAsync(cancellationToken: ct);
            return;
        }
        // Renews this message's redelivery lease for as long as the job runs -- see AckWait.
        await using var lease = AckHeartbeat.Start(msg, AckHeartbeatInterval, logger);

        // The job's tenant, for the database too: every asset lookup below goes by id alone, and
        // this is what keeps them inside that tenant (ADR 0015). MarkFailedAsync runs inside it.
        using var rls = RlsScope.Tenant(job.TenantId);
        using var scope = services.CreateScope();

        // The person who uploaded the asset, carried from the upload request. Without it the
        // derivative work reads as the platform acting on its own.
        using var context = msg.RestoreAuditContext(scope.ServiceProvider, job.TenantId);
        var audit = scope.ServiceProvider.GetRequiredService<IAuditRecorder>();

        // A span for the job itself. RestoreAuditContext above has already made this a child of
        // the span that requested the upload, so a slow transcode appears inside the trace of
        // the request that caused it rather than as an unexplained gap between two services.
        using var activity = DcmsActivitySource.Start($"media.process.{job.Category}");
        activity?.SetTag("dcms.media.asset_id", job.AssetId.ToString());
        activity?.SetTag("dcms.media.category", job.Category.ToString());

        var assets = scope.ServiceProvider.GetRequiredService<MediaDbContext>().Assets.IgnoreTenantFilter();
        var started = Stopwatch.GetTimestamp();
        var succeeded = false;

        try
        {
            // A redelivery after success (a lost ack): running again would re-sanitize the original,
            // hit the variant index and mark a finished asset Failed.
            // shortcut: if the first run's media.processed publish failed, that notice is not resent.
            if (await assets.AnyAsync(a => a.Id == job.AssetId && a.Status == MediaStatus.Ready, ct))
            {
                await msg.AckAsync(cancellationToken: ct);
                return;
            }
            if (job.JobId is { } jobId)
            {
                await Reporter.StartedAsync(jobId, job.TenantId, ProgressScale, "jobs.stages.converting", ct);
            }
            await ProcessAsync(job, scope, ct);
            await msg.AckAsync(cancellationToken: ct);
            succeeded = true;
            if (job.JobId is { } done)
            {
                await Reporter.SucceededAsync(done, job.TenantId, new { assetId = job.AssetId }, ct);
            }
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            // And the consumer span too: a child's status does not propagate to its parent, so
            // without this a failed transcode counts as a successfully handled message.
            context.Failed(ex.Message);

            // A storage or database blip (a deploy rolling a container) is retried; only a file that
            // cannot be read, or the last delivery, fails the asset. Never one already Ready.
            var badFile = ex is FFMpegException or FFProbeException or MediaSanitizationException or NetVips.VipsException;
            if (!badFile && (msg.Metadata?.NumDelivered ?? 1) < MaxDeliverLimit)
            {
                logger.LogWarning(ex, "Processing asset {AssetId} failed; will retry.", job.AssetId);
                await msg.NakAsync(delay: TimeSpan.FromSeconds(30), cancellationToken: ct);
            }
            else if (await assets.AnyAsync(a => a.Id == job.AssetId && a.Status == MediaStatus.Ready, ct))
            {
                logger.LogError(ex, "Asset {AssetId} is ready but finishing it failed; left ready.", job.AssetId);
                await msg.AckAsync(cancellationToken: ct);
            }
            else
            {
                logger.LogError(ex, "Failed processing asset {AssetId}", job.AssetId);
                // ffmpeg's own words are a page of build flags and a temp path; the log above keeps them.
                var reason = ex is FFMpegException or FFProbeException
                    ? "The file could not be converted: it is damaged, or in a format that cannot be read."
                    : ex.Message;
                await MarkFailedAsync(job, reason, ct);
                if (job.JobId is { } failed)
                {
                    await Reporter.FailedAsync(failed, job.TenantId, "jobs.error.mediaProcessing", reason, ct);
                }

                // The upload succeeded and the asset is unusable — a state the tenant will notice
                // and ask about, and one nothing else records.
                audit.Record(AuditActions.MediaProcessingFailed)
                    .For("media_asset", job.AssetId)
                    .As(AuditCategory.System)
                    .Failed(ex.Message);

                await msg.AckAsync(cancellationToken: ct); // recorded; don't redeliver poison messages
            }
        }

        metrics.MediaProcessed(
            job.TenantId,
            // The enum's name, not its number: a dashboard legend reading "1" is useless, and
            // a numeric value would silently change meaning if the enum is ever reordered.
            job.Category.ToString(),
            succeeded,
            succeeded ? await VariantBytesAsync(scope, job.AssetId, ct) : 0,
            Stopwatch.GetElapsedTime(started));

        await audit.FlushAsync(ct);
    }

    protected abstract Task ProcessAsync(MediaProcessRequested job, IServiceScope scope, CancellationToken ct);

    /// <summary>Progress is reported in thousandths: fine enough for a bar, coarse enough to read.</summary>
    private const long ProgressScale = 1000;

    private IJobReporter Reporter => services.GetRequiredService<IJobReporter>();

    /// <summary>
    /// How far the conversion is, 0 to 1, onto the job's row (ADR 0024). Free to call often: the
    /// reporter sends at most one a second. A request from before jobs existed has no job, and
    /// this does nothing.
    /// </summary>
    protected ValueTask ReportAsync(MediaProcessRequested job, double fraction, string stageKey, CancellationToken ct) =>
        job.JobId is { } id
            ? Reporter.ProgressAsync(id, job.TenantId, (long)(Math.Clamp(fraction, 0, 1) * ProgressScale), ProgressScale, stageKey, ct)
            : ValueTask.CompletedTask;

    protected async Task<string> DownloadToTempAsync(string objectKey, string extension, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dcms-{Guid.NewGuid():N}{extension}");
        try
        {
            await using var source = await storage.GetAsync(Bucket, objectKey, ct);
            await using var file = File.Create(path);
            await source.CopyToAsync(file, ct);
            return path;
        }
        catch
        {
            File.Delete(path); // up to 1 GB, and every retry would leave another
            throw;
        }
    }

    protected async Task UploadFileAsync(string objectKey, string localPath, string contentType, CancellationToken ct)
    {
        await using var stream = File.OpenRead(localPath);
        await storage.PutAsync(Bucket, objectKey, stream, stream.Length, contentType, ct);
    }

    protected async Task UploadBytesAsync(string objectKey, byte[] data, string contentType, CancellationToken ct)
    {
        await using var stream = new MemoryStream(data);
        await storage.PutAsync(Bucket, objectKey, stream, data.Length, contentType, ct);
    }

    protected async Task CompleteAsync(IServiceScope scope, MediaProcessRequested job, IReadOnlyList<string> variantKinds, string? metadataJson, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        var asset = await db.Assets.IgnoreTenantFilter().FirstOrDefaultAsync(a => a.Id == job.AssetId, ct);
        if (asset is not null)
        {
            asset.Status = MediaStatus.Ready;
            asset.UpdatedAt = DateTimeOffset.UtcNow;
            if (metadataJson is not null)
            {
                asset.MetadataJson = metadataJson;
            }
            await db.SaveChangesAsync(ct);
        }
        await events.PublishAsync(Subjects.MediaProcessed, new MediaProcessed(
            Guid.NewGuid(), DateTimeOffset.UtcNow, job.TenantId, job.AssetId, job.Category, variantKinds), ct);
    }

    /// <summary>
    /// Total bytes this job actually wrote, counted from the variant rows it produced.
    ///
    /// <para>Read back rather than accumulated by the transcoders, because the ladders differ:
    /// images produce a webp set, video produces an HLS tree of segments plus playlists plus a
    /// poster, and audio produces one file plus a waveform. Summing the rows is the only place
    /// where "what did this cost the object store" has one answer for all three.</para>
    ///
    /// <para>Failure here is swallowed. A byte count is a dashboard number, and losing one must
    /// never turn a completed job into a failed one.</para>
    /// </summary>
    private async Task<long> VariantBytesAsync(IServiceScope scope, Guid assetId, CancellationToken ct)
    {
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            return await db.Variants
                .IgnoreTenantFilter()
                .Where(v => v.AssetId == assetId)
                .SumAsync(v => (long?)v.SizeBytes, ct) ?? 0;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not total variant bytes for {AssetId}.", assetId);
            return 0;
        }
    }

    private async Task MarkFailedAsync(MediaProcessRequested job, string error, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            var asset = await db.Assets.IgnoreTenantFilter().FirstOrDefaultAsync(a => a.Id == job.AssetId, ct);
            if (asset is not null)
            {
                asset.Status = MediaStatus.Failed;
                asset.Error = error;
                await db.SaveChangesAsync(ct);
            }
            await events.PublishAsync(Subjects.MediaFailed,
                new MediaFailed(Guid.NewGuid(), DateTimeOffset.UtcNow, job.TenantId, job.AssetId, error), ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed recording media failure for {AssetId}", job.AssetId);
        }
    }
}
