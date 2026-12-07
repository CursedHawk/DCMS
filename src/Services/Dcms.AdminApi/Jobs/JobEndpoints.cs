using Dcms.Shared.Data.Audit;
using Dcms.Shared.Data.Cms;
using Dcms.PluginSdk.Abstractions;
using System.Linq.Expressions;
using System.Text.Json;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Audit.Propagation;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;
using NATS.Client.JetStream;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Jobs;

/// <param name="ErrorDetail">
/// What went wrong, in words. Withheld from tenants for an unexpected failure
/// (<c>jobs.error.failed</c>), whose detail is an exception message about our internals; a
/// handler's own <see cref="JobFailedException"/> detail is meant for them and is shown.
/// </param>
/// <param name="Retryable">Whether <c>POST …/retry</c> would do anything.</param>
/// <param name="Routine">Work nobody is waiting on (a schedule's tick); see <see cref="Job.Routine"/>.</param>
/// <param name="Links">
/// Where it comes from and where to read more (<see cref="JobLinkRels"/>), admin SPA paths. A
/// job's <see cref="Job.LinkPath"/> is its <c>result</c> link.
/// </param>
public sealed record JobDto(
    Guid Id,
    Guid? TenantId,
    string? TenantSlug,
    string? TenantName,
    Guid? ParentId,
    string Kind,
    string Lane,
    string Source,
    string TitleKey,
    JsonElement Params,
    string Status,
    long Done,
    long? Total,
    string? StageKey,
    string? ErrorKey,
    string? ErrorDetail,
    string? LinkPath,
    bool Cancelable,
    bool CancelRequested,
    bool Retryable,
    int Attempts,
    int MaxAttempts,
    Guid? ActorUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset UpdatedAt,
    long Seq,
    JsonElement? Result,
    JobOriginDto Origin,
    bool Routine,
    IReadOnlyList<JobLink> Links)
{
    /// <param name="members">The viewing tenant's members' emails by user id; the only names a tenant is shown.</param>
    public static JobDto From(
        Job j, bool forOperator, (string Slug, string? Name)? tenant = null, IReadOnlyDictionary<Guid, string>? members = null) => new(
        j.Id, j.TenantId, tenant?.Slug, tenant?.Name, j.ParentId, j.Kind, j.Lane, j.Source, j.TitleKey,
        JsonDocument.Parse(j.ParamsJson).RootElement.Clone(),
        j.Status.ToString(), j.Done, j.Total, j.StageKey, j.ErrorKey,
        forOperator || j.ErrorKey != "jobs.error.failed" ? j.ErrorDetail : null,
        j.LinkPath,
        j.Cancelable && !j.IsFinished,
        j.CancelRequestedAt is not null && !j.IsFinished,
        j.Status is JobStatus.Failed or JobStatus.Canceled && (JobDispatch.IsDispatched(j.Lane) || j.Lane == JobLanes.Group),
        j.Attempts, j.MaxAttempts, j.ActorUserId, j.CreatedAt, j.StartedAt, j.FinishedAt, j.UpdatedAt, j.Seq,
        j.ResultJson is null ? null : JsonDocument.Parse(j.ResultJson).RootElement.Clone(),
        JobOriginDto.From(j, forOperator, members),
        j.Routine,
        LinksOf(j));

    private static List<JobLink> LinksOf(Job j)
    {
        var links = j.LinksJson is null ? [] : JsonSerializer.Deserialize<List<JobLink>>(j.LinksJson, JsonSerializerOptions.Web) ?? [];
        if (j.LinkPath is { } result && links.All(l => l.Rel != JobLinkRels.Result))
        {
            links.Add(new JobLink(JobLinkRels.Result, result));
        }
        return links;
    }
}

/// <summary>
/// Who or what started a job, read back from the request context it was enqueued under (the
/// same context its worker restores). A job queued by a worker on someone's behalf, such as a
/// Drive file's conversion, names that someone.
///
/// <para><b>What a tenant is told is narrower than what was captured.</b> A job is visible to
/// everyone holding the feature's permission, not only to those who may read the audit log, so a
/// tenant gets a person's email only when that person is one of its own members (from the
/// membership directory, not the captured display), a plugin's id, and the actor's kind.
/// Not a platform operator's email, a service client's id, or which of our processes queued it.</para>
/// </summary>
/// <param name="ActorKind">
/// <c>User</c>, <c>EndUser</c>, <c>ServiceClient</c>, <c>Webhook</c>, <c>Plugin</c> or
/// <c>System</c>; <c>System</c> when nothing was captured.
/// </param>
/// <param name="ActorName">A person's email or name; a client, plugin or service's id otherwise.</param>
/// <param name="Service">The process that enqueued it. Operators only.</param>
/// <param name="TraceId">The originating request's trace. Operators only.</param>
public sealed record JobOriginDto(string ActorKind, string? ActorName, string? Service, string? TraceId)
{
    public static JobOriginDto From(Job j, bool forOperator, IReadOnlyDictionary<Guid, string>? members)
    {
        var header = AuditPropagation.FromJson(j.ContextJson);
        var kind = header(AuditPropagation.ActorKind) ?? nameof(Dcms.Shared.Kernel.Abstractions.ActorKind.System);
        if (forOperator)
        {
            return new(kind, header(AuditPropagation.ActorDisplay), j.Source, header(AuditPropagation.TraceId));
        }
        var name = kind == nameof(Dcms.Shared.Kernel.Abstractions.ActorKind.Plugin)
            ? header(AuditPropagation.ActorDisplay)
            : j.ActorUserId is { } user && members?.TryGetValue(user, out var email) == true ? email : null;
        return new(kind, name, null, null);
    }
}

public sealed record JobPageDto(IReadOnlyList<JobDto> Items, string? NextCursor);

public sealed record JobDetailDto(JobDto Job, IReadOnlyList<JobDto> Children);

public sealed record TenantJobSummaryDto(Guid? TenantId, string? TenantSlug, string? TenantName, int Queued, int Running, int FailedLast24h);

public sealed record QueueDepthDto(string Stream, string Consumer, ulong Pending, long AckPending);

public sealed record JobOverviewDto(IReadOnlyList<TenantJobSummaryDto> Tenants, IReadOnlyList<QueueDepthDto> Queues);

/// <summary>
/// The jobs ledger over REST (ADR 0024): the admin SPA's progress ring and jobs page, and the
/// platform console's cross-tenant view (reached through platform-api).
///
/// <para><b>Who sees a job.</b> A member sees a job if they hold its
/// <see cref="Job.RequiredPermission"/> (the one gating the feature it belongs to), if it has
/// none, or if they started it. Checked at read time, unlike notifications: a job is live state
/// rather than a record of news, and somebody granted the permission mid-import should see the
/// import. Cancel and retry ask the same question. Only top-level jobs are listed; a group's
/// children come with it.</para>
/// </summary>
public static class JobEndpoints
{
    private const string VisibilityGate =
        "Gated in the handler by the job's own RequiredPermission (or authorship): the permission "
        + "differs per job, so no single endpoint permission can express it.";

    private const int DefaultLimit = 30;
    private const int MaxLimit = 100;

    /// <summary>The durable consumers whose backlog the console shows: every work queue.</summary>
    private static readonly string[] QueueStreams = ["JOBS", "MEDIA", "SITES", "EMAIL", "PLUGIN_JOBS"];

    /// <summary>
    /// Event streams whose durable consumers are background work too (ADR 0036): notifications,
    /// audit ingest, cache invalidation, plugin events. Their lag is how a stalled consumer shows,
    /// since they leave no ledger row per event. Ephemeral consumers (a replica's own cache
    /// listener, the socket push) are left out: they are not work anyone waits on.
    /// </summary>
    private static readonly string[] EventStreams =
        ["TENANCY", "CMS", "MEDIA_EVENTS", "SITES_EVENTS", "AUDIT", "NOTIFY", "PLUGIN_EVENTS", "JOBS_EVENTS", "ANALYTICS"];

    public static void MapJobEndpoints(this WebApplication app)
    {
        const string tenantRoot = "/api/admin/jobs";

        app.MapGet(tenantRoot, async (
            JobsDbContext db, TenancyDbContext tenancy, ITenantContext ctx, CurrentUser me, IPermissionResolver resolver,
            string? status, string? cursor, int? limit, CancellationToken ct) =>
        {
            // A superadmin passes VisibleAsync with no tenant; without this the list 500s (and would span tenants).
            if (ctx.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a tenant first." });
            var visible = await VisibleAsync(ctx, me, resolver, ct);
            var query = db.Jobs.AsNoTracking().Where(j => j.ParentId == null).Where(visible);
            var page = await PageAsync(query, status, cursor, limit, j => j, ct);
            var members = await MemberEmailsAsync(tenancy, tenantId, page.Items, ct);
            return Results.Ok(new JobPageDto(
                page.Items.Select(j => JobDto.From(j, forOperator: false, members: members)).ToList(), page.NextCursor));
        }).RequireAuthorization()
          .Cli("jobs.list", "Background jobs (imports, builds, deployments), newest first.", CliRisk.Read);

        app.MapGet(tenantRoot + "/{id:guid}", async (
            Guid id, JobsDbContext db, TenancyDbContext tenancy, ITenantContext ctx, CurrentUser me, IPermissionResolver resolver, CancellationToken ct) =>
        {
            if (ctx.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a tenant first." });
            var visible = await VisibleAsync(ctx, me, resolver, ct);
            var job = await db.Jobs.AsNoTracking().Where(visible).FirstOrDefaultAsync(j => j.Id == id, ct);
            if (job is null)
            {
                return Results.NotFound();
            }
            var children = await db.Jobs.AsNoTracking().Where(j => j.ParentId == id)
                .OrderBy(j => j.CreatedAt).ToListAsync(ct);
            var members = await MemberEmailsAsync(tenancy, tenantId, [job, .. children], ct);
            return Results.Ok(new JobDetailDto(JobDto.From(job, false, members: members),
                children.Select(c => JobDto.From(c, false, members: members)).ToList()));
        }).RequireAuthorization()
          .Cli("jobs.get", "One background job in full: progress, result or error.", CliRisk.Read);

        app.MapPost(tenantRoot + "/{id:guid}/cancel", async (
            Guid id, JobsDbContext db, ITenantContext ctx, CurrentUser me, IPermissionResolver resolver,
            JobControl control, CancellationToken ct) =>
        {
            var visible = await VisibleAsync(ctx, me, resolver, ct);
            var job = await db.Jobs.AsNoTracking().Where(visible).FirstOrDefaultAsync(j => j.Id == id, ct);
            return job is null ? Results.NotFound() : CancelResult(await control.CancelAsync(job, ct));
        }).RequireAuthorization()
          .WithAudit(AuditActions.JobCanceled, "job")
          .PermissionExempt(VisibilityGate)
          .Cli("jobs.cancel", "Cancels a running job; what it already did stays done.", CliRisk.Dangerous);

        app.MapPost(tenantRoot + "/{id:guid}/retry", async (
            Guid id, JobsDbContext db, ITenantContext ctx, CurrentUser me, IPermissionResolver resolver,
            JobControl control, CancellationToken ct) =>
        {
            var visible = await VisibleAsync(ctx, me, resolver, ct);
            var job = await db.Jobs.AsNoTracking().Where(visible).FirstOrDefaultAsync(j => j.Id == id, ct);
            return job is null ? Results.NotFound() : RetryResult(await control.RetryAsync(job, ct));
        }).RequireAuthorization()
          .WithAudit(AuditActions.JobRetried, "job")
          .PermissionExempt(VisibilityGate)
          .Cli("jobs.retry", "Runs a failed job again, from the start.", CliRisk.Safe);

        MapPlatform(app);
    }

    /// <summary>
    /// The console's view, every tenant at once. Called by platform-api on the console's service
    /// token with the operator propagated (or by a SuperAdmin directly); platform-api has already
    /// checked the operator's platform permission.
    /// </summary>
    private static void MapPlatform(WebApplication app)
    {
        const string root = "/api/admin/platform/jobs";

        app.MapGet(root, async (
            JobsDbContext db, TenancyDbContext tenancy, ConsoleCaller console,
            string? status, Guid? tenantId, bool? platformOnly, string? cursor, int? limit, CancellationToken ct) =>
        {
            if (!console.Allowed)
            {
                return Results.Forbid();
            }
            using var rls = RlsScope.Platform();
            var query = db.Jobs.IgnoreTenantFilter().AsNoTracking().Where(j => j.ParentId == null);
            if (tenantId is { } t)
            {
                query = query.Where(j => j.TenantId == t);
            }
            else if (platformOnly == true)
            {
                query = query.Where(j => j.TenantId == null);
            }
            var page = await PageAsync(query, status, cursor, limit, j => j, ct);
            var names = await TenantNamesAsync(tenancy, page.Items.Select(j => j.TenantId), ct);
            return Results.Ok(new JobPageDto(
                page.Items.Select(j => JobDto.From(j, forOperator: true, Name(names, j.TenantId))).ToList(),
                page.NextCursor));
        }).RequireAuthorization()
          .AllowConsoleService("The console's jobs page lists every tenant's background work.")
          .NotForCli("A platform operator route, for the platform console: not a workspace operation.");

        app.MapGet(root + "/overview", async (
            JobsDbContext db, TenancyDbContext tenancy, CmsDbContext cms, AuditDbContext audit, ConsoleCaller console,
            INatsJSContext jetStream, CancellationToken ct) =>
        {
            if (!console.Allowed)
            {
                return Results.Forbid();
            }
            using var rls = RlsScope.Platform();
            var since = DateTimeOffset.UtcNow.AddHours(-24);
            var rows = await db.Jobs.IgnoreTenantFilter().AsNoTracking()
                .Where(j => j.ParentId == null
                            && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running
                                || (j.Status == JobStatus.Failed && j.UpdatedAt >= since)))
                .GroupBy(j => j.TenantId)
                .Select(g => new
                {
                    TenantId = g.Key,
                    Queued = g.Count(j => j.Status == JobStatus.Queued),
                    Running = g.Count(j => j.Status == JobStatus.Running),
                    Failed = g.Count(j => j.Status == JobStatus.Failed),
                })
                .ToListAsync(ct);
            var names = await TenantNamesAsync(tenancy, rows.Select(r => r.TenantId), ct);
            var tenants = rows
                .Select(r => new TenantJobSummaryDto(r.TenantId, Name(names, r.TenantId)?.Slug, Name(names, r.TenantId)?.Name,
                    r.Queued, r.Running, r.Failed))
                .OrderByDescending(r => r.Running).ThenByDescending(r => r.Queued)
                .ToList();
            var queues = await QueueDepthsAsync(jetStream, ct);
            // The two outboxes jobs-worker drains, as backlogs: rows written and not yet sent on.
            // rls: platform -- a count across every tenant's outbox, under the scope above.
            queues.Add(new QueueDepthDto("outbox", "cms.content_outbox",
                (ulong)await cms.Outbox.IgnoreQueryFilters().AsNoTracking().LongCountAsync(o => o.SentAt == null, ct), 0));
            queues.Add(new QueueDepthDto("outbox", "audit.audit_outbox",
                (ulong)await audit.Outbox.AsNoTracking().LongCountAsync(o => o.AppliedAt == null, ct), 0));
            return Results.Ok(new JobOverviewDto(tenants, queues));
        }).RequireAuthorization()
          .AllowConsoleService("The console's jobs page shows backlog per tenant and per queue.")
          .NotForCli("A platform operator route, for the platform console: not a workspace operation.");

        app.MapGet(root + "/{id:guid}", async (Guid id, JobsDbContext db, TenancyDbContext tenancy, ConsoleCaller console, CancellationToken ct) =>
        {
            if (!console.Allowed)
            {
                return Results.Forbid();
            }
            using var rls = RlsScope.Platform();
            var job = await db.Jobs.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);
            if (job is null)
            {
                return Results.NotFound();
            }
            var children = await db.Jobs.IgnoreTenantFilter().AsNoTracking()
                .Where(j => j.ParentId == id && j.TenantId == job.TenantId).OrderBy(j => j.CreatedAt).ToListAsync(ct);
            var names = await TenantNamesAsync(tenancy, [job.TenantId], ct);
            var tenantName = Name(names, job.TenantId);
            return Results.Ok(new JobDetailDto(JobDto.From(job, true, tenantName),
                children.Select(c => JobDto.From(c, true, tenantName)).ToList()));
        }).RequireAuthorization()
          .AllowConsoleService("The console's job detail.")
          .NotForCli("A platform operator route, for the platform console: not a workspace operation.");

        app.MapPost(root + "/{id:guid}/cancel", async (Guid id, JobsDbContext db, ConsoleCaller console, JobControl control, CancellationToken ct) =>
        {
            if (!console.Allowed)
            {
                return Results.Forbid();
            }
            var job = await FindAnyAsync(db, id, ct);
            return job is null ? Results.NotFound() : CancelResult(await control.CancelAsync(job, ct));
        }).RequireAuthorization()
          .WithAudit(AuditActions.PlatformJobCanceled, "job")
          .AllowConsoleService("An operator stopping a tenant's or the platform's background job.")
          .NotForCli("A platform operator route, for the platform console: not a workspace operation.");

        app.MapPost(root + "/{id:guid}/retry", async (Guid id, JobsDbContext db, ConsoleCaller console, JobControl control, CancellationToken ct) =>
        {
            if (!console.Allowed)
            {
                return Results.Forbid();
            }
            var job = await FindAnyAsync(db, id, ct);
            return job is null ? Results.NotFound() : RetryResult(await control.RetryAsync(job, ct));
        }).RequireAuthorization()
          .WithAudit(AuditActions.PlatformJobRetried, "job")
          .AllowConsoleService("An operator re-running a failed background job.")
          .NotForCli("A platform operator route, for the platform console: not a workspace operation.");
    }

    /// <summary>
    /// The visibility rule as a predicate. Runs inside the request's tenant, so the EF filter
    /// already confines it to that tenant; this narrows to what the caller may see there.
    /// </summary>
    private static async Task<Expression<Func<Job, bool>>> VisibleAsync(
        ITenantContext ctx, CurrentUser me, IPermissionResolver resolver, CancellationToken ct)
    {
        var userId = me.RequireUserId();
        if (me.IsSuperAdmin)
        {
            return j => true;
        }
        var permissions = await resolver.GetPermissionsAsync(ctx.TenantId!.Value, userId, ct);
        // A plugin job without an instance (or from before plugin permissions were per instance)
        // names a plugin-wide key: held on any instance.
        var held = permissions.Concat(permissions.Select(PluginPermissions.WithoutInstance)).Distinct().ToArray();
        return j => j.RequiredPermission == null || held.Contains(j.RequiredPermission) || j.ActorUserId == userId;
    }

    /// <summary>Newest first, keyset-paged on CreatedAt (an offset skips rows as new jobs arrive).</summary>
    private static async Task<(IReadOnlyList<T> Items, string? NextCursor)> PageAsync<T>(
        IQueryable<Job> query, string? status, string? cursor, int? limit, Func<Job, T> map, CancellationToken ct)
    {
        query = status switch
        {
            "active" => query.Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running),
            "finished" => query.Where(j => j.Status == JobStatus.Succeeded || j.Status == JobStatus.Failed || j.Status == JobStatus.Canceled),
            // The popover's "recently finished": a routine job that went fine is not news.
            "recent" => query.Where(j => (j.Status == JobStatus.Succeeded && !j.Routine) || j.Status == JobStatus.Failed || j.Status == JobStatus.Canceled),
            "failed" => query.Where(j => j.Status == JobStatus.Failed),
            _ => query,
        };
        if (!string.IsNullOrWhiteSpace(cursor)
            && DateTimeOffset.TryParse(cursor, null, System.Globalization.DateTimeStyles.RoundtripKind, out var before))
        {
            query = query.Where(j => j.CreatedAt < before);
        }
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var rows = await query.OrderByDescending(j => j.CreatedAt).Take(take + 1).ToListAsync(ct);
        var page = rows.Take(take).ToList();
        return (page.Select(map).ToList(), rows.Count > take ? page[^1].CreatedAt.ToString("O") : null);
    }

    private static async Task<JobPageDto> PageAsync(
        IQueryable<Job> query, string? status, string? cursor, int? limit, Func<Job, JobDto> map, CancellationToken ct)
    {
        var (items, next) = await PageAsync<JobDto>(query, status, cursor, limit, map, ct);
        return new JobPageDto(items, next);
    }

    private static async Task<Job?> FindAnyAsync(JobsDbContext db, Guid id, CancellationToken ct)
    {
        using var rls = RlsScope.Platform();
        return await db.Jobs.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);
    }

    private static async Task<Dictionary<Guid, (string Slug, string? Name)>> TenantNamesAsync(
        TenancyDbContext tenancy, IEnumerable<Guid?> ids, CancellationToken ct)
    {
        var wanted = ids.OfType<Guid>().Select(g => g.ToString()).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return [];
        }
        using var rls = RlsScope.Platform();
        var rows = await tenancy.Tenants.AsNoTracking().Where(t => wanted.Contains(t.Id))
            .Select(t => new { t.Id, t.Identifier, t.Name }).ToListAsync(ct);
        return rows.ToDictionary(t => Guid.Parse(t.Id), t => (t.Identifier, t.Name));
    }

    /// <summary>The emails of those of the jobs' starters who are members of this tenant.</summary>
    private static async Task<Dictionary<Guid, string>> MemberEmailsAsync(
        TenancyDbContext tenancy, Guid tenantId, IEnumerable<Job> jobs, CancellationToken ct)
    {
        var ids = jobs.Select(j => j.ActorUserId).OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }
        return await tenancy.Memberships.AsNoTracking()
            .Where(m => m.TenantId == tenantId && ids.Contains(m.UserId))
            .ToDictionaryAsync(m => m.UserId, m => m.Email, ct);
    }

    private static (string Slug, string? Name)? Name(Dictionary<Guid, (string Slug, string? Name)> names, Guid? id) =>
        id is { } g && names.TryGetValue(g, out var n) ? n : null;

    private static async Task<List<QueueDepthDto>> QueueDepthsAsync(INatsJSContext jetStream, CancellationToken ct)
    {
        var depths = new List<QueueDepthDto>();
        foreach (var stream in QueueStreams)
        {
            try
            {
                var before = depths.Count;
                await foreach (var consumer in jetStream.ListConsumersAsync(stream, ct))
                {
                    var info = consumer.Info;
                    depths.Add(new QueueDepthDto(stream, info.Name, info.NumPending, info.NumAckPending));
                }
                if (depths.Count == before)
                {
                    // Nobody drains it. Exactly the case to show: work piling up with no worker
                    // (a container that never started) looks like nothing at all otherwise.
                    var info = (await jetStream.GetStreamAsync(stream, cancellationToken: ct)).Info;
                    depths.Add(new QueueDepthDto(stream, "", (ulong)Math.Max(0, info.State.Messages), 0));
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A stream this deployment does not have (yet). The rest of the page still answers.
            }
        }
        foreach (var stream in EventStreams)
        {
            try
            {
                await foreach (var consumer in jetStream.ListConsumersAsync(stream, ct))
                {
                    var info = consumer.Info;
                    if (info.Config.DurableName is not null)
                    {
                        depths.Add(new QueueDepthDto(stream, info.Name, info.NumPending, info.NumAckPending));
                    }
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // As above: a stream this deployment does not have.
            }
        }
        return depths;
    }

    private static IResult CancelResult(CancelOutcome outcome) => outcome switch
    {
        CancelOutcome.Canceled => Results.Ok(new { status = "canceled" }),
        CancelOutcome.Requested => Results.Accepted(value: new { status = "cancelRequested" }),
        CancelOutcome.NotCancelable => Results.Conflict(new { error = "job-not-cancelable" }),
        _ => Results.NotFound(),
    };

    private static IResult RetryResult(bool retried) =>
        retried ? Results.Accepted(value: new { status = "queued" }) : Results.Conflict(new { error = "job-not-retryable" });
}
