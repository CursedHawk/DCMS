using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Dcms.Shared.Audit;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Jobs;
using Dcms.Shared.Messaging;
using Dcms.Shared.Storage;
using Dcms.Shared.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

using Dcms.Shared.Data;
namespace Dcms.SiteBuilder;

/// <summary>
/// Drains one <see cref="SiteBuildLane"/> of the site publish queue: turns each build's
/// definition snapshot into static artifacts (Mode A assembles the builder's HTML/CSS source,
/// Mode B runs the site's own React build, Mode C extracts an uploaded bundle), uploads them
/// to dcms-sites, activates the build and emits site.published. Cross-tenant (no ambient
/// tenant), so query filters are bypassed. Resilient to NATS being unavailable.
///
/// <para>One instance runs per lane — see <see cref="SiteBuildLane"/> for why there is more
/// than one, and note that the work below does not depend on which lane delivered the
/// message: <see cref="BuildAsync"/> dispatches on the job's own render mode, so a message
/// arriving on the "wrong" lane still builds correctly. The lane decides only what waits
/// behind what.</para>
/// </summary>
// rls: not applicable. site-builder connects as dcms_sitebuilder, which holds BYPASSRLS on
// purpose (infra/postgres/init/02-service-roles.sh) and does not move to dcms_app under ADR 0015.
public sealed class SitePublishConsumer(
    SiteBuildLane lane,
    INatsJSContext jetStream,
    IServiceProvider services,
    IObjectStorage storage,
    IOptions<StorageOptions> storageOptions,
    IEventPublisher events,
    StaticSiteAssembler assembler,
    ReactAppBuilder reactBuilder,
    DcmsMetrics metrics,
    ILogger<SitePublishConsumer> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    // A build takes minutes -- Mode B runs npm install plus vite build in a sandbox container,
    // and three minutes is ordinary. The JetStream default AckWait is 30 SECONDS, so every
    // publish was redelivered while its build was still running and the same build ran again,
    // and again. Nothing failed and nothing logged: the only visible trace was one
    // site.published event per run, which is how a single publish produced three "your site is
    // live" notifications (vps1 consumer_seq 134 against stream_seq 102 -- 32 rebuilds).
    //
    // The deadline stays short enough to notice a dead worker; AckHeartbeat renews it for as
    // long as the build is actually running. MaxDeliver then caps a crash loop: a build that
    // kills the process every time gets three attempts rather than forever.
    private static readonly TimeSpan AckWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AckHeartbeatInterval = TimeSpan.FromSeconds(40);
    private const int MaxDeliver = 3;

    /// <summary>
    /// How many builds this lane runs at once, and it is per lane rather than per service for
    /// the reason the lanes exist at all — see <see cref="SiteBuildLane"/>.
    ///
    /// <para>Worth keeping the older warning attached to it: this loop used to await each
    /// handler inline while passing <c>MaxAckPending = 2</c> to JetStream, which reads as "two
    /// builds at a time" and was not. <c>MaxAckPending</c> only bounds how many messages may
    /// be outstanding un-acked; the effective concurrency was always 1. The same confusion in
    /// the media worker cost a 17.5-second queue on an idle host.</para>
    /// </summary>
    private int MaxConcurrency => lane.Concurrency;

    private string Bucket => storageOptions.Value.SitesBucket;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var config = new ConsumerConfig(lane.DurableName)
                {
                    AckPolicy = ConsumerConfigAckPolicy.Explicit,
                    // No job handed out before a builder is free: one waiting here has no heartbeat, so
                    // behind a build longer than AckWait it was redelivered and built again.
                    MaxAckPending = MaxConcurrency,
                    AckWait = AckWait,
                    MaxDeliver = MaxDeliver,
                };

                // One filter or many. A single-subject lane sets FilterSubject because that is
                // what every JetStream version understands; multi-subject filters need a 2.10+
                // server, which this deployment has, and setting both fields at once is an
                // error rather than a belt-and-braces.
                if (lane.FilterSubjects.Length == 1)
                {
                    config.FilterSubject = lane.FilterSubjects[0];
                }
                else
                {
                    config.FilterSubjects = lane.FilterSubjects;
                }

                var consumer = await jetStream.CreateOrUpdateConsumerAsync(
                    Streams.Sites, config, stoppingToken);

                await Parallel.ForEachAsync(
                    consumer.ConsumeAsync<SitePublishRequested>(cancellationToken: stoppingToken),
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
                logger.LogWarning(ex,
                    "Site build lane {Lane} unavailable; retrying in 5s.", lane.DurableName);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task HandleAsync(INatsJSMsg<SitePublishRequested> msg, CancellationToken ct)
    {
        var job = msg.Data;
        if (job is null)
        {
            await msg.AckAsync(cancellationToken: ct);
            return;
        }

        // Renews this message's redelivery lease for as long as the build is running. Without
        // it the build outlives AckWait and JetStream hands the job to the next delivery while
        // this one is still working -- see the AckWait field above.
        await using var lease = AckHeartbeat.Start(msg, AckHeartbeatInterval, logger);

        // Puts back the person who clicked publish. Their context came through the content
        // outbox row, out of the dispatcher and across JetStream to get here — this is the far
        // end of that chain, and the record below is the reason the chain exists.
        using var serviceScope = services.CreateScope();
        using var context = msg.RestoreAuditContext(serviceScope.ServiceProvider, job.TenantId);
        var audit = serviceScope.ServiceProvider.GetRequiredService<IAuditRecorder>();

        // The build as a span, parented to the request that asked for it. That parentage runs
        // request -> content_outbox -> dispatcher -> JetStream -> here, which is a long way for
        // a trace to survive and is exactly what the traceparent header was added for. Before
        // it, this appeared as an unrelated root and "the publish took four minutes" could not
        // be attributed to the click that caused it.
        using var activity = DcmsActivitySource.Start("site.build");
        activity?.SetTag("dcms.site.id", job.SiteId.ToString());
        activity?.SetTag("dcms.site.build_id", job.BuildId.ToString());
        activity?.SetTag("dcms.site.render_mode", job.RenderMode);

        var started = Stopwatch.GetTimestamp();
        var succeeded = false;

        try
        {
            if (!await BuildAsync(job, serviceScope, ct))
            {
                await msg.AckAsync(cancellationToken: ct);
                return;
            }
            audit.Record(AuditActions.SitePublished)
                .For("site", job.SiteId)
                .With("build_id", job.BuildId)
                .With("render_mode", job.RenderMode);
            await msg.AckAsync(cancellationToken: ct);
            succeeded = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The service is stopping. Not acked, so the next one builds it.
            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            // The build span above is a child of the consumer span; a child's status does not
            // propagate, so the consumer span has to be told separately or the message counter
            // records a failed build as a handled success.
            context.Failed(ex.Message);
            if (IsTemporary(ex) && (msg.Metadata?.NumDelivered ?? 1) < MaxDeliver)
            {
                logger.LogWarning(ex, "Site build {BuildId} hit an outage; will retry.", job.BuildId);
                await msg.NakAsync(delay: TimeSpan.FromSeconds(30), cancellationToken: ct);
                return;
            }
            logger.LogError(ex, "Site build {BuildId} failed", job.BuildId);
            if (await FailAsync(job, ex.Message, ct))
            {
                audit.Record(AuditActions.SiteBuildFailed)
                    .For("site", job.SiteId)
                    .With("build_id", job.BuildId)
                    .Failed(ex.Message);
            }
            await msg.AckAsync(cancellationToken: ct);
        }

        // Mode A prerenders in C# and Mode B runs npm install plus vite build in a sandbox
        // container. They differ by orders of magnitude, so the render mode is a label rather
        // than something to average away — a single duration threshold across both would be
        // meaningless for either.
        metrics.SiteBuild(job.TenantId, job.RenderMode, succeeded, Stopwatch.GetElapsedTime(started));

        // Nothing else will: this service has no request pipeline, and its records go over
        // JetStream rather than riding a transaction of its own.
        await audit.FlushAsync(ct);
    }

    /// <summary>Storage, the database, the broker or the sandbox being away (a deploy rolling a container), not anything wrong with the site.</summary>
    public static bool IsTemporary(Exception ex) =>
        ex is HttpRequestException or IOException or TimeoutException or System.Data.Common.DbException
            or Minio.Exceptions.MinioException or NATS.Client.Core.NatsException
        || (ex.InnerException is { } inner && IsTemporary(inner));

    /// <summary>Builds, activates and announces; false when there was nothing to do.</summary>
    private async Task<bool> BuildAsync(SitePublishRequested job, IServiceScope scope, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<SitesDbContext>();

        var build = await db.Builds.IgnoreTenantFilter().FirstOrDefaultAsync(b => b.Id == job.BuildId, ct);
        if (build is null)
        {
            logger.LogWarning("Build {BuildId} not found; skipping.", job.BuildId);
            return false;
        }
        // Delivered again after it ended. Failed is final (its people were told); a build that went
        // live may have stopped before it was announced.
        if (build.Status == SiteBuildStatus.Failed) return false;
        if (build.Status == SiteBuildStatus.Succeeded)
        {
            await AnnounceAsync(build, ct);
            return true;
        }
        build.Status = SiteBuildStatus.Building;
        build.ContentHash ??= SiteFileMap.ContentHash(build.DefinitionSnapshotJson);
        await db.SaveChangesAsync(ct);
        // The job's id is the build's (ADR 0024). This is also the "Building" moment the console
        // never used to hear about: it reaches the jobs ring, and the deployments view with it.
        await Reporter.StartedAsync(build.Id, job.TenantId, null, "jobs.stages.building", ct);

        var mode = Enum.TryParse<SiteRenderMode>(job.RenderMode, ignoreCase: true, out var parsed)
            ? parsed : SiteRenderMode.StaticPrerender;
        if (await ReuseAsync(db, build, mode, ct))
        {
            // ADR 0044 GC3.6 / ADR 0045: these files are built already -- under this commit or a copy
            // of it -- and these modes' output is the files and nothing else.
        }
        else if (mode.IsViteApp())
        {
            build.LogObjectKey = LogKey(build.ArtifactPrefix);
            await BuildReactAppAsync(job, mode, build.DefinitionSnapshotJson, build.ArtifactPrefix, ct);
        }
        else if (mode == SiteRenderMode.StaticFiles)
        {
            await ExtractStaticBundleAsync(job, build.DefinitionSnapshotJson, build.ArtifactPrefix, ct);
        }
        else
        {
            await PrerenderAsync(job, build.DefinitionSnapshotJson, build.ArtifactPrefix, job.AnalyticsEnabled, ct);
        }

        build.Status = SiteBuildStatus.Succeeded;
        build.CompletedAt = DateTimeOffset.UtcNow;

        // An audit build (#649) is never made live: its own address serves it while it lasts, and
        // nothing is announced — no site was published.
        if (build.IsAudit)
        {
            await db.SaveChangesAsync(ct);
            await AnnounceAsync(build, ct);
            return true;
        }

        // BUG-03: resolve the site from the build, not the message, so a message pairing one
        // site's id with another site's build cannot activate a foreign artifact; and only
        // advance the active build when this one is at least as new as the current active build,
        // so a slower, older build (two run concurrently in the static lane) or a build that
        // finishes after a manual rollback cannot overwrite a newer live artifact.
        //
        // A publishing branch's build (#277) advances that branch's pointer, never release's.
        //
        // One build of a site at a time from here: two that each looked before the other saved
        // could leave the older one live.
        await using var activation = await db.Database.BeginExclusiveAsync($"site-active:{build.SiteId}", ct);
        var site = await db.Sites.IgnoreTenantFilter().FirstOrDefaultAsync(s => s.Id == build.SiteId, ct);
        var target = site is null || build.Branch is null ? null
            : await db.PublishBranches.IgnoreTenantFilter()
                .FirstOrDefaultAsync(b => b.SiteId == site.Id && b.Branch == build.Branch, ct);
        if (site is not null && (build.Branch is null || target is not null))
        {
            var current = build.Branch is null ? site.ActiveBuildId : target!.ActiveBuildId;
            var supersedes = true;
            if (current is { } activeId && activeId != build.Id)
            {
                var activeCreatedAt = await db.Builds.IgnoreTenantFilter().AsNoTracking()
                    .Where(b => b.Id == activeId)
                    .Select(b => (DateTimeOffset?)b.CreatedAt)
                    .FirstOrDefaultAsync(ct);
                supersedes = activeCreatedAt is null || build.CreatedAt >= activeCreatedAt;
            }

            if (supersedes)
            {
                if (target is not null) target.ActiveBuildId = build.Id;
                else site.ActiveBuildId = build.Id;
                site.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                logger.LogInformation(
                    "Build {BuildId} finished but a newer build is already active for site {SiteId}; not activating.",
                    build.Id, site.Id);
            }
        }
        await db.SaveChangesAsync(ct);
        await activation.CommitAsync(ct);

        await AnnounceAsync(build, ct);
        return true;
    }

    private async Task AnnounceAsync(SiteBuild build, CancellationToken ct)
    {
        if (!build.IsAudit)
        {
            await events.PublishAsync(Subjects.SitePublished, new SitePublished(
                    Guid.NewGuid(), DateTimeOffset.UtcNow, build.TenantId, build.SiteId, build.Id, build.ArtifactPrefix, build.EnvironmentId), ct,
                // One announcement a build, however often it is delivered.
                messageId: $"site.published:{build.Id}");
        }
        await Reporter.SucceededAsync(build.Id, build.TenantId, null, ct);
    }

    private IJobReporter Reporter => services.GetRequiredService<IJobReporter>();

    /// <summary>Files stored so far out of the build's total: the bar once the work is countable.</summary>
    private ValueTask StoredAsync(SitePublishRequested job, long done, long total, CancellationToken ct) =>
        Reporter.ProgressAsync(job.BuildId, job.TenantId, done, total, "jobs.stages.uploading", ct);

    // Mode A: assemble the builder's committed HTML/CSS source into static pages.
    private async Task PrerenderAsync(
        SitePublishRequested job, string definitionJson, string artifactPrefix, bool? analyticsEnabled, CancellationToken ct)
    {
        var files = SiteFileMap.Parse(definitionJson);
        if (files.Count == 0)
        {
            throw new InvalidOperationException(
                "This site has no source files to publish. Open it in the builder and save it, then publish again.");
        }

        // Whether the tenant records analytics comes from the message: this service
        // connects as a least-privilege role that reaches the `sites` schema alone,
        // so asking the database itself failed on every publish (42501) and silently
        // fell back to "enabled" — every site got a cookie banner. A message from
        // before the field existed says nothing, which still means enabled: err
        // towards asking rather than tracking.
        var site = assembler.Assemble(files, analyticsEnabled ?? true);

        var total = site.Pages.Count + site.Files.Count + 1;
        var stored = 0;
        foreach (var page in site.Pages)
        {
            var bytes = Encoding.UTF8.GetBytes(page.Html);
            await using var stream = new MemoryStream(bytes);
            await storage.PutAsync(Bucket, $"{artifactPrefix}/{page.FileName}", stream, bytes.Length, "text/html; charset=utf-8", ct);
            await StoredAsync(job, ++stored, total, ct);
        }

        // Stylesheets and any assets committed alongside them ship verbatim; the
        // pages link to them by their repo path, so the layout is preserved.
        foreach (var file in site.Files)
        {
            await using var stream = new MemoryStream(file.Content);
            await storage.PutAsync(Bucket, $"{artifactPrefix}/{file.FileName}", stream, file.Content.Length, file.ContentType, ct);
            await StoredAsync(job, ++stored, total, ct);
        }
    }

    /// <summary>A Mode D build's page list, which site-host makes its sitemap.xml from (#343).</summary>
    private async Task StorePagesAsync(string artifactPrefix, IEnumerable<SitemapPage> pages, CancellationToken ct)
    {
        var bytes = SitemapPages.Serialize(pages);
        await using var stream = new MemoryStream(bytes);
        await storage.PutAsync(Bucket, $"{artifactPrefix}/{SitemapPages.Key}", stream, bytes.Length, "application/json", ct);
    }

    // Mode C: extract the staged, pre-sanitized upload bundle into the build's
    // artifact prefix, one object per file. The snapshot carries the bundle key.
    private async Task ExtractStaticBundleAsync(SitePublishRequested job, string snapshotJson, string artifactPrefix, CancellationToken ct)
    {
        using var snapshot = JsonDocument.Parse(snapshotJson);
        if (!snapshot.RootElement.TryGetProperty("bundleKey", out var keyProp) ||
            keyProp.GetString() is not { Length: > 0 } bundleKey)
        {
            throw new InvalidOperationException("Static-files build snapshot is missing a bundle key.");
        }

        byte[] zipBytes;
        await using (var download = await storage.GetAsync(Bucket, bundleKey, ct))
        using (var ms = new MemoryStream())
        {
            await download.CopyToAsync(ms, ct);
            zipBytes = ms.ToArray();
        }

        using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var stored = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            // The bundle was sanitized at upload, but re-validate defensively.
            var path = StaticSiteFiles.NormalizeEntryPath(entry.FullName);
            if (path is null)
            {
                continue;
            }
            await using var es = await entry.OpenAsync(ct);
            using var buffer = new MemoryStream();
            await es.CopyToAsync(buffer, ct);
            buffer.Position = 0;
            await storage.PutAsync(Bucket, $"{artifactPrefix}/{path}", buffer, buffer.Length,
                StaticSiteFiles.ContentTypeFor(path), ct);
            await StoredAsync(job, ++stored, archive.Entries.Count, ct);
        }
    }

    // Mode B: materialize the site's project and run its own package-manager
    // install + build. The full step log is stored to object storage (under a
    // deterministic key) whether the build succeeds or fails, so the IDE can show
    // the user exactly why a build failed.
    /// <summary>
    /// ADR 0044 GC3.6, ADR 0045: build once, deploy everywhere. A Vite app's or a static bundle's output
    /// depends on its files alone: the snapshot is the commit's files, and the builder adds only a fixed,
    /// scrubbed environment and a fixed sandbox image, nothing of the site, environment or workspace. So
    /// files this workspace built already, in any of its environments and under any commit (a deployment
    /// onto a branch that moved on copies a commit), are copied, inside the store, into this build's own
    /// folder -- never pointed at: deleting that environment's site deletes its folder. Mode A's prerender
    /// also reads the workspace's content and settings, so it always builds. A copy that fails builds instead.
    /// </summary>
    private async Task<bool> ReuseAsync(SitesDbContext db, SiteBuild build, SiteRenderMode mode, CancellationToken ct)
    {
        if (build.IsAudit || build.GitCommitSha is not { } sha || build.ContentHash is not { } hash
            || !(mode.IsViteApp() || mode == SiteRenderMode.StaticFiles)) return false;
        var repo = await db.Sites.IgnoreTenantFilter().AsNoTracking().Where(s => s.Id == build.SiteId).Select(s => s.GitRepoFullName).FirstOrDefaultAsync(ct);
        if (repo is null) return false;
        var source = await (
                from b in db.Builds.IgnoreTenantFilter().AsNoTracking()
                join s in db.Sites.IgnoreTenantFilter().AsNoTracking() on b.SiteId equals s.Id
                // Found by its files' hash (or, built before there was one, by the very commit), and
                // then the files compared whole: what was built is what this build would build.
                where b.TenantId == build.TenantId && b.Id != build.Id && b.AuditToken == null
                      && (b.ContentHash == hash || (b.ContentHash == null && b.GitCommitSha == sha && s.GitRepoFullName == repo))
                      && b.DefinitionSnapshotJson == build.DefinitionSnapshotJson
                      && b.Status == SiteBuildStatus.Succeeded && s.RenderMode == mode
                orderby b.CompletedAt descending
                select new { b.Id, b.ArtifactPrefix, b.GitCommitSha })
            .FirstOrDefaultAsync(ct);
        if (source is null) return false;
        try
        {
            var copied = await storage.CopyPrefixAsync(Bucket, source.ArtifactPrefix + "/", build.ArtifactPrefix + "/", ct);
            if (copied == 0) return false;
            build.LogObjectKey = LogKey(build.ArtifactPrefix);
            build.ReusedFromBuildId = source.Id;
            var what = source.GitCommitSha == sha ? $"Commit {Short(sha)} was" : $"The files of commit {Short(sha)} (as commit {Short(source.GitCommitSha)}) were";
            await StoreLogAsync(build.ArtifactPrefix, $"✓ {what} built already (build {source.Id}); its {copied} file(s) were copied, nothing was rebuilt.\n", ct);
            logger.LogInformation("Build {BuildId} reuses build {SourceId} (commit {Sha}).", build.Id, source.Id, sha);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not reuse build {SourceId} for {BuildId}; building it.", source.Id, build.Id);
            try { await storage.DeletePrefixAsync(Bucket, build.ArtifactPrefix + "/", ct); } catch { /* the build overwrites it */ }
            return false;
        }
    }

    private static string Short(string? sha) => sha is null ? "?" : sha[..Math.Min(12, sha.Length)];

    private async Task BuildReactAppAsync(SitePublishRequested job, SiteRenderMode mode, string definitionJson, string artifactPrefix, CancellationToken ct)
    {
        // This service's own copy of the tree and of dist/; the sandbox gets them through
        // `docker cp` (SR2), so nothing here is shared with it.
        var workRoot = Environment.GetEnvironmentVariable("DCMS_BUILD_WORK_DIR");
        if (string.IsNullOrWhiteSpace(workRoot))
        {
            workRoot = Path.GetTempPath();
        }
        var workDir = Path.Combine(workRoot, $"dcms-react-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var log = new StringBuilder();
        try
        {
            // Install and build have no count of their own; the bar turns until the artifacts do.
            var artifacts = await reactBuilder.BuildAsync(definitionJson, workDir, log, ct);
            var stored = 0;
            foreach (var artifact in artifacts)
            {
                await using var stream = File.OpenRead(artifact.LocalPath);
                await storage.PutAsync(Bucket, $"{artifactPrefix}/{artifact.RelativePath}", stream, stream.Length, artifact.ContentType, ct);
                await StoredAsync(job, ++stored, artifacts.Count, ct);
            }
            // Only Mode D lists its pages itself, from its documents; every other site's sitemap
            // is what its people enter in the console (#648).
            if (mode == SiteRenderMode.ReactBuilder)
            {
                await StorePagesAsync(artifactPrefix, SitemapPageList.ForViteApp(SiteFileMap.Parse(definitionJson)), ct);
            }
            log.AppendLine($"✓ Build succeeded — {artifacts.Count} file(s) in dist/.");
        }
        finally
        {
            await StoreLogAsync(artifactPrefix, log.ToString(), ct);
            try { Directory.Delete(workDir, recursive: true); } catch { /* best effort */ }
        }
    }

    // Deterministic per-build log key so both the success and failure paths (which
    // run in different DB scopes) agree without threading the value between them.
    private static string LogKey(string artifactPrefix) => $"{artifactPrefix}/{SiteBuild.LogFile}";

    private async Task StoreLogAsync(string artifactPrefix, string log, CancellationToken ct)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(log);
            await using var stream = new MemoryStream(bytes);
            await storage.PutAsync(Bucket, LogKey(artifactPrefix), stream, bytes.Length, "text/plain; charset=utf-8", ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed storing build log for {Prefix}", artifactPrefix);
        }
    }

    /// <summary>Records the failure; false when the build is live already and only announcing it failed.</summary>
    private async Task<bool> FailAsync(SitePublishRequested job, string error, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
            var build = await db.Builds.IgnoreTenantFilter().FirstOrDefaultAsync(b => b.Id == job.BuildId, ct);
            if (build?.Status == SiteBuildStatus.Succeeded) return false;
            if (build is not null)
            {
                build.Status = SiteBuildStatus.Failed;
                build.Error = error;
                // The build log (if a React build got far enough to write one) lives at
                // a deterministic key; point the build at it so the IDE can show it.
                build.LogObjectKey ??= LogKey(build.ArtifactPrefix);
                build.CompletedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            // An audit build's failure is the audit's to report (#649), not a broken site.
            if (build?.IsAudit != true)
            {
                await events.PublishAsync(Subjects.SiteBuildFailed, new SiteBuildFailed(
                    Guid.NewGuid(), DateTimeOffset.UtcNow, job.TenantId, job.SiteId, job.BuildId, error, build?.EnvironmentId), ct);
            }
            await Reporter.FailedAsync(job.BuildId, job.TenantId, "jobs.error.buildFailed", error, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed recording site build failure for {BuildId}", job.BuildId);
        }
        return true;
    }
}
