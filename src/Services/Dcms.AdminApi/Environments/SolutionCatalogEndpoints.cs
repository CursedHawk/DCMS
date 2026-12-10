using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// The platform's solution catalogue (ADR 0045 S6): the console publishes packages to it, and
/// every workspace installs and upgrades from it, as it imports a package file.
/// </summary>
public static class SolutionCatalogEndpoints
{
    private const string Why = "the platform console owns the solution catalogue; its API holds dcms.console and has already "
                               + "checked the operator holds platform:tenants:write.";
    private const string NotCli = "A platform operator route, for the platform console: not a workspace operation.";

    public static IEndpointRouteBuilder MapSolutionCatalogEndpoints(this IEndpointRouteBuilder routes)
    {
        var app = routes.MapGroup("").AddEndpointFilter<EnvironmentMigrationEndpoints.MigrationRefusals>();

        // ---- The console's side ----

        app.MapGet("/api/admin/platform/solutions", async (ConsoleCaller console, SolutionCatalog catalog, CancellationToken ct) =>
            console.Allowed ? Results.Ok(await catalog.ListAsync(ct)) : Results.Forbid())
          .RequireAuthorization().AllowConsoleService(Why).NotForCli(NotCli);

        app.MapPost("/api/admin/platform/solutions", async (
            HttpRequest request, ConsoleCaller console, SolutionCatalog catalog, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (await SolutionEndpoints.UploadAsync(request, ct) is not { } upload) return Results.BadRequest(new { error = "Upload the package as the multipart file 'file'." });
            await using var stream = upload.OpenReadStream();
            var entry = await catalog.PublishAsync(stream, ct);
            audit.Declared?.Platform().For("solution", entry.Id, entry.UniqueName).With("version", entry.Version);
            return Results.Ok(entry);
        }).RequireAuthorization().DisableAntiforgery()
          .WithAudit(AuditActions.PlatformSolutionPublished, "solution")
          .AllowConsoleService(Why).NotForCli(NotCli);

        app.MapDelete("/api/admin/platform/solutions", async (
            string name, string version, ConsoleCaller console, SolutionCatalog catalog, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (!await catalog.DeleteAsync(name, version, ct)) return Results.NotFound();
            audit.Declared?.Platform().For("solution", null, name).With("version", version);
            return Results.NoContent();
        }).RequireAuthorization()
          .WithAudit(AuditActions.PlatformSolutionWithdrawn, "solution")
          .AllowConsoleService(Why).NotForCli(NotCli);

        // Part 2: a workspace's kept versions, and publishing one of them (a job) -- no download and upload in between.
        app.MapGet("/api/admin/platform/tenants/{tenantId:guid}/solution-versions", async (
            Guid tenantId, ConsoleCaller console, TenancyDbContext db, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            using var rls = RlsScope.Tenant(tenantId);
            var solutions = await db.Solutions.IgnoreTenantFilter().AsNoTracking().Where(s => s.TenantId == tenantId)
                .ToDictionaryAsync(s => s.Id, s => new { s.UniqueName, s.DisplayName }, ct);
            var versions = await db.SolutionVersions.IgnoreTenantFilter().AsNoTracking()
                .Where(v => v.TenantId == tenantId && v.PackageKey != null).OrderByDescending(v => v.CreatedAt).Take(500).ToListAsync(ct);
            return Results.Ok(versions.Where(v => solutions.ContainsKey(v.SolutionId)).Select(v => new
            {
                solutionId = v.SolutionId,
                uniqueName = solutions[v.SolutionId].UniqueName,
                displayName = solutions[v.SolutionId].DisplayName,
                version = v.Version,
                notes = v.Notes,
                source = v.Source,
                createdAt = v.CreatedAt,
            }));
        }).RequireAuthorization().AllowConsoleService(Why).NotForCli(NotCli);

        app.MapPost("/api/admin/platform/solutions/from-workspace", async (
            FromWorkspaceRequest body, ConsoleCaller console, TenancyDbContext db, IJobQueue jobs, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (SolutionPackages.ParseVersion(body.Version)?.ToString() is not { } version) return Results.BadRequest(new { error = "Name a version, such as 1.0." });
            string? name;
            using (RlsScope.Tenant(body.TenantId))
            {
                name = await db.SolutionVersions.IgnoreTenantFilter().AsNoTracking()
                    .Where(v => v.TenantId == body.TenantId && v.SolutionId == body.Solution && v.Version == version && v.PackageKey != null)
                    .Join(db.Solutions.IgnoreTenantFilter(), v => v.SolutionId, s => s.Id, (v, s) => s.UniqueName).FirstOrDefaultAsync(ct);
            }
            if (name is null) return Results.NotFound(new { error = "environments.errors.packageGone" });
            var job = await jobs.EnqueueAsync(new JobSpec(
                SolutionJobKinds.CatalogPublish, null, new SolutionCatalogPublishPayload(body.TenantId, body.Solution, version),
                "jobs.kinds.solutionsCatalogPublish.title", new { name, version }, MaxAttempts: 1,
                DedupeKey: $"solutions.catalog-publish:{body.TenantId:N}:{body.Solution:N}:{version}"), ct);
            return Results.Accepted($"/api/admin/platform/jobs/{job.Id}", new { jobId = job.Id });
        }).RequireAuthorization()
          .AuditExempt("The job records platform.solution.published when it has published.")
          .AllowConsoleService(Why).NotForCli(NotCli);

        // ---- A workspace's side ----

        // What the catalogue offers, each with the version installed in this environment.
        app.MapGet("/api/admin/solutions/catalog", async (
            ITenantContext tenant, EnvironmentStore environments, SolutionCatalog catalog, TenancyDbContext db, CancellationToken ct) =>
        {
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var entries = await catalog.ListAsync(ct);
            Dictionary<Guid, string?> installed;
            using (current.Scope())
            {
                var solutions = await db.Solutions.IgnoreTenantFilter().AsNoTracking().Where(s => s.TenantId == current.TenantId)
                    .Select(s => new { s.Id, Package = s.OriginId ?? s.Id }).ToListAsync(ct);
                var here = await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking().Where(s => s.EnvironmentId == current.Id)
                    .ToDictionaryAsync(s => s.SolutionId, s => s.Version, ct);
                installed = solutions.Where(s => here.ContainsKey(s.Id)).ToDictionary(s => s.Package, s => here[s.Id]);
            }
            return Results.Ok(entries.GroupBy(e => e.UniqueName).Select(g => new
            {
                latest = g.First(),
                versions = g.Select(e => e.Version),
                installed = installed.TryGetValue(g.First().Id, out var v) ? v ?? "" : null,
            }));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("solutions.catalog", "The platform's solution catalogue, with the version installed in this environment.", CliRisk.Read, crossEnvironment: true);

        return routes;
    }

    private sealed record FromWorkspaceRequest(Guid TenantId, Guid Solution, string Version);

    private const string ProductionGate = "environments:manage in the production environment, checked in the handler (EnvironmentEndpoints.CanManageAsync).";
}
