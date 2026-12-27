using Dcms.AdminApi.Environments.Config;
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
using Dcms.Shared.Storage;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Solutions (ADR 0045): the workspace's solutions and where each is installed, making one,
/// installing it here, the solution new items here join, what it owns here, moving an item into
/// it, and its pipeline here. Its changes, history and deployments are the deployment routes with
/// <c>solution</c> (<see cref="EnvironmentMigrationEndpoints"/>).
/// </summary>
public static partial class SolutionEndpoints
{
    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{7,64}$")]
    private static partial System.Text.RegularExpressions.Regex CommitHash();

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z][a-z0-9-]{1,62}$")]
    private static partial System.Text.RegularExpressions.Regex PublisherName();

    public static IEndpointRouteBuilder MapSolutionEndpoints(this IEndpointRouteBuilder routes)
    {
        var app = routes.MapGroup("").AddEndpointFilter<EnvironmentMigrationEndpoints.MigrationRefusals>();

        app.MapGet("/api/admin/solutions", async (
            ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, EnvironmentStore environments,
            TenancyDbContext db, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var held = me.IsSuperAdmin ? null : await permissions.GetPermissionsAsync(tenant.TenantId!.Value, me.RequireUserId(), ct);
            if (held is not null && !held.Contains(PlatformPermissions.EnvironmentsManage) && !held.Contains(PlatformPermissions.EnvironmentsPromote))
            {
                return Results.Forbid();
            }
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var all = await environments.ListAsync(current.TenantId, ct);
            List<Solution> solutions;
            string? configRepo, mainPreviews;
            using (RlsScope.Tenant(current.TenantId))
            {
                solutions = await db.Solutions.IgnoreTenantFilter().AsNoTracking().Where(s => s.TenantId == current.TenantId)
                    .OrderBy(s => s.UniqueName).ToListAsync(ct);
                (configRepo, mainPreviews) = await db.Tenants.AsNoTracking().Where(t => t.Id == current.TenantId.ToString())
                    .Select(t => new ValueTuple<string?, string?>(t.ConfigRepoFullName, t.PreviewBranches)).FirstOrDefaultAsync(ct);
            }
            // Row security shows each environment only its own installs: asked in each one's scope.
            var installs = new List<SolutionEnvironment>();
            foreach (var environment in all)
            {
                using var rls = environment.Scope();
                installs.AddRange(await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking().Where(s => s.EnvironmentId == environment.Id).ToListAsync(ct));
            }
            // ADR 0048: Main is held in the current environment's lane's own repository.
            if (configRepo is not null) configRepo = await migrator.LaneRepoNameAsync(current, ct);
            var main = Solution.Main(current.TenantId, configRepo);
            main.PreviewBranches = mainPreviews;
            return Results.Ok(new
            {
                preferred = current.PreferredSolutionId,
                solutions = new[] { View(main, all.Where(e => e.HeadCommit is not null).Select(e => Install(e.Id, e, null, false)), current.Id) }
                    .Concat(solutions.Select(s => View(s, installs.Where(i => i.SolutionId == s.Id).Select(i => Install(i.EnvironmentId, i, i.Version, i.Managed)), current.Id))),
            });
        }).RequireAuthorization()
          .Cli("solutions.list", "The workspace's solutions (main first) and the environments each is installed in.", CliRisk.Read, crossEnvironment: true);

        // ADR 0046: which solution owns each item in this environment; an item no solution names is main's.
        app.MapGet("/api/admin/solutions/owners", async (
            ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, EnvironmentStore environments,
            EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            var held = me.IsSuperAdmin ? null : await permissions.GetPermissionsAsync(tenant.TenantId!.Value, me.RequireUserId(), ct);
            if (held is not null && !held.Contains(PlatformPermissions.EnvironmentsManage) && !held.Contains(PlatformPermissions.EnvironmentsPromote))
            {
                return Results.Forbid();
            }
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var rows = await migrator.OwnersSyncedAsync(current, ct);
            return Results.Ok(new
            {
                preferred = current.PreferredSolutionId,
                items = rows.Where(r => r.SolutionId != current.TenantId)
                    .Select(r => new { kind = r.Kind, key = r.Key, itemId = r.ItemId, solutionId = r.SolutionId }),
            });
        }).RequireAuthorization()
          .Cli("solutions.owners", "Which solution owns each item in this environment (items not listed are main's).", CliRisk.Read);

        // ADR 0045 part 2: what writes a repository is a job; the route refuses what it can now and answers with the job.
        app.MapPost("/api/admin/solutions", async (
            CreateRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CurrentUser me,
            IPermissionResolver permissions, TenancyDbContext db, IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            // A workspace's solutions and pipelines are the workspace's: managed from production, as environments are.
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var name = body.UniqueName?.Trim().ToLowerInvariant() ?? "";
            await migrator.CheckSolutionNameAsync(current, name, ct);
            if (body.PublisherId is { } pid)
            {
                using var rls = RlsScope.Tenant(current.TenantId);
                if (!await db.Publishers.IgnoreTenantFilter().AnyAsync(p => p.TenantId == current.TenantId && p.Id == pid, ct))
                {
                    return Results.BadRequest(new { error = "No such publisher here." });
                }
            }
            var id = Guid.CreateVersion7();
            var job = await QueueAsync(jobs, ledger, current, SolutionJobKinds.Create,
                new SolutionCreatePayload(id, name, body.DisplayName?.Trim() ?? "", body.Description?.Trim() is { Length: > 0 } d ? d : null, body.PublisherId),
                PlatformPermissions.EnvironmentsManage, $"solutions.create:{current.TenantId:N}:{name}", $"/solutions/{id}", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id, id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.create", "Makes a solution, with its own repository, and installs it in this environment (a job).", CliRisk.Safe, crossEnvironment: true);

        // ADR 0048: what an environment holds itself becomes a new solution and its first version.
        app.MapPost("/api/admin/solutions/export-environment", async (
            ExportEnvironmentRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CurrentUser me,
            IPermissionResolver permissions, TenancyDbContext db, IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await TargetAsync(environments, tenant, body.Environment, ct) is not { } target) return Results.NotFound();
            if (await NotReadyAsync(environments, target, ct)) return Results.Conflict(new { error = "environments.errors.notReady", detail = target.Name });
            if (target.HeadCommit is null) return Results.Conflict(new { error = "environments.errors.notInGit" });
            if (SolutionPackages.ParseVersion(body.Version?.Trim() is { Length: > 0 } v ? v : "1.0.0") is not { } version)
            {
                return Results.BadRequest(new { error = "A version is major.minor.patch." });
            }
            var name = body.UniqueName?.Trim().ToLowerInvariant() ?? "";
            await migrator.CheckSolutionNameAsync(target, name, ct);
            if (body.PublisherId is { } pid)
            {
                using var rls = RlsScope.Tenant(target.TenantId);
                if (!await db.Publishers.IgnoreTenantFilter().AnyAsync(p => p.TenantId == target.TenantId && p.Id == pid, ct))
                {
                    return Results.BadRequest(new { error = "No such publisher here." });
                }
            }
            var id = Guid.CreateVersion7();
            var job = await QueueAsync(jobs, ledger, target, SolutionJobKinds.ExportEnvironment,
                new SolutionExportEnvironmentPayload(id, name, body.DisplayName?.Trim() is { Length: > 0 } d ? d : name, body.PublisherId,
                    body.Items is { Count: > 0 } items ? [.. items.Distinct(StringComparer.Ordinal)] : null, version.ToString(), body.Notes?.Trim(), me.UserId, me.Email),
                PlatformPermissions.EnvironmentsManage, $"solutions.export-environment:{target.Id:N}:{name}", $"/solutions/{id}?tab=versions", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id, id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.export-environment", "Exports what an environment holds itself (or the items named) as a new solution and its first version, ready to download or install elsewhere (a job).",
              CliRisk.Safe, crossEnvironment: true);

        app.MapPost("/api/admin/solutions/{id:guid}/install", async (
            Guid id, InstallRequest? body, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db,
            CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await TargetAsync(environments, tenant, body?.Environment, ct) is not { } target) return Results.NotFound();
            if (await NotReadyAsync(environments, target, ct)) return Results.Conflict(new { error = "environments.errors.notReady", detail = target.Name });
            using (RlsScope.Tenant(target.TenantId))
            {
                if (!await db.Solutions.IgnoreTenantFilter().AnyAsync(s => s.TenantId == target.TenantId && s.Id == id, ct)) return Results.NotFound();
            }
            var job = await QueueAsync(jobs, ledger, target, SolutionJobKinds.Install, new SolutionInstallPayload(id),
                PlatformPermissions.EnvironmentsManage, $"solutions.install:{id:N}:{target.Id:N}", $"/solutions/{id}", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.install", "Installs a solution in an environment (this one when none is named), empty, ready to take deployments along its pipeline (a job).", CliRisk.Safe, crossEnvironment: true);

        // ADR 0045 part 2: what a version changed against another, and what one commit changed.
        app.MapGet("/api/admin/solutions/{id:guid}/compare", async (
            Guid id, string from, string to, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            if (SolutionPackages.ParseVersion(from) is null || SolutionPackages.ParseVersion(to) is null)
            {
                return Results.BadRequest(new { error = "Name two versions, such as 1.0 and 1.1." });
            }
            var view = await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, id, ct);
            return await ChangesAsync(async () =>
                await migrator.CompareAsync(view, await migrator.VersionRefAsync(view, from, ct), await migrator.VersionRefAsync(view, to, ct), ct));
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .Cli("solutions.compare", "What changed between two versions of a solution, item by item.", CliRisk.Read, crossEnvironment: true);

        app.MapGet("/api/admin/solutions/{id:guid}/commits/{sha}", async (
            Guid id, string sha, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            if (!CommitHash().IsMatch(sha)) return Results.BadRequest(new { error = "Name a commit by its hash." });
            var view = await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, id, ct);
            return await ChangesAsync(() => migrator.CompareAsync(view, null, sha, ct));
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .Cli("solutions.commit", "What one commit of a solution's repository changed, item by item.", CliRisk.Read, crossEnvironment: true);

        // The variables a solution's items use here, with what its makers say they mean: what an import of it asks for.
        app.MapGet("/api/admin/solutions/{id:guid}/variables", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, TenancyDbContext db, CancellationToken ct) =>
        {
            var tenantId = tenant.TenantId!.Value;
            var view = await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, id, ct);
            var used = new SortedDictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (_, entries) in await migrator.OwnedItemsAsync(view, ct))
            {
                foreach (var item in entries.Values)
                {
                    foreach (var (secret, name) in ConfigVariables.Names(item.Value.GetRawText())) used[name] = used.GetValueOrDefault(name) || secret;
                }
            }
            string? json;
            using (RlsScope.Tenant(tenantId))
            {
                json = await db.Solutions.IgnoreTenantFilter().AsNoTracking().Where(s => s.TenantId == tenantId && s.Id == id).Select(s => s.VariablesJson).FirstOrDefaultAsync(ct);
            }
            var explained = SolutionManifest.Explanations(json);
            // Explained but no longer used: kept, shown as such, so a description is not lost to an item's edit.
            return Results.Ok(used.Keys.Union(explained.Keys).Order(StringComparer.Ordinal).Select(name => new
            {
                name,
                secret = used.GetValueOrDefault(name),
                used = used.ContainsKey(name),
                description = explained.GetValueOrDefault(name)?.Description,
                @default = used.GetValueOrDefault(name) ? null : explained.GetValueOrDefault(name)?.Default,
            }));
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .Cli("solutions.variables", "The variables a solution's items use in this environment, with their descriptions and defaults.", CliRisk.Read, crossEnvironment: true);

        app.MapPatch("/api/admin/solutions/{id:guid}", async (
            Guid id, SolutionUpdateRequest body, ITenantContext tenant, TenancyDbContext db, CurrentUser me, IPermissionResolver permissions,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            var tenantId = tenant.TenantId!.Value;
            if (!await EnvironmentEndpoints.CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            using var rls = RlsScope.Tenant(tenantId);
            var solution = await db.Solutions.IgnoreTenantFilter().FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == id, ct);
            if (solution is null) return Results.NotFound();
            if (body.DisplayName?.Trim() is { } name)
            {
                if (name.Length is 0 or > 200) return Results.BadRequest(new { error = "A display name is 1–200 characters." });
                solution.DisplayName = name;
            }
            if (body.Description is { } description) solution.Description = description.Trim() is { Length: > 0 } d ? d[..Math.Min(d.Length, 2000)] : null;
            if (body.Variables is { } variables)
            {
                if (variables.Count > 200 || variables.Any(v => !ConfigVariables.IsName(v.Key)
                        || v.Value.Description?.Length > 1000 || v.Value.Default?.Length > 4000))
                {
                    return Results.BadRequest(new { error = "Up to 200 variables, each a variable name with a description of at most 1000 characters." });
                }
                var kept = variables.Where(v => !string.IsNullOrWhiteSpace(v.Value.Description) || !string.IsNullOrEmpty(v.Value.Default))
                    .ToDictionary(v => v.Key, v => new SolutionManifest.VariableInfo(v.Value.Description?.Trim() is { Length: > 0 } x ? x : null,
                        string.IsNullOrEmpty(v.Value.Default) ? null : v.Value.Default), StringComparer.Ordinal);
                solution.VariablesJson = kept.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(kept, SolutionManifest.JsonOptions);
            }
            if (body.PreviewBranches is { } previews)
            {
                if (previews.Trim().Length > 500) return Results.BadRequest(new { error = "At most 500 characters of branch patterns." });
                solution.PreviewBranches = previews.Trim() is { Length: > 0 } p ? p : null;
            }
            await db.SaveChangesAsync(ct);
            audit.Declared?.For("solution", id, solution.UniqueName).With("display_name", solution.DisplayName).With("description", solution.Description)
                .With("preview_branches", solution.PreviewBranches);
            return Results.Ok(new { id, displayName = solution.DisplayName, description = solution.Description, previewBranches = solution.PreviewBranches });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .WithAudit(AuditActions.SolutionUpdated, "solution")
          .Cli("solutions.update", "Renames a solution for people (its display name) or changes its description; its unique name stays.", CliRisk.Safe, crossEnvironment: true);

        // Part 2: a change begins as a branch of the solution at what an environment holds, previewed if asked.
        app.MapPost("/api/admin/solutions/{id:guid}/changes", async (
            Guid id, StartChangeRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            TenancyDbContext db, CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            var branch = body.Branch?.Trim() ?? "";
            if (!BranchPatterns.IsBranchName(branch) || PreviewNames.IsPreviewBranch(branch))
            {
                return Results.BadRequest(new { error = "environments.errors.badBranchName", detail = branch });
            }
            if (await TargetAsync(environments, tenant, body.Environment, ct) is not { } from) return Results.NotFound();
            if (await NotReadyAsync(environments, from, ct)) return Results.Conflict(new { error = "environments.errors.notReady", detail = from.Name });
            // A change starts from what that environment holds: whoever starts it may commit there.
            if (!await HoldsInAsync(from, me, permissions, PlatformPermissions.EnvironmentsCommit, ct)) return Results.Forbid();
            var view = await migrator.SolutionViewAsync(from, id, ct);
            // A preview its branch patterns do not ask for is an environment made on request: production's managers' to make.
            if (body.Preview && !BranchPatterns.Matches(view.Solution is { IsMain: false } own ? own.PreviewBranches : await MainPreviewsAsync(db, from.TenantId, ct), branch)
                && !await EnvironmentEndpoints.CanManageAsync(from.TenantId, me, permissions, ct))
            {
                return Results.Forbid();
            }
            if (view.HeadCommit is null) return Results.Conflict(new { error = "environments.errors.notInGit" });
            // An environment's own branch is the platform's: a change never takes its name.
            if ((await environments.ListAsync(from.TenantId, ct)).Any(e => e.Name == branch || e.Branch == branch))
            {
                return Results.Conflict(new { error = "environments.errors.branchExists", detail = branch });
            }
            var job = await QueueAsync(jobs, ledger, from, SolutionJobKinds.StartChange, new SolutionStartChangePayload(id, branch, body.Preview),
                PlatformPermissions.EnvironmentsCommit, $"solutions.start-change:{id:N}:{branch}", $"/solutions/{(view.Solution is { IsMain: false } s ? s.Id : "main")}?tab=branches", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsCommit).PermissionExempt(
              "environments:commit in the environment the change starts from, and environments:manage in production for a preview its patterns do not ask for; checked in the handler.")
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.start-change", "Starts a change: a branch of the solution at what an environment holds, with a preview environment following it if asked (a job).", CliRisk.Safe, crossEnvironment: true);

        app.MapDelete("/api/admin/solutions/{id:guid}", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db, CurrentUser me, IPermissionResolver permissions,
            IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            var tenantId = tenant.TenantId!.Value;
            if (!await EnvironmentEndpoints.CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            using (RlsScope.Tenant(tenantId))
            {
                if (!await db.Solutions.IgnoreTenantFilter().AnyAsync(s => s.TenantId == tenantId && s.Id == id, ct)) return Results.NotFound();
            }
            foreach (var environment in await environments.ListAsync(tenantId, ct))
            {
                using var rls = environment.Scope();
                if (await db.SolutionEnvironments.IgnoreTenantFilter().AnyAsync(s => s.EnvironmentId == environment.Id && s.SolutionId == id, ct))
                {
                    return Results.Conflict(new { error = "environments.errors.solutionStillInstalled", detail = environment.Name });
                }
            }
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var job = await QueueAsync(jobs, ledger, current, SolutionJobKinds.Delete, new SolutionDeletePayload(id),
                PlatformPermissions.EnvironmentsManage, $"solutions.delete:{id:N}", "/solutions", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.delete", "Deletes a solution installed in no environment: its versions go, its repository is archived (a job).", CliRisk.Dangerous, crossEnvironment: true);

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
            Guid id, MoveRequest body, ITenantContext tenant, EnvironmentStore environments, CurrentUser me,
            IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            var items = (body.Items ?? []).Concat(body.Kind is { Length: > 0 } && body.Key is { Length: > 0 } ? [$"{body.Kind}/{body.Key}"] : [])
                .Distinct(StringComparer.Ordinal).ToList();
            if (items.Count is 0 or > 500 || items.Any(i => i.IndexOf('/') <= 0)) return Results.BadRequest(new { error = "Name 1–500 items, each kind/key." });
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var job = await QueueAsync(jobs, ledger, current, SolutionJobKinds.Move, new SolutionMovePayload(id, items, me.Email),
                PlatformPermissions.EnvironmentsManage,
                $"solutions.move:{current.Id:N}:{id:N}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join(",", items.Order(StringComparer.Ordinal)))))[..24]}",
                $"/solutions/{(id == current.TenantId ? "main" : id.ToString())}?tab=items", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.move-item", "Moves items (kind and key, or items as kind/key) into a solution here: a commit in each repository they leave and join (a job).", CliRisk.Safe, crossEnvironment: true);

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
                var all = await environments.ListAsync(current.TenantId, ct);
                var ids = all.Select(e => e.Id).ToHashSet();
                // One deleted since, still named here and so sent back: dropped, not refused.
                sources = [.. sources.Distinct().Where(s => ids.Contains(s) || !install.PromotesFrom.Contains(s))];
                if (sources.Any(s => s == current.Id || !ids.Contains(s)))
                {
                    return Results.BadRequest(new { error = "An environment can only be deployed into from another environment of this workspace." });
                }
                if (EnvironmentLanes.OutsideLane(all, current, sources.Except(install.PromotesFrom)) is not null)
                {
                    return Results.BadRequest(new { error = EnvironmentLanes.CrossLaneRefusal });
                }
                install.PromotesFrom = sources;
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
            if (!PublisherName().IsMatch(name) || !SolutionPrefix.IsPrefix(prefix))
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

        // ADR 0045 part 2: versions. A solution as an environment holds it, tagged, its package kept.
        app.MapGet("/api/admin/solutions/{id:guid}/versions", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db, CancellationToken ct) =>
        {
            var current = (await environments.CurrentAsync(tenant, ct))!;
            var all = await environments.ListAsync(current.TenantId, ct);
            List<SolutionVersion> versions;
            using (RlsScope.Tenant(current.TenantId))
            {
                versions = await db.SolutionVersions.IgnoreTenantFilter().AsNoTracking().Where(v => v.TenantId == current.TenantId && v.SolutionId == id).ToListAsync(ct);
            }
            var installed = new List<(Guid Environment, string Version)>();
            foreach (var environment in all)
            {
                using var rls = environment.Scope();
                if (await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking().Where(s => s.EnvironmentId == environment.Id && s.SolutionId == id)
                        .Select(s => s.Version).FirstOrDefaultAsync(ct) is { } v)
                {
                    installed.Add((environment.Id, v));
                }
            }
            return Results.Ok(versions.OrderByDescending(v => SolutionPackages.ParseVersion(v.Version)).Select(v => new
            {
                version = v.Version, commit = v.CommitSha, notes = v.Notes, source = v.Source, madeIn = v.MadeIn,
                package = v.PackageKey is not null, size = v.Size, sha256 = v.Sha256, createdBy = v.CreatedBy, createdAt = v.CreatedAt,
                installedIn = installed.Where(i => i.Version == v.Version).Select(i => i.Environment),
            }));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("solutions.versions", "A solution's versions, newest first, with their notes and the environments each is installed in.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/solutions/{id:guid}/versions", async (
            Guid id, VersionRequest body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (SolutionPackages.ParseVersion(body.Version?.Trim() ?? "") is not { } version) return Results.BadRequest(new { error = "A version is major.minor.patch." });
            if (await TargetAsync(environments, tenant, body.Environment, ct) is not { } target) return Results.NotFound();
            if (await NotReadyAsync(environments, target, ct)) return Results.Conflict(new { error = "environments.errors.notReady", detail = target.Name });
            var view = await migrator.SolutionViewAsync(target, id, ct);
            if (view.Solution is not { IsMain: false }) return Results.BadRequest(new { error = "Main has no versions: it is the workspace itself." });
            var job = await QueueAsync(jobs, ledger, target, SolutionJobKinds.Version,
                new SolutionVersionPayload(id, version.ToString(), body.Notes?.Trim(), me.UserId),
                PlatformPermissions.EnvironmentsManage, $"solutions.version:{id:N}:{version}", $"/solutions/{id}?tab=versions", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.version", "Makes a version of a solution from what an environment holds: higher than every one before, tagged v{version}, its package kept (a job).", CliRisk.Safe, crossEnvironment: true);

        app.MapGet("/api/admin/solutions/{id:guid}/versions/{version}/package", async (
            Guid id, string version, HttpContext http, ITenantContext tenant, TenancyDbContext db, IObjectStorage storage, SolutionFiles files,
            CurrentUser me, IPermissionResolver permissions, CancellationToken ct) =>
        {
            var tenantId = tenant.TenantId!.Value;
            // A package is the whole solution's configuration, as production's managers make it: theirs to take out.
            if (!await EnvironmentEndpoints.CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            SolutionVersion? row;
            string? name;
            using (RlsScope.Tenant(tenantId))
            {
                row = await db.SolutionVersions.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(v => v.TenantId == tenantId && v.SolutionId == id && v.Version == version, ct);
                name = await db.Solutions.IgnoreTenantFilter().AsNoTracking().Where(s => s.TenantId == tenantId && s.Id == id).Select(s => s.UniqueName).FirstOrDefaultAsync(ct);
            }
            if (row?.PackageKey is not { } key) return Results.NotFound();
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"{name}-{version}.dcms.zip\"";
            return await ObjectStreaming.WriteObjectAsync(http, storage, files.Bucket, key, "application/zip", ct);
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .Cli("solutions.download", "A version's package file; save it with --out.", CliRisk.Read, crossEnvironment: true);

        // ADR 0045 part 2: a package is uploaded once; planning and importing read it from the bucket.
        app.MapPost("/api/admin/solutions/uploads", async (
            HttpRequest request, ITenantContext tenant, SolutionFiles files, CurrentUser me, IPermissionResolver permissions, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await UploadAsync(request, ct) is not { } upload) return Results.BadRequest(new { error = "Upload the package as the multipart file 'file'." });
            await using var stream = upload.OpenReadStream();
            var id = await files.PutUploadAsync(tenant.TenantId!.Value, stream, upload.Length, ct);
            return Results.Ok(new { uploadId = id, size = upload.Length, expiresAt = DateTimeOffset.UtcNow + SolutionFiles.UploadLifetime });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate).DisableAntiforgery()
          .AuditExempt("Keeps the file for a day for the import it is for; the import is audited.")
          .Cli("solutions.upload", "Uploads a solution package (multipart 'file') for import-plan and import; kept a day.", CliRisk.Safe,
              crossEnvironment: true, files: ["file"]);

        // What importing a package would do, and what stops it; nothing changes.
        app.MapPost("/api/admin/solutions/import/plan", async (
            ImportRequest body, ITenantContext tenant, EnvironmentStore environments, SolutionPackages packages, SolutionFiles files,
            SolutionCatalog catalog, CurrentUser me, IPermissionResolver permissions, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await TargetAsync(environments, tenant, body.Environment, ct) is not { } target) return Results.NotFound();
            if (await NotReadyAsync(environments, target, ct)) return Results.Conflict(new { error = "environments.errors.notReady", detail = target.Name });
            // The plan shows what the target holds now: only to someone who may deploy into it, as the import asks.
            if (!await CanPromoteInAsync(target, me, permissions, ct)) return Results.Forbid();
            await using var file = await OpenAsync(files, catalog, tenant.TenantId!.Value, body.Source, ct);
            if (file is null) return Results.NotFound(new { error = "environments.errors.packageGone" });
            await using var package = await packages.OpenAsync(file, ct);
            SolutionPackages.ImportPlan plan;
            try
            {
                plan = await packages.PlanAsync(target, package, body.Choices, ct);
            }
            catch (EnvironmentMigrationException ex)
            {
                return Results.Conflict(new { error = ex.Key, detail = ex.Detail });
            }
            // A required solution the catalogue has is one step away: the wizard installs it first.
            var missing = plan.Blockers.Where(b => b.Key == "environments.errors.solutionRequired").Select(b => b.Detail).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (missing.Count > 0)
            {
                var offers = (await catalog.ListAsync(ct)).Where(e => missing.Contains(e.UniqueName))
                    .GroupBy(e => e.UniqueName).Select(g => g.MaxBy(e => SolutionPackages.ParseVersion(e.Version))!)
                    .Select(e => new SolutionPackages.RequiredOffer(e.UniqueName, e.Version)).ToList();
                plan = plan with { Offers = offers };
            }
            return Results.Ok(plan);
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).PermissionExempt(ProductionGate)
          .AuditExempt("Changes nothing: reads the package against the environment.")
          .Cli("solutions.import-plan", "What importing a solution package (an upload, or the catalogue's name and version) into an environment would do, and what stops it.", CliRisk.Read,
              crossEnvironment: true);

        app.MapPost("/api/admin/solutions/import", async (
            ImportRequest body, ITenantContext tenant, EnvironmentStore environments, SolutionFiles files, SolutionCatalog catalog,
            CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await TargetAsync(environments, tenant, body.Environment, ct) is not { } target) return Results.NotFound();
            if (await NotReadyAsync(environments, target, ct)) return Results.Conflict(new { error = "environments.errors.notReady", detail = target.Name });
            if (!await CanPromoteInAsync(target, me, permissions, ct)) return Results.Forbid();
            var source = body.Source ?? new();
            var exists = source.UploadId is { } upload
                ? await files.OpenAsync(SolutionFiles.UploadKey(target.TenantId, upload), ct)
                : await catalog.OpenAsync(source.CatalogName ?? "", source.CatalogVersion ?? "", ct);
            if (exists is null) return Results.NotFound(new { error = "environments.errors.packageGone" });
            await exists.DisposeAsync();
            var job = await QueueAsync(jobs, ledger, target, SolutionJobKinds.Import,
                new SolutionImportPayload(source, body.Choices ?? new(), me.UserId, me.IsSuperAdmin),
                PlatformPermissions.EnvironmentsPromote,
                $"solutions.import:{target.Id:N}:{source.UploadId?.ToString("N") ?? $"{source.CatalogName}@{source.CatalogVersion}"}", "/solutions", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote).PermissionExempt(ProductionGate)
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.import", "Imports or upgrades a solution package (an upload, or from the catalogue) into an environment, as a deployment (a job).", CliRisk.Dangerous,
              crossEnvironment: true);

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
            SolutionPackages packages, CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, JobLedger ledger, CancellationToken ct) =>
        {
            if (!await EnvironmentEndpoints.CanManageAsync(tenant.TenantId!.Value, me, permissions, ct)) return Results.Forbid();
            if (await TargetAsync(environments, tenant, body.Environment, ct) is not { } target) return Results.NotFound();
            if (await NotReadyAsync(environments, target, ct)) return Results.Conflict(new { error = "environments.errors.notReady", detail = target.Name });
            if (!await CanPromoteInAsync(target, me, permissions, ct)) return Results.Forbid();
            var (removed, blockers) = await packages.UninstallPlanAsync(await migrator.SolutionViewAsync(target, id, ct), ct);
            if (blockers is [var blocker, ..]) throw new EnvironmentMigrationException(blocker.Key, blocker.Detail);
            if (removed.Count > 0 && !body.ConfirmRemovals) throw new EnvironmentMigrationException("environments.errors.removalsUnconfirmed", removed.Count.ToString());
            var job = await QueueAsync(jobs, ledger, target, SolutionJobKinds.Uninstall,
                new SolutionUninstallPayload(id, body.ConfirmRemovals, me.UserId, me.IsSuperAdmin),
                PlatformPermissions.EnvironmentsPromote, $"solutions.uninstall:{id:N}:{target.Id:N}", "/solutions", ct);
            return Results.Accepted($"/api/admin/jobs/{job.Id}", new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote).PermissionExempt(ProductionGate)
          .AuditExempt(EnvironmentMigrationEndpoints.JobAudits)
          .Cli("solutions.uninstall", "Removes a solution and everything it holds from an environment, as a deployment (a job).", CliRisk.Dangerous, crossEnvironment: true);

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
            previewBranches = s.PreviewBranches,
            installedHere = list.Any(i => i.EnvironmentId == here),
            installs = list,
        };
    }

    private sealed record InstallView(Guid EnvironmentId, string? Branch, string? HeadCommit, List<Guid> PromotesFrom, int RequiredApprovals,
        string? BranchSources, string? AutoDeployFrom, string? Version, bool Managed);

    private static InstallView Install(Guid environmentId, IConfigBranchState state, string? version, bool managed) =>
        new(environmentId, state.Branch, state.HeadCommit, state.PromotesFrom, state.RequiredApprovals, state.BranchSources, state.AutoDeployFrom, version, managed);

    private sealed record CreateRequest(string? UniqueName, string? DisplayName, string? Description, Guid? PublisherId);

    private sealed record ExportEnvironmentRequest(
        string? UniqueName, string? DisplayName, Guid? PublisherId, Guid? Environment, List<string>? Items, string? Version, string? Notes);
    private static async Task<IResult> ChangesAsync(Func<Task<List<ConfigChange>>> read)
    {
        try
        {
            return Results.Ok((await read()).Select(c => EnvironmentMigrationEndpoints.View(c)));
        }
        catch (EnvironmentMigrationException ex)
        {
            return Results.Conflict(new { error = ex.Key, detail = ex.Detail });
        }
    }

    private sealed record InstallRequest(Guid? Environment);
    private sealed record SolutionUpdateRequest(string? DisplayName, string? Description, Dictionary<string, SolutionManifest.VariableInfo>? Variables = null,
        string? PreviewBranches = null);

    private sealed record StartChangeRequest(Guid? Environment, string? Branch, bool Preview);
    private sealed record VersionRequest(string? Version, string? Notes, Guid? Environment);
    private sealed record ImportRequest(PackageSource? Source, Guid? Environment, SolutionPackages.ImportChoices? Choices);
    private sealed record PublisherRequest(string? UniqueName, string? DisplayName, string? Prefix);
    private sealed record SolutionPublisherRequest(Guid? PublisherId);
    private sealed record UninstallRequest(Guid? Environment, bool ConfirmRemovals);

    private const string ProductionGate = "environments:manage in the production environment, checked in the handler (EnvironmentEndpoints.CanManageAsync).";

    /// <summary>The environment named, or the request's own.</summary>
    /// <summary>
    /// Whether <paramref name="target"/> is still being set up: a copy not done, or, in a workspace in
    /// git, an empty environment whose branch a job is still making.
    /// </summary>
    private static async Task<bool> NotReadyAsync(EnvironmentStore environments, TenantEnvironment target, CancellationToken ct) =>
        !target.IsReady || target.HeadCommit is null && (await environments.GetAsync(target.TenantId, target.TenantId, ct))?.HeadCommit is not null;

    internal static async Task<TenantEnvironment?> TargetAsync(EnvironmentStore environments, ITenantContext tenant, Guid? id, CancellationToken ct)
    {
        var current = (await environments.CurrentAsync(tenant, ct))!;
        return id is null || id == current.Id ? current : await environments.GetAsync(current.TenantId, id.Value, ct);
    }

    /// <summary>
    /// environments:promote in the environment a package step deploys into, which may not be the
    /// request's (whose permission the endpoint table checks): a deployment is the target's to allow.
    /// </summary>
    internal static Task<bool> CanPromoteInAsync(TenantEnvironment target, CurrentUser me, IPermissionResolver permissions, CancellationToken ct) =>
        HoldsInAsync(target, me, permissions, PlatformPermissions.EnvironmentsPromote, ct);

    /// <summary>Whether the caller holds <paramref name="permission"/> in <paramref name="target"/> itself, not only where the request runs.</summary>
    private static async Task<bool> HoldsInAsync(TenantEnvironment target, CurrentUser me, IPermissionResolver permissions, string permission, CancellationToken ct)
    {
        if (me.IsSuperAdmin) return true;
        if (me.UserId is not { } userId) return false;
        using var scope = RlsScope.Environment(target.TenantId, target.Id);
        return (await permissions.GetPermissionsAsync(target.TenantId, userId, ct)).Contains(permission);
    }

    private static async Task<string?> MainPreviewsAsync(TenancyDbContext db, Guid tenantId, CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(tenantId);
        return await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString()).Select(t => t.PreviewBranches).FirstOrDefaultAsync(ct);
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

    /// <summary>A solution job in <paramref name="target"/>, deduplicated by <paramref name="dedupe"/> unless that job failed.</summary>
    internal static Task<JobRef> QueueAsync<T>(IJobQueue jobs, JobLedger ledger, TenantEnvironment target, string kind, T payload,
        string permission, string dedupe, string link, CancellationToken ct) =>
        EnvironmentMigrationEndpoints.EnqueueAsync(jobs, ledger, new JobSpec(
            kind, target.TenantId, payload!, $"jobs.kinds.{Camel(kind)}.title",
            RequiredPermission: permission,
            DedupeKey: dedupe,
            MaxAttempts: 1,
            LinkPath: link) { EnvironmentId = target.Id }, ct);

    /// <summary><c>solutions.catalog-publish</c> → <c>solutionsCatalogPublish</c>: the title key of a job kind.</summary>
    private static string Camel(string kind)
    {
        var parts = kind.Split('.', '-');
        return parts[0] + string.Concat(parts[1..].Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }

    /// <summary>The package a request names: an upload of this workspace's, or a catalogue version.</summary>
    internal static async Task<Stream?> OpenAsync(SolutionFiles files, SolutionCatalog catalog, Guid tenantId, PackageSource? source, CancellationToken ct) => source switch
    {
        { UploadId: { } upload } => await files.OpenAsync(SolutionFiles.UploadKey(tenantId, upload), ct),
        { CatalogName: { } name, CatalogVersion: { } version } => await catalog.OpenAsync(name, version, ct),
        _ => null,
    };

    /// <param name="Solution">Null (or the workspace's id) for main.</param>
    private sealed record PreferredRequest(Guid? Solution);
    private sealed record MoveRequest(string? Kind, string? Key, List<string>? Items);
    private sealed record PipelineRequest(List<Guid>? PromotesFrom, string? BranchSources, string? AutoDeployFrom, int? RequiredApprovals);
}
