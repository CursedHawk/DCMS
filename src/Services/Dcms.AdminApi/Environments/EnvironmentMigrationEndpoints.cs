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
    public static IEndpointRouteBuilder MapEnvironmentMigrationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/environments/changes", async (
            ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var changes = await migrator.UnpublishedAsync((await environments.CurrentAsync(tenant, ct))!, ct);
            return Results.Ok(changes.Select(c => View(c)));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("environments.changes", "What changed in this environment since its last migration was cut.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/environments/migrations", async (
            CutRequest body, ITenantContext tenant, EnvironmentStore environments, CurrentUser me, EnvironmentMigrator migrator,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            var name = body.Name?.Trim() ?? "";
            if (name.Length is 0 or > 200) return Results.BadRequest(new { error = "Name the migration (at most 200 characters)." });
            if (body.Changes is { Count: > 500 }) return Results.BadRequest(new { error = "Choose at most 500 changes." });
            var migration = await migrator.CutAsync((await environments.CurrentAsync(tenant, ct))!, name, body.Description?.Trim(), me.UserId, me.Email, ct,
                body.Changes?.ToHashSet(StringComparer.Ordinal));
            if (migration is null)
            {
                audit.Discard(audit.Declared!);
                return Results.Conflict(new { error = "Nothing has changed since the last migration." });
            }
            audit.Declared?.For("environment_migration", migration.MigrationId, migration.Name)
                .With("changes", EnvironmentMigrator.Changes(migration).Count);
            return Results.Created($"/api/admin/environments/migrations/{migration.MigrationId}", Row(migration, null));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .WithAudit(AuditActions.EnvironmentMigrationCreated, "environment_migration")
          .Cli("environments.cut-migration", "Cuts a migration from this environment's changes, ready to deploy elsewhere.", CliRisk.Safe, crossEnvironment: true);

        app.MapPost("/api/admin/environments/migrations/{migrationId:guid}/withdraw", async (
            Guid migrationId, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            try
            {
                await migrator.WithdrawAsync((await environments.CurrentAsync(tenant, ct))!, migrationId, ct);
            }
            catch (EnvironmentMigrationException ex)
            {
                audit.Discard(audit.Declared!);
                return Results.Conflict(new { error = ex.Key });
            }
            audit.Declared?.For("environment_migration", migrationId, null);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .WithAudit(AuditActions.EnvironmentMigrationWithdrawn, "environment_migration")
          .Cli("environments.withdraw-migration", "Takes back the last migration cut here, before anyone deploys it: its changes are uncut again, nothing else changes.", CliRisk.Safe, crossEnvironment: true);

        app.MapGet("/api/admin/environments/migrations", async (
            ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, EnvironmentMigrator migrator,
            EnvironmentStore environments, CancellationToken ct) =>
        {
            // Whoever cuts migrations here or deploys into here, like the screens around it.
            var held = me.IsSuperAdmin ? null : await permissions.GetPermissionsAsync(tenant.TenantId!.Value, me.RequireUserId(), ct);
            if (held is not null && !held.Contains(PlatformPermissions.EnvironmentsManage) && !held.Contains(PlatformPermissions.EnvironmentsPromote))
            {
                return Results.Forbid();
            }
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var history = await migrator.HistoryAsync(current, ct);
            var names = (await environments.ListAsync(current.TenantId, ct)).ToDictionary(e => e.Id, e => e.Name);
            return Results.Ok(history.Select(m => Row(m, names)));
        }).RequireAuthorization()
          .Cli("environments.migrations", "The migrations cut here or deployed here.", CliRisk.Read, crossEnvironment: true);

        // What the source has that this environment has not, change by change, against what
        // this environment holds now. Nothing is applied by reading it.
        app.MapGet("/api/admin/environments/pending", async (
            Guid? from, string? branch, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var (target, source, refused) = await SourceAsync(environments, migrator, tenant, from, branch, ct);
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
            var (target, source, refused) = await SourceAsync(environments, migrator, tenant, body.From, body.Branch, ct);
            if (source is null) return refused!;
            var dedupe = await DedupeKeyAsync(EnvironmentJobKinds.Apply, migrator, target, body.UpTo, body.Resolutions, ct);
            var job = await EnqueueAsync(jobs, ledger, new JobSpec(
                EnvironmentJobKinds.Apply, target.TenantId,
                new EnvironmentApplyPayload(body.From ?? Guid.Empty, body.UpTo, body.Resolutions ?? [], me.UserId, me.IsSuperAdmin, body.Branch),
                "jobs.kinds.environmentApply.title",
                RequiredPermission: PlatformPermissions.EnvironmentsPromote,
                DedupeKey: dedupe,
                MaxAttempts: 1,
                LinkPath: "/deployments") { EnvironmentId = target.Id }, ct);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .AuditExempt(JobAudits)
          .Cli("environments.deploy", "Deploys pending migrations from another environment into this one.", CliRisk.Dangerous, crossEnvironment: true);

        app.MapGet("/api/admin/environments/migrations/{migrationId:guid}/rollback", async (
            Guid migrationId, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            try
            {
                var (row, changes) = await migrator.RollbackPlanAsync((await environments.CurrentAsync(tenant, ct))!, migrationId, ct);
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
            var dedupe = await DedupeKeyAsync(EnvironmentJobKinds.Rollback, migrator, (await environments.CurrentAsync(tenant, ct))!,
                migrationId, body.Resolutions, ct);
            var job = await EnqueueAsync(jobs, ledger, new JobSpec(
                EnvironmentJobKinds.Rollback, tenant.TenantId!.Value,
                new EnvironmentRollbackPayload(migrationId, body.Resolutions ?? [], me.UserId, me.IsSuperAdmin),
                "jobs.kinds.environmentRollback.title",
                RequiredPermission: PlatformPermissions.EnvironmentsPromote,
                DedupeKey: dedupe,
                MaxAttempts: 1,
                LinkPath: "/deployments") { EnvironmentId = tenant.EnvironmentId }, ct);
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
    private static async Task<JobRef> EnqueueAsync(IJobQueue jobs, JobLedger ledger, JobSpec spec, CancellationToken ct)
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
        return $"{kind}:{target.Id:N}:{migrationId:N}:{hash}";
    }

    /// <summary>
    /// The request's environment, and the one deployments are asked from when it lists it as a
    /// source: the pipeline the tenant configured, not any environment a caller can name.
    /// </summary>
    private static async Task<(TenantEnvironment Target, TenantEnvironment? Source)> PairAsync(
        EnvironmentStore environments, ITenantContext tenant, Guid sourceId, CancellationToken ct)
    {
        var target = (await environments.CurrentAsync(tenant, ct))!;
        var source = target.PromotesFrom.Contains(sourceId)
            ? await environments.GetAsync(target.TenantId, sourceId, ct)
            : null;
        return (target, source);
    }

    /// <summary>
    /// The source a deployment into the current environment takes from: another environment it
    /// promotes from, or (ADR 0044 GC4.3) a configuration branch it takes from, every commit checked.
    /// </summary>
    private static async Task<(TenantEnvironment Target, TenantEnvironment? Source, IResult? Refused)> SourceAsync(
        EnvironmentStore environments, EnvironmentMigrator migrator, ITenantContext tenant, Guid? from, string? branch, CancellationToken ct)
    {
        if (branch is { Length: > 0 })
        {
            var target = (await environments.CurrentAsync(tenant, ct))!;
            try
            {
                return (target, await migrator.BranchSourceAsync(target, branch, ct), null);
            }
            catch (EnvironmentMigrationException ex)
            {
                return (target, null, Results.Conflict(new { error = ex.Key, detail = ex.Detail }));
            }
        }
        var (t, source) = await PairAsync(environments, tenant, from ?? Guid.Empty, ct);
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

    private static object View(ConfigChange c, ReviewedChange? reviewed = null) => new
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

    private const string JobAudits = "Only queues the job, which records what it applied or rolled back "
                                   + "(environment.migration.applied / rolled_back) with the resolutions once it runs.";

    /// <param name="Changes">The unpublished changes to cut, by id; all of them when absent.</param>
    private sealed record CutRequest(string? Name, string? Description, List<string>? Changes);
    /// <param name="From">The environment it comes from; or <paramref name="Branch"/>, a configuration branch (GC4.3).</param>
    private sealed record ApplyRequest(Guid? From, Guid UpTo, Dictionary<string, string>? Resolutions, string? Branch = null);
    private sealed record RollbackRequest(Dictionary<string, string>? Resolutions);
}
