using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Solutions (ADR 0045): the workspace's solutions and where each is installed, making one,
/// installing it here, the solution new items here join, what it owns here, moving an item into
/// it, and its pipeline here. Its changes, history and deployments are the deployment routes with
/// <c>solution</c> (<see cref="EnvironmentMigrationEndpoints"/>).
/// </summary>
public static class SolutionEndpoints
{
    public static IEndpointRouteBuilder MapSolutionEndpoints(this IEndpointRouteBuilder routes)
    {
        var app = routes.MapGroup("").AddEndpointFilter<EnvironmentMigrationEndpoints.MigrationRefusals>();

        app.MapGet("/api/admin/solutions", async (
            ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, EnvironmentStore environments,
            TenancyDbContext db, CancellationToken ct) =>
        {
            var held = me.IsSuperAdmin ? null : await permissions.GetPermissionsAsync(tenant.TenantId!.Value, me.RequireUserId(), ct);
            if (held is not null && !held.Contains(PlatformPermissions.EnvironmentsManage) && !held.Contains(PlatformPermissions.EnvironmentsPromote))
            {
                return Results.Forbid();
            }
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var all = await environments.ListAsync(current.TenantId, ct);
            List<Solution> solutions;
            string? configRepo;
            using (RlsScope.Tenant(current.TenantId))
            {
                solutions = await db.Solutions.IgnoreTenantFilter().AsNoTracking().Where(s => s.TenantId == current.TenantId)
                    .OrderBy(s => s.UniqueName).ToListAsync(ct);
                configRepo = await db.Tenants.AsNoTracking().Where(t => t.Id == current.TenantId.ToString()).Select(t => t.ConfigRepoFullName).FirstOrDefaultAsync(ct);
            }
            // Row security shows each environment only its own installs: asked in each one's scope.
            var installs = new List<SolutionEnvironment>();
            foreach (var environment in all)
            {
                using var rls = environment.Scope();
                installs.AddRange(await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking().Where(s => s.EnvironmentId == environment.Id).ToListAsync(ct));
            }
            var main = Solution.Main(current.TenantId, configRepo);
            return Results.Ok(new
            {
                preferred = current.PreferredSolutionId,
                solutions = new[] { View(main, all.Where(e => e.HeadCommit is not null).Select(e => Install(e.Id, e, null, false)), current.Id) }
                    .Concat(solutions.Select(s => View(s, installs.Where(i => i.SolutionId == s.Id).Select(i => Install(i.EnvironmentId, i, i.Version, i.Managed)), current.Id))),
            });
        }).RequireAuthorization()
          .Cli("solutions.list", "The workspace's solutions (main first) and the environments each is installed in.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/solutions", async (
            CreateRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CurrentUser me,
            IPermissionResolver permissions, IAuditRecorder audit, CancellationToken ct) =>
        {
            // A workspace's solutions and pipelines are the workspace's: managed from production, as environments are.
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            var name = body.UniqueName?.Trim().ToLowerInvariant() ?? "";
            var solution = await migrator.CreateSolutionAsync((await environments.CurrentAsync(tenant, ct))!, name,
                body.DisplayName?.Trim() ?? "", body.Description?.Trim() is { Length: > 0 } d ? d : null, ct);
            audit.Declared?.For("solution", solution.Id, solution.UniqueName).With("repository", solution.RepoFullName);
            return Results.Created($"/api/admin/solutions/{solution.Id}", new { id = solution.Id, uniqueName = solution.UniqueName, repository = solution.RepoFullName });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .WithAudit(AuditActions.SolutionCreated, "solution")
          .Cli("solutions.create", "Makes a solution, with its own repository, and installs it in this environment.", CliRisk.Safe, crossEnvironment: true);

        app.MapPost("/api/admin/solutions/{id:guid}/install", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, TenancyDbContext db,
            CurrentUser me, IPermissionResolver permissions, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            var current = (await environments.CurrentAsync(tenant, ct))!;
            Solution? solution;
            using (RlsScope.Tenant(current.TenantId))
            {
                solution = await db.Solutions.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == current.TenantId && s.Id == id, ct);
            }
            if (solution is null) return Results.NotFound();
            await migrator.InstallAsync(solution, current, ct);
            audit.Declared?.For("solution", solution.Id, solution.UniqueName).With("environment", current.Name);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .WithAudit(AuditActions.SolutionInstalled, "solution")
          .Cli("solutions.install", "Installs a solution in this environment, empty, ready to take deployments along its pipeline.", CliRisk.Safe, crossEnvironment: true);

        app.MapPut("/api/admin/solutions/preferred", async (
            PreferredRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            var current = (await environments.CurrentAsync(tenant, ct))!;
            await migrator.SetPreferredSolutionAsync(current, body.Solution, ct);
            environments.Evict(current.TenantId);
            audit.Declared?.For("environment", current.Id, current.Name).With("solution", body.Solution);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .WithAudit(AuditActions.SolutionPreferred, "environment")
          .Cli("solutions.prefer", "Sets the solution items made in this environment join (none: main).", CliRisk.Safe, crossEnvironment: true);

        app.MapGet("/api/admin/solutions/{id:guid}/items", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var view = await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, id, ct);
            var items = await migrator.OwnedItemsAsync(view, ct);
            return Results.Ok(items.SelectMany(k => k.Value.Values.Select(i => new { id = $"{k.Key}/{i.Key}", kind = k.Key, key = i.Key, label = i.Label ?? i.Key })));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("solutions.items", "What a solution owns in this environment.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/solutions/{id:guid}/items", async (
            Guid id, MoveRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CurrentUser me,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Kind) || string.IsNullOrWhiteSpace(body.Key)) return Results.BadRequest(new { error = "Name the item: kind and key." });
            var current = (await environments.CurrentAsync(tenant, ct))!;
            await migrator.MoveAsync(current, body.Kind, body.Key, id, me.Email, ct);
            audit.Declared?.For("solution", id, null).With("item", $"{body.Kind}/{body.Key}").With("environment", current.Name);
            return Results.NoContent();
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .WithAudit(AuditActions.SolutionItemMoved, "solution")
          .Cli("solutions.move-item", "Moves an item into a solution here: a commit in the repository it leaves and the one it joins.", CliRisk.Safe, crossEnvironment: true);

        app.MapPatch("/api/admin/solutions/{id:guid}/pipeline", async (
            Guid id, PipelineRequest body, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db,
            CurrentUser me, IPermissionResolver permissions, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            var current = (await environments.CurrentAsync(tenant, ct))!;
            if (id == current.TenantId) return Results.BadRequest(new { error = "Main's pipeline is the environment's own: change it on the environment." });
            using var rls = current.Scope();
            var install = await db.SolutionEnvironments.IgnoreTenantFilter().FirstOrDefaultAsync(s => s.EnvironmentId == current.Id && s.SolutionId == id, ct);
            if (install is null) return Results.NotFound();
            if (body.PromotesFrom is { } sources)
            {
                var ids = (await environments.ListAsync(current.TenantId, ct)).Select(e => e.Id).ToHashSet();
                if (sources.Any(s => s == current.Id || !ids.Contains(s)))
                {
                    return Results.BadRequest(new { error = "An environment can only be deployed into from another environment of this workspace." });
                }
                install.PromotesFrom = sources.Distinct().ToList();
            }
            if (body.BranchSources is { } branches) install.BranchSources = branches.Trim() is { Length: > 0 } b ? b : null;
            if (body.AutoDeployFrom is { } auto) install.AutoDeployFrom = auto.Trim() is { Length: > 0 } a ? a : null;
            if (body.RequiredApprovals is { } approvals)
            {
                if (approvals is < 0 or > 10) return Results.BadRequest(new { error = "Between 0 and 10 approvals." });
                install.RequiredApprovals = approvals;
            }
            await db.SaveChangesAsync(ct);
            audit.Declared?.For("solution", id, null)
                .With("environment", current.Name)
                .With("promotes_from", install.PromotesFrom)
                .With("branch_sources", install.BranchSources)
                .With("auto_deploy_from", install.AutoDeployFrom)
                .With("required_approvals", install.RequiredApprovals);
            return Results.Ok(Install(current.Id, install, install.Version, install.Managed));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .WithAudit(AuditActions.SolutionPipelineChanged, "solution")
          .Cli("solutions.pipeline", "Changes which environments a solution deploys into this one from.", CliRisk.Safe, crossEnvironment: true);

        // ADR 0045 S5: publishers, whose prefix starts what their solutions add.
        app.MapGet("/api/admin/publishers", async (ITenantContext tenant, TenancyDbContext db, CancellationToken ct) =>
        {
            var tenantId = tenant.TenantId!.Value;
            using var rls = RlsScope.Tenant(tenantId);
            return Results.Ok(await db.Publishers.IgnoreTenantFilter().AsNoTracking().Where(p => p.TenantId == tenantId).OrderBy(p => p.UniqueName)
                .Select(p => new { id = p.Id, uniqueName = p.UniqueName, displayName = p.DisplayName, prefix = p.Prefix }).ToListAsync(ct));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("solutions.publishers", "The workspace's publishers and the prefix each starts its solutions' new items with.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/publishers", async (
            PublisherRequest body, ITenantContext tenant, TenancyDbContext db, CurrentUser me, IPermissionResolver permissions,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            var tenantId = tenant.TenantId!.Value;
            if (!await EnvironmentEndpoints.CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var (name, prefix) = (body.UniqueName?.Trim().ToLowerInvariant() ?? "", body.Prefix?.Trim().ToLowerInvariant() ?? "");
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z][a-z0-9-]{1,62}$") || !SolutionPrefix.IsPrefix(prefix))
            {
                return Results.BadRequest(new { error = "A publisher's name is lowercase letters, digits and dashes; its prefix 2–8 lowercase letters and digits, starting with a letter." });
            }
            using var rls = RlsScope.Tenant(tenantId);
            if (await db.Publishers.IgnoreTenantFilter().AnyAsync(p => p.TenantId == tenantId && p.UniqueName == name, ct))
            {
                return Results.Conflict(new { error = $"The workspace already has a publisher named {name}." });
            }
            var publisher = new Publisher
            {
                Id = Guid.CreateVersion7(), TenantId = tenantId, UniqueName = name, Prefix = prefix,
                DisplayName = body.DisplayName?.Trim() is { Length: > 0 } d ? d[..Math.Min(d.Length, 200)] : name,
            };
            db.Publishers.Add(publisher);
            await db.SaveChangesAsync(ct);
            audit.Declared?.For("publisher", publisher.Id, name).With("prefix", prefix);
            return Results.Created($"/api/admin/publishers/{publisher.Id}", new { id = publisher.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .WithAudit(AuditActions.PublisherCreated, "publisher")
          .Cli("solutions.create-publisher", "Makes a publisher, whose prefix starts the keys its solutions add.", CliRisk.Safe, crossEnvironment: true);

        app.MapPut("/api/admin/solutions/{id:guid}/publisher", async (
            Guid id, SolutionPublisherRequest body, ITenantContext tenant, TenancyDbContext db, CurrentUser me, IPermissionResolver permissions,
            EnvironmentStore environments, IAuditRecorder audit, CancellationToken ct) =>
        {
            var tenantId = tenant.TenantId!.Value;
            if (!await EnvironmentEndpoints.CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            using var rls = RlsScope.Tenant(tenantId);
            var solution = await db.Solutions.IgnoreTenantFilter().FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == id, ct);
            if (solution is null) return Results.NotFound();
            if (body.PublisherId is { } pid && !await db.Publishers.IgnoreTenantFilter().AnyAsync(p => p.TenantId == tenantId && p.Id == pid, ct))
            {
                return Results.BadRequest(new { error = "No such publisher here." });
            }
            solution.PublisherId = body.PublisherId;
            await db.SaveChangesAsync(ct);
            environments.Evict(tenantId);
            audit.Declared?.For("solution", id, solution.UniqueName).With("publisher", body.PublisherId);
            return Results.Ok();
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .WithAudit(AuditActions.SolutionPublisherChanged, "solution")
          .Cli("solutions.set-publisher", "Names the publisher of a solution (null for none): what it adds from then on starts with its prefix.", CliRisk.Safe, crossEnvironment: true);

        // ADR 0045 S4: packages. A solution as an environment holds it, at a version, as a file.
        app.MapPost("/api/admin/solutions/{id:guid}/package", async (
            Guid id, PackageRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            SolutionPackages packages, CurrentUser me, IPermissionResolver permissions, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            var view = await migrator.SolutionViewAsync((await environments.CurrentAsync(tenant, ct))!, id, ct);
            var path = await packages.ExportAsync(view, body.Version?.Trim() ?? "", ct);
            audit.Declared?.For("solution", id, view.Solution!.UniqueName).With("version", body.Version).With("environment", view.Name);
            return Results.File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 81920, FileOptions.DeleteOnClose),
                "application/zip", $"{view.Solution!.UniqueName}-{body.Version?.Trim()}.dcms.zip");
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .WithAudit(AuditActions.SolutionPackaged, "solution")
          .Cli("solutions.package", "Packages a solution as this environment holds it, at a version higher than any before (tagged v{version}); save it with --out.", CliRisk.Safe, crossEnvironment: true);

        // What importing a package would do, and what stops it; nothing changes.
        app.MapPost("/api/admin/solutions/import/plan", async (
            Guid? environment, HttpRequest request, ITenantContext tenant, EnvironmentStore environments, SolutionPackages packages,
            CurrentUser me, IPermissionResolver permissions, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await TargetAsync(environments, tenant, environment, ct) is not { } target) return Results.NotFound();
            if (await UploadAsync(request, ct) is not { } upload) return Results.BadRequest(new { error = "Upload the package as the multipart file 'file'." });
            await using var package = await packages.OpenAsync(upload.OpenReadStream(), ct);
            return Results.Ok(await packages.PlanAsync(target, package, ct));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate).DisableAntiforgery()
          .AuditExempt("Changes nothing: reads the upload against the environment.")
          .Cli("solutions.import-plan", "What importing a solution package (multipart 'file') into an environment would do, and what stops it.", CliRisk.Read,
              crossEnvironment: true, files: ["file"]);

        app.MapPost("/api/admin/solutions/import", async (
            Guid? environment, HttpRequest request, ITenantContext tenant, EnvironmentStore environments, SolutionPackages packages,
            CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, JobLedger ledger, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await TargetAsync(environments, tenant, environment, ct) is not { } target) return Results.NotFound();
            if (!await CanPromoteInAsync(target, me, permissions, ct)) return Results.Forbid();
            if (await UploadAsync(request, ct) is not { } upload) return Results.BadRequest(new { error = "Upload the package as the multipart file 'file'." });
            SolutionPackages.ImportChoices choices;
            try
            {
                choices = request.Form["choices"] is [{ Length: > 0 } json]
                    ? System.Text.Json.JsonSerializer.Deserialize<SolutionPackages.ImportChoices>(json, System.Text.Json.JsonSerializerOptions.Web) ?? new()
                    : new();
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest(new { error = "'choices' is not valid JSON." });
            }
            await using var package = await packages.OpenAsync(upload.OpenReadStream(), ct);
            var deployment = await packages.ImportAsync(target, package, choices, new EnvironmentApplier(me.UserId, me.IsSuperAdmin), ct);
            var job = await EnqueueAsync(jobs, ledger, me, deployment, $"solutions.import:{deployment.Target.Solution!.Id:N}:{deployment.Version}", ct);
            audit.Declared?.For("solution", deployment.Target.Solution.Id, package.Manifest.UniqueName)
                .With("version", package.Manifest.Version).With("environment", target.Name).With("managed", choices.Managed);
            return Results.Accepted(value: new { jobId = job.Id, solutionId = deployment.Target.Solution.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote).PermissionExempt(ProductionGate).DisableAntiforgery()
          .WithAudit(AuditActions.SolutionImported, "solution")
          .Cli("solutions.import", "Imports or upgrades a solution package (multipart 'file', with form field 'choices' as JSON) into an environment, as a deployment.", CliRisk.Dangerous,
              crossEnvironment: true, files: ["file"]);

        app.MapGet("/api/admin/solutions/{id:guid}/uninstall", async (
            Guid id, Guid? environment, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            SolutionPackages packages, CancellationToken ct) =>
        {
            if (await TargetAsync(environments, tenant, environment, ct) is not { } target) return Results.NotFound();
            var (removed, blockers) = await packages.UninstallPlanAsync(await migrator.SolutionViewAsync(target, id, ct), ct);
            return Results.Ok(new { removed, blockers });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("solutions.uninstall-plan", "What uninstalling a solution from an environment would remove, and what stops it.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/solutions/{id:guid}/uninstall", async (
            Guid id, UninstallRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            SolutionPackages packages, CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, JobLedger ledger,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await TargetAsync(environments, tenant, body.Environment, ct) is not { } target) return Results.NotFound();
            if (!await CanPromoteInAsync(target, me, permissions, ct)) return Results.Forbid();
            var deployment = await packages.UninstallAsync(await migrator.SolutionViewAsync(target, id, ct), body.ConfirmRemovals, ct);
            var job = await EnqueueAsync(jobs, ledger, me, deployment, $"solutions.uninstall:{id:N}:{target.Id:N}", ct);
            audit.Declared?.For("solution", id, deployment.Target.Solution!.UniqueName).With("environment", target.Name);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote).PermissionExempt(ProductionGate)
          .WithAudit(AuditActions.SolutionUninstalled, "solution")
          .Cli("solutions.uninstall", "Removes a solution and everything it holds from an environment, as a deployment.", CliRisk.Dangerous, crossEnvironment: true);

        return routes;
    }

    private static object View(Solution s, IEnumerable<InstallView> installs, Guid here)
    {
        var list = installs.ToList();
        return new
        {
            id = s.Id,
            uniqueName = s.UniqueName,
            displayName = s.DisplayName,
            description = s.Description,
            repository = s.RepoFullName,
            isMain = s.IsMain,
            publisherId = s.PublisherId,
            installedHere = list.Any(i => i.EnvironmentId == here),
            installs = list,
        };
    }

    private sealed record InstallView(Guid EnvironmentId, string? Branch, string? HeadCommit, List<Guid> PromotesFrom, int RequiredApprovals,
        string? BranchSources, string? AutoDeployFrom, string? Version, bool Managed);

    private static InstallView Install(Guid environmentId, IConfigBranchState state, string? version, bool managed) =>
        new(environmentId, state.Branch, state.HeadCommit, state.PromotesFrom, state.RequiredApprovals, state.BranchSources, state.AutoDeployFrom, version, managed);

    private sealed record CreateRequest(string? UniqueName, string? DisplayName, string? Description);
    private sealed record PackageRequest(string? Version);
    private sealed record PublisherRequest(string? UniqueName, string? DisplayName, string? Prefix);
    private sealed record SolutionPublisherRequest(Guid? PublisherId);
    private sealed record UninstallRequest(Guid? Environment, bool ConfirmRemovals);

    private const string ProductionGate = "environments:manage in the production environment, checked in the handler (EnvironmentEndpoints.CanManageAsync).";

    /// <summary>The environment named, or the request's own.</summary>
    internal static async Task<TenantEnvironment?> TargetAsync(EnvironmentStore environments, ITenantContext tenant, Guid? id, CancellationToken ct)
    {
        var current = (await environments.CurrentAsync(tenant, ct))!;
        return id is null || id == current.Id ? current : await environments.GetAsync(current.TenantId, id.Value, ct);
    }

    /// <summary>
    /// environments:promote in the environment a package step deploys into, which may not be the
    /// request's (whose permission the endpoint table checks): a deployment is the target's to allow.
    /// </summary>
    internal static async Task<bool> CanPromoteInAsync(TenantEnvironment target, CurrentUser me, IPermissionResolver permissions, CancellationToken ct)
    {
        if (me.IsSuperAdmin) return true;
        if (me.UserId is not { } userId) return false;
        using var scope = RlsScope.Environment(target.TenantId, target.Id);
        return (await permissions.GetPermissionsAsync(target.TenantId, userId, ct)).Contains(PlatformPermissions.EnvironmentsPromote);
    }

    /// <summary>The uploaded package, read up to <see cref="SolutionPackages.MaxBytes"/>.</summary>
    internal static async Task<IFormFile?> UploadAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasFormContentType) return null;
        if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = SolutionPackages.MaxBytes;
        }
        return (await request.ReadFormAsync(ct)).Files.GetFile("file");
    }

    /// <summary>The deployment job a package step leaves, applied as every deployment is.</summary>
    internal static Task<JobRef> EnqueueAsync(IJobQueue jobs, JobLedger ledger, CurrentUser me, SolutionPackages.Deployment d, string dedupe, CancellationToken ct) =>
        EnvironmentMigrationEndpoints.EnqueueAsync(jobs, ledger, new JobSpec(
            EnvironmentJobKinds.Apply, d.Target.TenantId,
            new EnvironmentApplyPayload(Guid.Empty, d.UpTo ?? Guid.Empty, [], me.UserId, me.IsSuperAdmin, d.Branch, d.Target.Solution!.Id,
                new PackageStep(d.Version, d.Managed)),
            "jobs.kinds.environmentApply.title",
            RequiredPermission: PlatformPermissions.EnvironmentsPromote,
            DedupeKey: dedupe,
            MaxAttempts: 1,
            LinkPath: "/deployments") { EnvironmentId = d.Target.Id }, ct);
    /// <param name="Solution">Null (or the workspace's id) for main.</param>
    private sealed record PreferredRequest(Guid? Solution);
    private sealed record MoveRequest(string Kind, string Key);
    private sealed record PipelineRequest(List<Guid>? PromotesFrom, string? BranchSources, string? AutoDeployFrom, int? RequiredApprovals);
}
