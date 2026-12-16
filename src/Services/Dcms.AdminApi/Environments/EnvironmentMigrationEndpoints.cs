using System.Text.Json;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Deployments between a workspace's environments (ADR 0026): an environment's unpublished
/// configuration changes, cutting them into a migration, its history, and — from the receiving
/// side — every pending migration and change reviewed before anything is applied.
///
/// <para>Applying and rolling back are jobs: a site's git push or many plugin changes do not
/// belong on a request, and the job ledger shows the run to everyone working there.</para>
/// </summary>
public static class EnvironmentMigrationEndpoints
{
    public static IEndpointRouteBuilder MapEnvironmentMigrationEndpoints(this IEndpointRouteBuilder routes)
    {
        // ADR 0045: every route works on one solution's view of the environment (main when absent),
        // and what the engine refuses is a conflict to show, not a server error.
        var app = routes.MapGroup("").AddEndpointFilter<MigrationRefusals>();
        app.MapGet("/api/admin/environments/changes", async (
            Guid? solution, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var changes = await migrator.UnpublishedAsync(await CurrentAsync(environments, migrator, tenant, solution, ct), ct);
            return Results.Ok(changes.Select(c => View(c)));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("environments.changes", "What changed in this environment since its last migration was cut.", CliRisk.Read, crossEnvironment: true);

        // ADR 0045 part 2: a commit writes git, so it is a job; what can be refused now is refused now.
        app.MapPost("/api/admin/environments/migrations", async (
            CutRequest body, ITenantContext tenant, EnvironmentStore environments, CurrentUser me, EnvironmentMigrator migrator,
            IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            var name = body.Name?.Trim() ?? "";
            if (name.Length is 0 or > 200) return Results.BadRequest(new { error = "Name the migration (at most 200 characters)." });
            if (body.Changes is { Count: > 500 }) return Results.BadRequest(new { error = "Choose at most 500 changes." });
            var view = await CurrentAsync(environments, migrator, tenant, body.Solution, ct);
            var changes = await migrator.UnpublishedAsync(view, ct);
            var only = body.Changes?.ToHashSet(StringComparer.Ordinal);
            if (!changes.Any(c => only is null || only.Contains(c.Id)))
            {
                return Results.Conflict(new { error = "Nothing has changed since the last migration." });
            }
            var job = await EnqueueAsync(jobs, ledger, new JobSpec(
                SolutionJobKinds.Commit, view.TenantId,
                new EnvironmentCommitPayload(name, body.Description?.Trim(), body.Changes, me.UserId, me.Email, SolutionOf(view)),
                "jobs.kinds.environmentCommit.title",
                RequiredPermission: PlatformPermissions.EnvironmentsManage,
                DedupeKey: $"environments.commit:{view.Id:N}:{SolutionOf(view):N}:{view.HeadCommit}:{Hash(name, only)}",
                MaxAttempts: 1,
                LinkPath: SolutionLink(view, "changes")) { EnvironmentId = view.Id }, ct);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .AuditExempt(JobAudits)
          .Cli("environments.cut-migration", "Commits this environment's changes onto its branch, ready to deploy elsewhere (a job).", CliRisk.Safe, crossEnvironment: true);

        app.MapPost("/api/admin/environments/migrations/{migrationId:guid}/withdraw", async (
            Guid migrationId, Guid? solution, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            var view = await CurrentAsync(environments, migrator, tenant, solution, ct);
            var job = await EnqueueAsync(jobs, ledger, new JobSpec(
                SolutionJobKinds.Withdraw, view.TenantId, new EnvironmentWithdrawPayload(migrationId, SolutionOf(view)),
                "jobs.kinds.environmentWithdraw.title",
                RequiredPermission: PlatformPermissions.EnvironmentsManage,
                DedupeKey: $"environments.withdraw:{view.Id:N}:{migrationId:N}",
                MaxAttempts: 1,
                LinkPath: SolutionLink(view, "history")) { EnvironmentId = view.Id }, ct);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .AuditExempt(JobAudits)
          .Cli("environments.withdraw-migration", "Takes back the last commit made here, before anyone deploys it: its changes are uncommitted again (a job).", CliRisk.Safe, crossEnvironment: true);

        app.MapGet("/api/admin/environments/migrations", async (
            Guid? solution, ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, EnvironmentMigrator migrator,
            EnvironmentStore environments, CancellationToken ct) =>
        {
            // Whoever cuts migrations here or deploys into here, like the screens around it.
            var held = me.IsSuperAdmin ? null : await permissions.GetPermissionsAsync(tenant.TenantId!.Value, me.RequireUserId(), ct);
            if (held is not null && !held.Contains(PlatformPermissions.EnvironmentsManage) && !held.Contains(PlatformPermissions.EnvironmentsPromote))
            {
                return Results.Forbid();
            }
            var current = await CurrentAsync(environments, migrator, tenant, solution, ct);
            var history = await migrator.HistoryAsync(current, ct);
            var names = (await environments.ListAsync(current.TenantId, ct)).ToDictionary(e => e.Id, e => e.Name);
            return Results.Ok(history.Select(m => Row(m, names)));
        }).RequireAuthorization()
          .Cli("environments.migrations", "The migrations cut here or deployed here.", CliRisk.Read, crossEnvironment: true);

        // What the source has that this environment has not, change by change, against what
        // this environment holds now. Nothing is applied by reading it.
        app.MapGet("/api/admin/environments/pending", async (
            Guid? from, string? branch, string? version, Guid? solution, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var (target, source, refused) = await SourceAsync(environments, migrator, tenant, from, branch, version, solution, ct);
            if (source is null) return refused!;
            var pending = await migrator.PendingAsync(target, source, ct);
            return Results.Ok(pending.Select(p => new
            {
                migration = Row(p.Migration, null),
                changes = p.Changes.Select(r => View(r.Change, r)),
            }));
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .Cli("environments.pending", "What is ready to deploy into this environment from another, migration by migration.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/environments/pending/apply", async (
            ApplyRequest body, ITenantContext tenant, EnvironmentStore environments, CurrentUser me, IJobQueue jobs,
            JobLedger ledger, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var (target, source, refused) = await SourceAsync(environments, migrator, tenant, body.From, body.Branch, body.Version, body.Solution, ct);
            if (source is null) return refused!;
            var dedupe = await DedupeKeyAsync(EnvironmentJobKinds.Apply, migrator, target, body.UpTo, body.Resolutions, ct);
            var job = await EnqueueAsync(jobs, ledger, new JobSpec(
                EnvironmentJobKinds.Apply, target.TenantId,
                new EnvironmentApplyPayload(body.From ?? Guid.Empty, body.UpTo, body.Resolutions ?? [], me.UserId, me.IsSuperAdmin, body.Branch,
                    SolutionOf(target), Version: body.Version),
                "jobs.kinds.environmentApply.title",
                RequiredPermission: PlatformPermissions.EnvironmentsPromote,
                DedupeKey: dedupe,
                MaxAttempts: 1,
                LinkPath: SolutionLink(target, "history")) { EnvironmentId = target.Id }, ct);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .AuditExempt(JobAudits)
          .Cli("environments.deploy", "Deploys pending migrations from another environment into this one.", CliRisk.Dangerous, crossEnvironment: true);

        app.MapGet("/api/admin/environments/migrations/{migrationId:guid}/rollback", async (
            Guid migrationId, Guid? solution, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            try
            {
                var (row, changes) = await migrator.RollbackPlanAsync(await CurrentAsync(environments, migrator, tenant, solution, ct), migrationId, ct);
                return Results.Ok(new { migration = Row(row, null), changes = changes.Select(r => View(r.Change, r)) });
            }
            catch (EnvironmentMigrationException ex)
            {
                return Results.Conflict(new { error = ex.Key });
            }
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .Cli("environments.rollback-preview", "What rolling a migration back would change.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/environments/migrations/{migrationId:guid}/rollback", async (
            Guid migrationId, RollbackRequest body, ITenantContext tenant, CurrentUser me, IJobQueue jobs,
            JobLedger ledger, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var target = await CurrentAsync(environments, migrator, tenant, body.Solution, ct);
            var dedupe = await DedupeKeyAsync(EnvironmentJobKinds.Rollback, migrator, target, migrationId, body.Resolutions, ct);
            var job = await EnqueueAsync(jobs, ledger, new JobSpec(
                EnvironmentJobKinds.Rollback, tenant.TenantId!.Value,
                new EnvironmentRollbackPayload(migrationId, body.Resolutions ?? [], me.UserId, me.IsSuperAdmin, SolutionOf(target)),
                "jobs.kinds.environmentRollback.title",
                RequiredPermission: PlatformPermissions.EnvironmentsPromote,
                DedupeKey: dedupe,
                MaxAttempts: 1,
                LinkPath: SolutionLink(target, "history")) { EnvironmentId = tenant.EnvironmentId }, ct);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .AuditExempt(JobAudits)
          .Cli("environments.rollback", "Rolls a deployed migration back.", CliRisk.Dangerous, crossEnvironment: true);

        return app;
    }

    /// <summary>
    /// The request as one job, its duplicate (a double click) the same job -- but never one that
    /// failed or was canceled: asked again after a failure, nothing would run while the console
    /// said "queued". A new job then, carrying this request (its deployer, not the failed one's),
    /// under the key with the failed job's id added.
    /// </summary>
    internal static async Task<JobRef> EnqueueAsync(IJobQueue jobs, JobLedger ledger, JobSpec spec, CancellationToken ct)
    {
        var baseKey = spec.DedupeKey;
        while (true)
        {
            var job = await jobs.EnqueueAsync(spec, ct);
            if (!job.Existing) return job;
            var found = await ledger.FindAsync(job.Id, spec.TenantId, ct);
            if (found?.Status is not (JobStatus.Failed or JobStatus.Canceled)) return job;
            spec = spec with { DedupeKey = $"{baseKey}:{job.Id:N}" };
        }
    }

    /// <summary>
    /// The same request twice is one job; the same deployment again once the environment's history
    /// moved (rolled back, then deployed again), or with other resolutions (a retry after a
    /// conflict), is another.
    /// </summary>
    private static async Task<string> DedupeKeyAsync(
        string kind, EnvironmentMigrator migrator, TenantEnvironment target, Guid migrationId,
        Dictionary<string, string>? resolutions, CancellationToken ct)
    {
        var history = await migrator.HistoryAsync(target, ct);
        var state = string.Join(",", history.Select(m => $"{m.MigrationId:N}:{m.RolledBackAt?.UtcTicks}")) + "|"
                    + string.Join(",", (resolutions ?? []).OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}={r.Value}"));
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(state)))[..32];
        return $"{kind}:{target.Id:N}:{SolutionOf(target):N}:{migrationId:N}:{hash}";
    }

    /// <summary>The request's environment as <paramref name="solution"/> holds it (ADR 0045); the environment itself for main.</summary>
    internal static async Task<TenantEnvironment> CurrentAsync(
        EnvironmentStore environments, EnvironmentMigrator migrator, ITenantContext tenant, Guid? solution, CancellationToken ct) =>
        await migrator.SolutionViewAsync((await environments.CurrentAsync(tenant, ct))!, solution, ct);

    internal static Guid? SolutionOf(TenantEnvironment view) => view.Solution is { IsMain: false } s ? s.Id : null;

    /// <summary>The solution page a job's result links to (ADR 0045 part 2): main's is <c>/solutions/main</c>.</summary>
    internal static string SolutionLink(TenantEnvironment view, string tab) =>
        $"/solutions/{(SolutionOf(view) is { } id ? id.ToString() : "main")}?tab={tab}";

    private static string Hash(string name, IEnumerable<string>? only) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            name + "|" + string.Join(",", (only ?? []).Order(StringComparer.Ordinal)))))[..24];

    /// <summary>What the engine refuses (<see cref="EnvironmentMigrationException"/>) as a 409 naming it, as the console shows it.</summary>
    internal sealed class MigrationRefusals : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            try
            {
                return await next(context);
            }
            catch (EnvironmentMigrationException ex)
            {
                return Results.Conflict(new { error = ex.Key, detail = ex.Detail });
            }
        }
    }

    /// <summary>
    /// The request's environment, and the one deployments are asked from when it lists it as a
    /// source: the pipeline the tenant configured, not any environment a caller can name.
    /// </summary>
    private static async Task<(TenantEnvironment Target, TenantEnvironment? Source)> PairAsync(
        EnvironmentStore environments, EnvironmentMigrator migrator, ITenantContext tenant, Guid sourceId, Guid? solution, CancellationToken ct)
    {
        // A solution's own pipeline (ADR 0045): its sources here, and its view of the source.
        var target = await CurrentAsync(environments, migrator, tenant, solution, ct);
        var source = target.PromotesFrom.Contains(sourceId)
            ? await environments.GetAsync(target.TenantId, sourceId, ct)
            : null;
        // ADR 0048: only from its own lane, whose repository it shares.
        if (source is not null && source.Lane != target.Lane) source = null;
        return (target, source is null ? null : await migrator.SolutionViewAsync(source, solution, ct));
    }

    /// <summary>
    /// The source a deployment into the current environment takes from: another environment it
    /// promotes from, or (ADR 0044 GC4.3) a configuration branch it takes from, every commit checked.
    /// </summary>
    private static async Task<(TenantEnvironment Target, TenantEnvironment? Source, IResult? Refused)> SourceAsync(
        EnvironmentStore environments, EnvironmentMigrator migrator, ITenantContext tenant, Guid? from, string? branch, string? version, Guid? solution,
        CancellationToken ct)
    {
        if (branch is { Length: > 0 } || version is { Length: > 0 })
        {
            var target = await CurrentAsync(environments, migrator, tenant, solution, ct);
            try
            {
                return (target, version is { Length: > 0 }
                    ? await migrator.VersionSourceAsync(target, version, ct)
                    : await migrator.BranchSourceAsync(target, branch!, ct), null);
            }
            catch (EnvironmentMigrationException ex)
            {
                return (target, null, Results.Conflict(new { error = ex.Key, detail = ex.Detail }));
            }
        }
        var (t, source) = await PairAsync(environments, migrator, tenant, from ?? Guid.Empty, solution, ct);
        return (t, source, source is null ? RefusedSource : null);
    }

    private static readonly IResult RefusedSource =
        Results.BadRequest(new { error = "This environment does not receive deployments from that one." });

    private static object Row(EnvironmentMigration m, Dictionary<Guid, string>? names) => new
    {
        migrationId = m.MigrationId,
        name = m.Name,
        description = m.Description,
        origin = m.OriginEnvironmentId,
        originName = names?.GetValueOrDefault(m.OriginEnvironmentId),
        // Cut in the environment whose history this is: withdrawn there, never rolled back.
        cutHere = m.OriginEnvironmentId == m.EnvironmentId,
        authorEmail = m.AuthorEmail,
        // The commit in the configuration repository (ADR 0044); null before git.
        commit = m.CommitSha,
        createdAt = m.CreatedAt,
        appliedAt = m.AppliedAt,
        rolledBackAt = m.RolledBackAt,
        resolutions = JsonDocument.Parse(m.ResolutionsJson).RootElement,
        changes = EnvironmentMigrator.Changes(m).Select(c => View(c)),
    };

    internal static object View(ConfigChange c, ReviewedChange? reviewed = null) => new
    {
        id = c.Id,
        kind = c.Kind,
        key = c.Key,
        label = c.Label ?? c.Key,
        op = c.Op,
        previousKey = c.PreviousKey,
        before = c.Before,
        after = c.After,
        current = reviewed?.Current,
        outcome = reviewed?.Outcome.ToString().ToLowerInvariant(),
        merged = reviewed?.Outcome is ChangeOutcome.Merge or ChangeOutcome.Conflict ? reviewed.Value : null,
        conflicts = reviewed?.Conflicts.Select(c => new { path = c.Path, ours = c.Ours, theirs = c.Theirs }),
        notice = reviewed?.Notice,
    };

    internal const string JobAudits = "Only queues the job, which records what it did (a commit, a deployment, a rollback, "
                                    + "a solution's change) once it runs.";

    /// <param name="Changes">The unpublished changes to cut, by id; all of them when absent.</param>
    private sealed record CutRequest(string? Name, string? Description, List<string>? Changes, Guid? Solution = null);
    /// <param name="From">The environment it comes from; or <paramref name="Branch"/>, a configuration branch (GC4.3).</param>
    /// <param name="Version">ADR 0045 part 2: or a version of the solution.</param>
    private sealed record ApplyRequest(Guid? From, Guid UpTo, Dictionary<string, string>? Resolutions, string? Branch = null, Guid? Solution = null,
        string? Version = null);
    private sealed record RollbackRequest(Dictionary<string, string>? Resolutions, Guid? Solution = null);
}
