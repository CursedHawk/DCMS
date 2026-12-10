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

        app.MapPost("/api/admin/solutions/catalog/plan", async (
            CatalogRequest body, ITenantContext tenant, EnvironmentStore environments, SolutionCatalog catalog, SolutionPackages packages,
            CurrentUser me, IPermissionResolver permissions, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await SolutionEndpoints.TargetAsync(environments, tenant, body.Environment, ct) is not { } target) return Results.NotFound();
            await using var file = await catalog.OpenAsync(body.Name ?? "", body.Version ?? "", ct);
            if (file is null) return Results.NotFound();
            await using var package = await packages.OpenAsync(file, ct);
            return Results.Ok(await packages.PlanAsync(target, package, ct));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .AuditExempt("Changes nothing: reads the catalogue's package against the environment.")
          .Cli("solutions.catalog-plan", "What installing a catalogue solution into an environment would do, and what stops it.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/solutions/catalog/import", async (
            CatalogRequest body, ITenantContext tenant, EnvironmentStore environments, SolutionCatalog catalog, SolutionPackages packages,
            CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, JobLedger ledger, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await SolutionEndpoints.TargetAsync(environments, tenant, body.Environment, ct) is not { } target) return Results.NotFound();
            if (!await SolutionEndpoints.CanPromoteInAsync(target, me, permissions, ct)) return Results.Forbid();
            await using var file = await catalog.OpenAsync(body.Name ?? "", body.Version ?? "", ct);
            if (file is null) return Results.NotFound();
            await using var package = await packages.OpenAsync(file, ct);
            var deployment = await packages.ImportAsync(target, package, body.Choices ?? new(), new EnvironmentApplier(me.UserId, me.IsSuperAdmin), ct);
            var job = await SolutionEndpoints.EnqueueAsync(jobs, ledger, me, deployment, $"solutions.import:{deployment.Target.Solution!.Id:N}:{deployment.Version}", ct);
            audit.Declared?.For("solution", deployment.Target.Solution.Id, package.Manifest.UniqueName)
                .With("version", package.Manifest.Version).With("environment", target.Name).With("catalog", true);
            return Results.Accepted(value: new { jobId = job.Id, solutionId = deployment.Target.Solution.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote).PermissionExempt(ProductionGate)
          .WithAudit(AuditActions.SolutionInstalledFromCatalog, "solution")
          .Cli("solutions.catalog-import", "Installs or upgrades a catalogue solution in an environment, as a deployment.", CliRisk.Dangerous, crossEnvironment: true);

        return routes;
    }

    private const string ProductionGate = "environments:manage in the production environment, checked in the handler (EnvironmentEndpoints.CanManageAsync).";

    private sealed record CatalogRequest(string? Name, string? Version, Guid? Environment, SolutionPackages.ImportChoices? Choices);
}
