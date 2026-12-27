using System.Text.Json;
using Dcms.AdminApi.Environments;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// A workspace's environments (ADR 0028): rows of <c>tenancy.environments</c>, one of them
/// production, whose id is the tenant's. A tenant with production alone has environments "off".
///
/// <para>Managing them is the workspace's business, so <c>environments:manage</c> is checked in
/// production whichever environment the caller is in -- a role that can manage environments in
/// development must not be able to add or delete them from there.</para>
/// </summary>
public static class EnvironmentEndpoints
{
    public static IEndpointRouteBuilder MapEnvironmentEndpoints(this IEndpointRouteBuilder app)
    {
        // Any member sees the whole list: it is how they switch. Which ones they can open is
        // isMember -- a role there, once there is more than production. Exempt from the role gate
        // of the environment the request is in, because a member with no role there needs this
        // to find one they have: the workspace membership is checked here instead.
        app.MapGet("/api/admin/environments", async (
            ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db, CurrentUser me, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!me.IsSuperAdmin)
            {
                var userId = me.RequireUserId();
                // rls: request tenant -- memberships are the workspace's, named by tenant and user.
                if (!await db.Memberships.IgnoreTenantFilter().AsNoTracking().AnyAsync(m => m.TenantId == tenantId && m.UserId == userId, ct))
                {
                    return Results.Forbid();
                }
            }
            // The database's, not this process's cache: a job on the worker (a merged feature going,
            // a failed copy removed) changes environments this process does not hear of.
            environments.Evict(tenantId);
            var all = await environments.ListAsync(tenantId, ct);
            var opens = me.IsSuperAdmin || all.Count == 1
                ? all.Select(e => e.Id).ToHashSet()
                : await OpenedByAsync(db, tenantId, me.RequireUserId(), ct);
            return Results.Ok(new
            {
                enabled = all.Count > 1,
                workspaceId = tenantId,
                environments = all.Select(e => View(e, opens.Contains(e.Id))),
                lanes = await LanesAsync(db, tenantId, ct),
            });
        }).RequireAuthorization().AllowNonMemberTenant(
            "A workspace member with no role in the environment named, or in production, lists the environments to find one they "
            + "can open; the handler checks workspace membership itself.")
            .Cli("environments.list", "The workspace's environments: which promote to which, whether each is ready.", CliRisk.Read);

        // The platform console's tenant page: every environment of a tenant named in the route, with
        // what each holds, for its environment switch and table. No member of the workspace is asking.
        app.MapGet("/api/admin/tenants/{tenantId:guid}/environments", async (
            Guid tenantId, ConsoleCaller console, EnvironmentStore environments, TenancyDbContext db,
            Dcms.Shared.Data.Sites.SitesDbContext sites, Dcms.Shared.Data.Cms.CmsDbContext cms,
            Dcms.Shared.Data.Functions.FunctionsDbContext functions, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (!await db.Tenants.AnyAsync(t => t.Id == tenantId.ToString(), ct)) return Results.NotFound();
            environments.Evict(tenantId);
            var all = await environments.ListAsync(tenantId, ct);
            var lanes = (await LanesAsync(db, tenantId, ct)).ToDictionary(l => l.Id);

            // rls: platform -- one tenant's rows in every environment, named by tenant.
            using var rls = RlsScope.Platform();
            var siteCounts = await Count(sites.Sites.IgnoreTenantFilter().Where(x => x.TenantId == tenantId).Select(x => x.EnvironmentId), ct);
            var domainCounts = await Count(db.Domains.IgnoreTenantFilter().Where(x => x.TenantId == tenantId).Select(x => x.EnvironmentId), ct);
            var appCounts = await Count(cms.PluginInstances.IgnoreTenantFilter().Where(x => x.TenantId == tenantId).Select(x => x.EnvironmentId), ct);
            var liveFunctions = await Count(functions.Deployments.IgnoreTenantFilter()
                .Where(x => x.TenantId == tenantId && x.Status == Dcms.Shared.Data.Functions.FunctionDeploymentStatus.Active && x.Number > 0)
                .Select(x => x.EnvironmentId), ct);
            return Results.Ok(all.Select(e => new
            {
                id = e.Id,
                name = e.Name,
                order = e.Order,
                purpose = e.Purpose.ToString().ToLowerInvariant(),
                isProduction = e.IsProduction,
                laneId = e.Lane,
                lane = lanes.GetValueOrDefault(e.Lane) is { } lane ? new { lane.Name, lane.Color } : null,
                ready = e.IsReady,
                forkedFrom = all.FirstOrDefault(f => f.Id == e.ForkedFrom)?.Name,
                promotesFrom = all.Where(f => e.PromotesFrom.Contains(f.Id)).Select(f => f.Name),
                createdAt = e.CreatedAt,
                sites = siteCounts.GetValueOrDefault(e.Id),
                domains = domainCounts.GetValueOrDefault(e.Id),
                apps = appCounts.GetValueOrDefault(e.Id),
                liveFunctionApps = liveFunctions.GetValueOrDefault(e.Id),
            }));

            static async Task<Dictionary<Guid, int>> Count(IQueryable<Guid> environmentIds, CancellationToken ct) =>
                await environmentIds.GroupBy(x => x).Select(g => new { g.Key, n = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
        })
            .RequireAuthorization()
            .AllowConsoleService(
                "the platform console's tenant page lists the tenant's environments; its API holds dcms.console and "
                + "has already checked the operator holds platform:tenants:read.")
            .NotForCli("A platform operator route, for the platform console: not a workspace operation.");

        // What duplicating can copy besides configuration; the personal ones are offered with a warning.
        app.MapGet("/api/admin/environments/copy-scopes", (EnvironmentDuplicator duplicator) =>
            Results.Ok(duplicator.Scopes.Select(x => new { scope = x.Scope, personalData = x.PersonalData })))
            .RequireAuthorization()
            .Cli("environments.copy-scopes", "What a new environment can copy from another.", CliRisk.Read, crossEnvironment: true);

        // A new environment goes upstream of the current most-upstream one, which may then be
        // deployed into from it: adding staging, test and development in that order builds
        // development -> test -> staging -> production with no further setup.
        app.MapPost("/api/admin/environments", async (
            CreateEnvironmentRequest body, ITenantContext tenant, TenancyDbContext db, EnvironmentStore environments,
            CurrentUser me, IPermissionResolver permissions, WorkspaceMembers members, EnvironmentDuplicator duplicator,
            IJobQueue jobs, IAuditRecorder audit, ITenantLimits limits, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();

            var name = body.Name?.Trim().ToLowerInvariant() ?? "";
            if (!IsEnvironmentName(name))
            {
                return Results.BadRequest(new { error = "The name must be 1-32 lowercase letters, digits or dashes." });
            }
            // One at a time: the limit, the name and the lane's order are all read from what is there.
            await using var exclusive = await db.Database.BeginExclusiveAsync($"environments:{tenantId}", ct);
            environments.Evict(tenantId);
            var all = await environments.ListAsync(tenantId, ct);
            // The workspace's limit (ADR 0042), production included.
            if (await limits.GetAsync(tenantId, TenantLimits.Environments, ct) is { } max && all.Count >= max)
            {
                return Results.Conflict(new { error = TenantLimits.Refusal(TenantLimits.Environments, max) });
            }
            if (all.Any(e => e.Name == name))
            {
                return Results.Conflict(new { error = "The workspace already has an environment of that name." });
            }
            // A renamed environment keeps the git branch it was made with.
            if (all.FirstOrDefault(e => e.Branch == name) is { } holder)
            {
                return Results.Conflict(new { error = $"{holder.Name} was called {name} before and still uses that git branch. Pick another name." });
            }
            if (await RealmNames.TakenAsync(db, RealmNames.Of(tenant.TenantSlug ?? "", name), ct))
            {
                return Results.Conflict(new { error = RealmTaken });
            }
            var source = body.From is { } from ? all.FirstOrDefault(e => e.Id == from) : all.Single(e => e.IsProduction);
            if (source is null) return Results.BadRequest(new { error = "There is no environment to copy from of that id." });
            var scopes = (body.Copy ?? []).Distinct(StringComparer.Ordinal).ToList();
            if (scopes.Except(duplicator.Scopes.Select(x => x.Scope)).FirstOrDefault() is { } unknown)
            {
                return Results.BadRequest(new { error = $"Nothing called '{unknown}' can be copied." });
            }
            if (scopes.Count > 0 && body.Empty == true)
            {
                return Results.BadRequest(new { error = "An empty environment copies no data." });
            }
            // A copy -- its configuration, and whatever data is ticked -- needs a way into the
            // source, as reading it would.
            if (!me.IsSuperAdmin && !(await OpenedByAsync(db, tenantId, me.RequireUserId(), ct)).Contains(source.Id))
            {
                return Results.Forbid();
            }
            // A feature environment (development-feature1) is a branch of its source: it starts as
            // a copy of it, sits beside it and merges back into it.
            var feature = body.Feature == true;
            if (feature && body.Empty == true)
            {
                return Results.BadRequest(new { error = "A feature environment starts as a copy of what it branches from." });
            }

            // ADR 0046: a stage goes into a lane at a position (the front by default); a feature beside
            // what it branched from, in its lane. "service" (before lanes) makes a lane of its own with
            // this as its one stage: the others use it through links.
            var service = body.Service == true;
            if (service && feature)
            {
                return Results.BadRequest(new { error = "An environment is a feature or a service, not both." });
            }
            if (feature && body.Lane is { } askedLane && askedLane != source.Lane)
            {
                return Results.BadRequest(new { error = "A feature environment is in the lane of what it branches from." });
            }
            var lanes = await LanesAsync(db, tenantId, ct);
            EnvironmentLane? newLane = null;
            Guid lane;
            if (feature) lane = source.Lane;
            else if (service)
            {
                if (lanes.Any(l => l.Name == name)) return Results.Conflict(new { error = "The workspace already has a lane of that name." });
                newLane = new EnvironmentLane
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, Name = name, Order = lanes.Max(l => l.Order) + 1,
                    Color = NextColor(lanes.Select(l => l.Color)),
                };
                lane = newLane.Id;
            }
            else
            {
                lane = body.Lane ?? tenantId;
                if (lanes.All(l => l.Id != lane)) return Results.BadRequest(new { error = "There is no lane of that id." });
            }
            var stages = EnvironmentLanes.StagesOf(all, lane);
            var position = feature ? 0 : body.Position ?? 0;
            // Production stays the main lane's last stage; a service lane may take a new live stage.
            var last = lane == tenantId ? stages.Count - 1 : stages.Count;
            if (!feature && (position < 0 || position > last))
            {
                return Results.BadRequest(new { error = lane == tenantId
                    ? "A stage goes before production: its position is from 0 to the number of stages before it."
                    : $"The position is from 0 to {stages.Count}." });
            }
            var previous = !feature && position > 0 ? stages[position - 1] : null;
            var next = !feature && position < stages.Count ? stages[position] : null;
            var created = new TenantEnvironment
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Name = name,
                Order = feature ? source.Order : 0,
                LaneId = lane == tenantId ? null : lane,
                Purpose = feature ? EnvironmentPurpose.Feature : EnvironmentPurpose.Stage,
                ForkedFrom = feature ? source.Id : null,
                // A feature takes what its source does after the branch, so a clash on merging is
                // settled by bringing the source's work in first; a stage takes from the one before it.
                PromotesFrom = feature ? [source.Id] : previous is null ? [] : [previous.Id],
                MergesOwnChangesOnly = body.MergesOwnChangesOnly ?? feature,
                DeleteWhenMerged = feature && body.DeleteWhenMerged == true,
                // A copy is closed until it is complete; an empty one is ready now. In a workspace in
                // git its branch follows (a job, below); made before then, its changes wait as uncommitted.
                ReadyAt = body.Empty == true ? DateTimeOffset.UtcNow : null,
            };
            audit.Declared?.For("environment", created.Id, name).With("from", source.Name).With("copy", scopes);
            using (RlsScope.Tenant(tenantId))
            {
                if (newLane is not null) db.EnvironmentLanes.Add(newLane);
                db.Environments.Add(created);
                if (feature)
                {
                    // What it branched from takes it back: that is the merge.
                    var tracked = await db.Environments.IgnoreTenantFilter().FirstAsync(e => e.TenantId == tenantId && e.Id == source.Id, ct);
                    tracked.PromotesFrom = [.. tracked.PromotesFrom, created.Id];
                }
                else
                {
                    // The next stage takes from the new one in place of the one before it; the lane is renumbered, live = 0.
                    var ids = stages.Select(e => e.Id).ToList();
                    var tracked = await db.Environments.IgnoreTenantFilter().Where(e => e.TenantId == tenantId && ids.Contains(e.Id)).ToListAsync(ct);
                    if (next is not null && tracked.First(e => e.Id == next.Id) is { } after)
                    {
                        after.PromotesFrom = previous is not null && after.PromotesFrom.Contains(previous.Id)
                            ? [.. after.PromotesFrom.Select(p => p == previous.Id ? created.Id : p)]
                            : [.. after.PromotesFrom, created.Id];
                    }
                    var ordered = stages.Select(s => tracked.First(e => e.Id == s.Id)).ToList();
                    ordered.Insert(position, created);
                    for (var i = 0; i < ordered.Count; i++) ordered[i].Order = i - (ordered.Count - 1);
                }
                await db.SaveChangesAsync(ct);
            }
            await exclusive.CommitAsync(ct);
            environments.Evict(tenantId);
            // Its roles and who holds them come from the source, so everyone keeps the access they
            // had there; its configuration follows as a job (a site's repository is pushed;
            // plugins are set up): the environment exists now and fills in over the next moments.
            await members.SeedAsync(created, source, ct);
            if (body.Empty != true || source.HeadCommit is not null)
            {
                await jobs.EnqueueAsync(new JobSpec(
                    EnvironmentJobKinds.Copy, tenantId, new EnvironmentCopyPayload(source.Id, scopes, Empty: body.Empty == true),
                    "jobs.kinds.environmentCopy.title", new { environment = name },
                    RequiredPermission: PlatformPermissions.EnvironmentsManage, MaxAttempts: 1,
                    Lane: body.Empty == true ? JobLanes.Tenant : JobLanes.Copy,
                    LinkPath: "/settings/environments") { EnvironmentId = created.Id }, ct);
            }

            return Results.Created($"/api/admin/environments/{created.Id}", View(created, true));
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentCreated, "environment")
          .Cli("environments.create", "Creates an environment, empty or copied from another (production by default).", CliRisk.Safe, crossEnvironment: true);

        app.MapPatch("/api/admin/environments/{id:guid}", async (
            Guid id, UpdateEnvironmentRequest body, ITenantContext tenant, TenancyDbContext db, EnvironmentStore environments,
            CurrentUser me, IPermissionResolver permissions, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.NotFound();
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            using var rls = RlsScope.Tenant(tenantId);
            var all = await db.Environments.IgnoreTenantFilter().Where(e => e.TenantId == tenantId).ToListAsync(ct);
            var target = all.FirstOrDefault(e => e.Id == id);
            if (target is null) return Results.NotFound();

            if (body.Name is not null)
            {
                var name = body.Name.Trim().ToLowerInvariant();
                if (!IsEnvironmentName(name))
                {
                    return Results.BadRequest(new { error = "The name must be 1-32 lowercase letters, digits or dashes." });
                }
                // Production is what a request naming no environment gets; its name is fixed.
                if (target.IsProduction && name != target.Name)
                {
                    return Results.Conflict(new { error = "The production environment keeps its name." });
                }
                if (all.Any(e => e.Id != id && e.Name == name))
                {
                    return Results.Conflict(new { error = "The workspace already has an environment of that name." });
                }
                if (!target.IsProduction && name != target.Name
                    && await RealmNames.TakenAsync(db, RealmNames.Of(tenant.TenantSlug ?? "", name), ct, except: target.Id))
                {
                    return Results.Conflict(new { error = RealmTaken });
                }
                target.Name = name;
            }
            if (body.Order is { } order)
            {
                // ADR 0046: production stays the main lane's last stage.
                var production = all.Single(e => e.IsProduction);
                if (target.Lane == production.Lane && target.Purpose != EnvironmentPurpose.Feature
                    && (target.IsProduction ? order < all.Where(e => e.Lane == production.Lane && !e.IsProduction && e.Purpose != EnvironmentPurpose.Feature).Select(e => e.Order).DefaultIfEmpty(int.MinValue).Max()
                                            : order >= production.Order))
                {
                    return Results.BadRequest(new { error = "Production stays the last stage of the main lane." });
                }
                target.Order = order;
            }
            if (body.MergesOwnChangesOnly is { } own) target.MergesOwnChangesOnly = own;
            if (body.DeleteWhenMerged is { } delete) target.DeleteWhenMerged = delete && target.ForkedFrom is not null;
            if (body.PromotesFrom is { } sources)
            {
                var ids = all.Select(e => e.Id).ToHashSet();
                if (sources.Any(s => s == id || !ids.Contains(s)))
                {
                    return Results.BadRequest(new { error = "An environment can only be deployed into from another environment of this workspace." });
                }
                // ADR 0046: only from its own lane; what was set across lanes before stays until changed.
                if (EnvironmentLanes.OutsideLane(all, target, sources.Except(target.PromotesFrom)) is not null)
                {
                    return Results.BadRequest(new { error = EnvironmentLanes.CrossLaneRefusal });
                }
                target.PromotesFrom = sources.Distinct().ToList();
            }
            // ADR 0044 GC4.3/4.4: "" clears a pattern; approvals between 0 and 10.
            if (body.BranchSources is { } branches) target.BranchSources = branches.Trim() is { Length: > 0 } b ? b : null;
            if (body.AutoDeployFrom is { } auto) target.AutoDeployFrom = auto.Trim() is { Length: > 0 } a ? a : null;
            if (body.RequiredApprovals is { } approvals)
            {
                if (approvals is < 0 or > 10) return Results.BadRequest(new { error = "Between 0 and 10 approvals." });
                target.RequiredApprovals = approvals;
            }
            audit.Declared?.For("environment", target.Id, target.Name)
                .With("name", target.Name)
                .With("order", target.Order)
                .With("promotes_from", target.PromotesFrom)
                .With("merges_own_changes_only", target.MergesOwnChangesOnly)
                .With("delete_when_merged", target.DeleteWhenMerged)
                .With("branch_sources", target.BranchSources)
                .With("auto_deploy_from", target.AutoDeployFrom)
                .With("required_approvals", target.RequiredApprovals);
            await db.SaveChangesAsync(ct);
            environments.Evict(tenantId);
            return Results.Ok(View(target, true));
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentUpdated, "environment")
          .Cli("environments.update", "Renames or reorders an environment, or changes which may deploy into it.", CliRisk.Safe, crossEnvironment: true);

        app.MapDelete("/api/admin/environments/{id:guid}", async (
            Guid id, ITenantContext tenant, CurrentUser me,
            IPermissionResolver permissions, TenantDeleter deleter, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.NotFound();
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            if (id == tenantId)
            {
                return Results.Conflict(new { error = "The production environment is the workspace; delete the workspace instead." });
            }
            var result = await deleter.DeleteEnvironmentAsync(tenantId, id, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).RequireAuthorization().PermissionExempt(ProductionGate)
          .AuditExempt("TenantDeleter.DeleteEnvironmentAsync records environment.deleted itself, with the manifest of what went.")
          .Cli("environments.delete", "Deletes an environment and everything in it, for good.", CliRisk.Dangerous, crossEnvironment: true);

        // ADR 0046: lanes. A service lane is made with a first stage (POST /api/admin/environments,
        // service: true) or empty here, and filled with stages; the main lane is the workspace's own.
        app.MapPost("/api/admin/environments/lanes", async (
            LaneRequest body, ITenantContext tenant, TenancyDbContext db, CurrentUser me, IPermissionResolver permissions,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var lanes = await LanesAsync(db, tenantId, ct);
            if (LaneName(body.Name) is not { } name) return Results.BadRequest(new { error = "A lane's name is 1-64 characters." });
            if (lanes.Any(l => l.Name == name)) return Results.Conflict(new { error = "The workspace already has a lane of that name." });
            if (body.Color is { } color && !EnvironmentLane.Colors.Contains(color)) return Results.BadRequest(new { error = BadColor });
            var lane = new EnvironmentLane
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Name = name, Order = lanes.Max(l => l.Order) + 1,
                Color = body.Color ?? NextColor(lanes.Select(l => l.Color)),
            };
            audit.Declared?.For("lane", lane.Id, name).With("color", lane.Color);
            using (RlsScope.Tenant(tenantId))
            {
                db.EnvironmentLanes.Add(lane);
                await db.SaveChangesAsync(ct);
            }
            return Results.Created($"/api/admin/environments/lanes/{lane.Id}", LaneView(lane));
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentLaneCreated, "lane")
          .Cli("environments.lanes.create", "Adds a lane (a service's own stages) to the workspace; add its stages with environments.create.", CliRisk.Safe, crossEnvironment: true);

        // ADR 0048: switching environments on names the workspace's service line, and its repository
        // ("default" until now) takes the name. The first stage is created next, as any other.
        app.MapPost("/api/admin/environments/enable", async (
            EnableRequest body, ITenantContext tenant, TenancyDbContext db, EnvironmentStore environments, CurrentUser me,
            IPermissionResolver permissions, IAuditRecorder audit, Dcms.AdminApi.Environments.Config.ConfigRepository repos, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            if (LaneName(body.Name) is not { } name) return Results.BadRequest(new { error = "A service line's name is 1-64 characters." });
            environments.Evict(tenantId);
            if ((await environments.ListAsync(tenantId, ct)).Count > 1)
            {
                return Results.Conflict(new { error = "This workspace has environments already; rename its lane instead." });
            }
            using var rls = RlsScope.Tenant(tenantId);
            var workspace = await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId.ToString(), ct);
            var lane = await db.EnvironmentLanes.IgnoreTenantFilter().FirstOrDefaultAsync(l => l.TenantId == tenantId && l.Id == tenantId, ct);
            if (lane is null)
            {
                lane = new EnvironmentLane { Id = tenantId, TenantId = tenantId, Order = 0 };
                db.EnvironmentLanes.Add(lane);
            }
            lane.RepoFullName ??= workspace.ConfigRepoFullName;
            try
            {
                await repos.RenameLaneAsync(workspace, lane, Dcms.AdminApi.Environments.Config.LaneRepos.Slug(name), ct);
            }
            catch (Dcms.AdminApi.Environments.EnvironmentMigrationException ex) when (ex.Key == "environments.errors.laneRepoTaken")
            {
                return Results.Conflict(new { error = $"The workspace already has a repository named {ex.Detail}; pick another name." });
            }
            lane.Name = name;
            lane.RepoFullName = workspace.ConfigRepoFullName; // the main lane's is the workspace's
            audit.Declared?.For("lane", lane.Id, name).With("repository", lane.RepoFullName);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { lane = LaneView(lane), repository = lane.RepoFullName });
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentsEnabled, "lane")
          .Cli("environments.enable", "Switches environments on: names the workspace's service line (its repository takes the name); then add its first stage with environments.create.", CliRisk.Safe, crossEnvironment: true);

        app.MapPatch("/api/admin/environments/lanes/{id:guid}", async (
            Guid id, LaneRequest body, ITenantContext tenant, TenancyDbContext db, CurrentUser me, IPermissionResolver permissions,
            IAuditRecorder audit, Dcms.AdminApi.Environments.Config.ConfigRepository repos, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            using var rls = RlsScope.Tenant(tenantId);
            var lanes = await db.EnvironmentLanes.IgnoreTenantFilter().Where(l => l.TenantId == tenantId).ToListAsync(ct);
            if (lanes.FirstOrDefault(l => l.Id == id) is not { } lane) return Results.NotFound();
            if (body.Name is not null)
            {
                if (LaneName(body.Name) is not { } name) return Results.BadRequest(new { error = "A lane's name is 1-64 characters." });
                if (lanes.Any(l => l.Id != id && l.Name == name)) return Results.Conflict(new { error = "The workspace already has a lane of that name." });
                // ADR 0048: its repository follows (Forgejo redirects the old address); the main
                // lane's keeps "default" until environments are switched on.
                if (lane.RepoFullName is { } repo && Dcms.AdminApi.Environments.Config.LaneRepos.ShortName(repo) != Dcms.AdminApi.Environments.Config.LaneRepos.Default
                    && await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct) is { } workspace)
                {
                    try
                    {
                        await repos.RenameLaneAsync(workspace, lane, Dcms.AdminApi.Environments.Config.LaneRepos.Slug(name), ct);
                    }
                    catch (Dcms.AdminApi.Environments.EnvironmentMigrationException ex) when (ex.Key == "environments.errors.laneRepoTaken")
                    {
                        return Results.Conflict(new { error = $"The workspace already has a repository named {ex.Detail}; pick another name." });
                    }
                }
                lane.Name = name;
            }
            if (body.Color is { } color)
            {
                if (!EnvironmentLane.Colors.Contains(color)) return Results.BadRequest(new { error = BadColor });
                lane.Color = color;
            }
            // The main lane stays first.
            if (body.Order is { } order && !lane.IsMain) lane.Order = Math.Max(1, order);
            audit.Declared?.For("lane", lane.Id, lane.Name).With("name", lane.Name).With("color", lane.Color).With("order", lane.Order);
            await db.SaveChangesAsync(ct);
            return Results.Ok(LaneView(lane));
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentLaneUpdated, "lane")
          .Cli("environments.lanes.update", "Renames, recolours or reorders a lane.", CliRisk.Safe, crossEnvironment: true);

        // ADR 0049: a lane's stages in another order, and the route deployments take through them.
        app.MapGet("/api/admin/environments/lanes/{id:guid}/stages/preview", async (
            Guid id, Guid[] stages, ITenantContext tenant, TenancyDbContext db, EnvironmentStore environments, CurrentUser me, IPermissionResolver permissions, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var all = await environments.ListAsync(tenantId, ct);
            var before = EnvironmentLanes.StagesOf(all, id);
            if (OrderRefusal(before, stages) is { } refusal) return Results.BadRequest(new { error = refusal });
            string[] Names(IEnumerable<Guid> ids) => [.. all.Where(e => ids.Contains(e.Id)).Select(e => e.Name)];
            var routes = EnvironmentLanes.Reorder(all, id, stages);
            var solutions = await RouteSolutionsAsync(db, routes, save: false, ct);
            return Results.Ok(new
            {
                stages = routes.Select(r => new
                {
                    id = r.Stage.Id, name = r.Stage.Name, before = Names(r.Stage.PromotesFrom), after = Names(r.PromotesFrom),
                    auto = r.AutoDeployFrom == r.Stage.AutoDeployFrom ? null : new { before = r.Stage.AutoDeployFrom, after = r.AutoDeployFrom },
                }),
                // Solutions with a pipeline of their own, which follows too.
                solutions = await db.Solutions.IgnoreTenantFilter().AsNoTracking()
                    .Where(s => s.TenantId == tenantId && solutions.Contains(s.Id)).OrderBy(s => s.DisplayName).Select(s => s.DisplayName).ToListAsync(ct),
                // Links from other lanes pair with stages by their distance from the live one.
                live = before[^1].Id == routes[^1].Stage.Id ? null : new { before = before[^1].Name, after = routes[^1].Stage.Name },
            });
        }).RequireAuthorization().PermissionExempt(ProductionGate)
          .Cli("environments.lanes.preview-stages", "What putting a lane's stages in another order changes: where each takes deployments from, and which is live.", CliRisk.Read, crossEnvironment: true);

        app.MapPut("/api/admin/environments/lanes/{id:guid}/stages", async (
            Guid id, OrderRequest body, ITenantContext tenant, TenancyDbContext db, EnvironmentStore environments, CurrentUser me,
            IPermissionResolver permissions, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            using var rls = RlsScope.Tenant(tenantId);
            await using var exclusive = await db.Database.BeginExclusiveAsync($"environments:{tenantId}", ct);
            var all = await db.Environments.IgnoreTenantFilter().Where(e => e.TenantId == tenantId).ToListAsync(ct);
            var order = body.Ids ?? [];
            if (OrderRefusal(EnvironmentLanes.StagesOf(all, id), order) is { } refusal) return Results.BadRequest(new { error = refusal });
            var routes = EnvironmentLanes.Reorder(all, id, order);
            foreach (var route in routes)
            {
                (route.Stage.Order, route.Stage.PromotesFrom, route.Stage.AutoDeployFrom) = (route.Order, route.PromotesFrom, route.AutoDeployFrom);
            }
            audit.Declared?.For("lane", id, (await db.EnvironmentLanes.IgnoreTenantFilter().FirstOrDefaultAsync(l => l.TenantId == tenantId && l.Id == id, ct))?.Name)
                .With("stages", routes.Select(r => r.Stage.Name).ToList());
            await db.SaveChangesAsync(ct);
            await RouteSolutionsAsync(db, routes, save: true, ct);
            await exclusive.CommitAsync(ct);
            environments.Evict(tenantId);
            return Results.NoContent();
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentLaneStagesReordered, "lane")
          .Cli("environments.lanes.order-stages", "Puts a lane's stages in another order (all of them, front first); each then takes deployments from the one before it, in every solution's pipeline too.", CliRisk.Dangerous, crossEnvironment: true);

        app.MapPut("/api/admin/environments/lanes/order", async (
            OrderRequest body, ITenantContext tenant, TenancyDbContext db, CurrentUser me,
            IPermissionResolver permissions, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            using var rls = RlsScope.Tenant(tenantId);
            await using var exclusive = await db.Database.BeginExclusiveAsync($"environments:{tenantId}", ct);
            var lanes = await db.EnvironmentLanes.IgnoreTenantFilter().Where(l => l.TenantId == tenantId).ToListAsync(ct);
            // The main lane stays first, named or not.
            var order = (body.Ids ?? []).Where(l => l != tenantId).ToList();
            var services = lanes.Where(l => !l.IsMain).ToDictionary(l => l.Id);
            if (order.Count != services.Count || !services.Keys.ToHashSet().SetEquals(order))
            {
                return Results.BadRequest(new { error = "Name every service lane of the workspace once, in the order wanted." });
            }
            for (var i = 0; i < order.Count; i++) services[order[i]].Order = i + 1;
            audit.Declared?.For("lane", tenantId, "lanes").With("order", order.Select(l => services[l].Name).ToList());
            await db.SaveChangesAsync(ct);
            await exclusive.CommitAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentLanesReordered, "lane")
          .Cli("environments.lanes.order", "Puts the service lanes in another order (all of them); the main lane stays first.", CliRisk.Safe, crossEnvironment: true);

        app.MapDelete("/api/admin/environments/lanes/{id:guid}", async (
            Guid id, ITenantContext tenant, TenancyDbContext db, EnvironmentStore environments, CurrentUser me,
            IPermissionResolver permissions, IAuditRecorder audit, Dcms.AdminApi.Environments.Config.ConfigRepository repos, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            if (id == tenantId) return Results.Conflict(new { error = "The main lane is the workspace's own; it is not deleted." });
            using var rls = RlsScope.Tenant(tenantId);
            if (await db.EnvironmentLanes.IgnoreTenantFilter().FirstOrDefaultAsync(l => l.TenantId == tenantId && l.Id == id, ct) is not { } lane)
            {
                return Results.NotFound();
            }
            environments.Evict(tenantId);
            if ((await environments.ListAsync(tenantId, ct)).Any(e => e.LaneId == id))
            {
                return Results.Conflict(new { error = "The lane still has environments: delete them first." });
            }
            audit.Declared?.For("lane", lane.Id, lane.Name);
            db.EnvironmentLanes.Remove(lane);
            await db.SaveChangesAsync(ct);
            // Its repository held only its own environments' branches (ADR 0048), all gone now.
            if (lane.RepoFullName is { } repo) await repos.DeleteRepoAsync(repo, ct);
            return Results.NoContent();
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentLaneDeleted, "lane")
          .Cli("environments.lanes.delete", "Deletes an empty lane.", CliRisk.Safe, crossEnvironment: true);

        // ADR 0044 GC4.5: which configuration branches get a preview environment of their own.
        app.MapPut("/api/admin/environments/git/preview-branches", async (
            PreviewBranchesRequest body, ITenantContext tenant, CurrentUser me, IPermissionResolver permissions,
            TenancyDbContext db, AuditScope audit, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var patterns = string.IsNullOrWhiteSpace(body.Patterns) ? null : body.Patterns.Trim();
            if (patterns is { Length: > 500 }) return Results.BadRequest(new { error = "At most 500 characters of branch patterns." });
            var row = await db.Tenants.FirstAsync(t => t.Id == tenantId.ToString(), ct);
            audit.Declared?.For("workspace", tenantId, row.Identifier).With("previewBranches", patterns).With("previous", row.PreviewBranches);
            row.PreviewBranches = patterns;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { previewBranches = patterns });
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.PreviewBranchesChanged, "workspace")
          .Cli("environments.preview-branches", "Sets which configuration branches (comma-separated globs, e.g. feature/*) get a preview environment; empty turns previews off.", CliRisk.Safe, crossEnvironment: true);

        // ADR 0044 GC5.1/5.2: which published content goes into git with the configuration.
        app.MapPut("/api/admin/environments/git/content", async (
            PreviewBranchesRequest body, ITenantContext tenant, CurrentUser me, IPermissionResolver permissions,
            TenancyDbContext db, Dcms.Shared.Data.Cms.CmsDbContext cms, AuditScope audit, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var patterns = string.IsNullOrWhiteSpace(body.Patterns) ? null : body.Patterns.Trim();
            if (patterns is { Length: > 500 }) return Results.BadRequest(new { error = "At most 500 characters of app/type patterns." });
            var row = await db.Tenants.FirstAsync(t => t.Id == tenantId.ToString(), ct);
            audit.Declared?.For("workspace", tenantId, row.Identifier).With("contentInGit", patterns).With("previous", row.ContentInGit);
            row.ContentInGit = patterns;
            await db.SaveChangesAsync(ct);
            // What that brings into git here, per app and type; a type past the guard is better left out.
            const int guard = 500;
            var slugs = await cms.PluginInstances.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Slug, ct);
            var counts = (await cms.ContentItems.AsNoTracking().Where(c => c.PublishedVersionId != null)
                    .GroupBy(c => new { c.PluginInstanceId, c.ContentType }).Select(g => new { g.Key.PluginInstanceId, g.Key.ContentType, Count = g.Count() })
                    .ToListAsync(ct))
                .Where(c => slugs.ContainsKey(c.PluginInstanceId))
                .Select(c => new { type = $"{slugs[c.PluginInstanceId]}/{c.ContentType}", count = c.Count })
                .Where(c => Dcms.AdminApi.Environments.Config.BranchPatterns.Matches(patterns, c.type))
                .OrderBy(c => c.type, StringComparer.Ordinal).ToList();
            return Results.Ok(new
            {
                contentInGit = patterns, types = counts,
                warnings = counts.Where(c => c.count > guard).Select(c => $"{c.type} has {c.count} published items; git holds one file each.").ToList(),
            });
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.ContentInGitChanged, "workspace")
          .Cli("environments.content-in-git", "Sets which published content goes into git with the configuration (comma-separated app/type globs, e.g. blog/post); empty keeps content out.", CliRisk.Safe, crossEnvironment: true);

        // ADR 0044 GC1.3: the workspace's configuration moving into its configuration repository.
        app.MapGet("/api/admin/environments/git/convert", async (
            ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, EnvironmentMigrator migrator,
            Dcms.AdminApi.Environments.Config.ConfigRepository repository, Dcms.AdminApi.Sites.Git.SiteGitService git, TenancyDbContext db, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var row = await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId.ToString(), ct);
            var urls = row.ConfigRepoFullName is { } full && git.Enabled ? git.CloneUrls(full) : default;
            var plan = await migrator.PlanConversionAsync(tenantId, ct);
            var blockers = repository.Enabled ? plan.Blockers : [.. plan.Blockers, "git is not configured on this platform"];
            // ADR 0048: each lane's own repository; one not split off yet still shares the workspace's.
            var lanes = (await LanesAsync(db, tenantId, ct)).Select(l =>
            {
                var repo = l.RepoFullName ?? row.ConfigRepoFullName;
                var lane = repo is not null && git.Enabled ? git.CloneUrls(repo) : default;
                return new { id = l.Id, name = l.Name, main = l.IsMain, repository = repo, cloneUrl = lane.Http, sshUrl = lane.Ssh };
            }).ToList();
            return Results.Ok(new { convertedAt = row.GitConfigAt, repository = row.ConfigRepoFullName, previewBranches = row.PreviewBranches, contentInGit = row.ContentInGit, cloneUrl = urls.Http, sshUrl = urls.Ssh, blockers, environments = plan.Environments, lanes });
        }).RequireAuthorization().PermissionExempt(ProductionGate)
          .Cli("environments.git-convert-plan", "Whether the workspace's configuration can move into git, and each environment's branch and what it still offers.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/environments/git/convert", async (
            ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var job = await jobs.EnqueueAsync(new JobSpec(
                EnvironmentJobKinds.GitConvert, tenantId, new EnvironmentGitConvertPayload(me.UserId),
                "jobs.kinds.environmentGitConvert.title",
                RequiredPermission: PlatformPermissions.EnvironmentsManage, MaxAttempts: 1,
                LinkPath: "/settings/environments"), ct);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequireAuthorization().PermissionExempt(ProductionGate)
          .AuditExempt("Queues a job; the job records the conversion when it is done.")
          .Cli("environments.git-convert", "Moves the workspace's configuration into its git repository, one branch per environment.", CliRisk.Dangerous, crossEnvironment: true);

        // ADR 0044 GC3.5: one repository per site and Functions app, shared by every environment.
        app.MapGet("/api/admin/environments/git/unify-code", async (
            ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, TenancyDbContext db, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var row = await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId.ToString(), ct);
            return Results.Ok(new { unifiedAt = row.CodeReposUnifiedAt });
        }).RequireAuthorization().PermissionExempt(ProductionGate)
          .Cli("environments.unify-code-status", "Whether each site's and Functions app's code is already one repository shared by every environment.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/environments/git/unify-code", async (
            ITenantContext tenant, CurrentUser me, IPermissionResolver permissions, IJobQueue jobs, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId) return Results.BadRequest(new { error = "Select a workspace first." });
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            var job = await jobs.EnqueueAsync(new JobSpec(
                EnvironmentJobKinds.UnifyCode, tenantId, new CodeUnifyPayload(me.UserId),
                "jobs.kinds.codeUnify.title",
                RequiredPermission: PlatformPermissions.EnvironmentsManage, MaxAttempts: 1,
                LinkPath: "/settings/environments"), ct);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequireAuthorization().PermissionExempt(ProductionGate)
          .AuditExempt("Queues a job; the job records the change when it is done.")
          .Cli("environments.unify-code", "Makes each site's and Functions app's per-environment repositories one, shared by every environment (environments become its branches).", CliRisk.Dangerous, crossEnvironment: true);

        // Who owns each kind of configuration in an environment, or one item of it (ADR 0026).
        app.MapGet("/api/admin/environments/{id:guid}/policies", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db, CancellationToken ct) =>
        {
            if (await TargetAsync(environments, tenant, id, ct) is not { } target) return Results.NotFound();
            using var rls = target.Scope();
            var policies = await db.EnvironmentPolicies.IgnoreTenantFilter().AsNoTracking()
                .Where(p => p.TenantId == target.TenantId && p.EnvironmentId == target.Id)
                .Select(p => new { kind = p.Kind, itemKey = p.ItemKey, mode = p.Mode.ToString() })
                .ToListAsync(ct);
            return Results.Ok(policies);
        }).RequireAuthorization()
          .Cli("environments.locks", "An environment's locks: per kind of configuration, edited here or left to deployments.", CliRisk.Read, crossEnvironment: true);

        // Replaces the environment's policies with the given set; anything left out is Mixed.
        app.MapPut("/api/admin/environments/{id:guid}/policies", async (
            Guid id, List<PolicyRequest> body, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db, CurrentUser me,
            IPermissionResolver permissions, Dcms.AdminApi.Sites.Git.SiteGitService git, Dcms.Shared.Data.Sites.SitesDbContext sites,
            Dcms.Shared.Data.Cms.CmsDbContext cms, Dcms.AdminApi.Sites.Git.RepoAccessReconciler access, IAuditRecorder audit, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (await TargetAsync(environments, tenant, id, ct) is not { } target) return Results.NotFound();
            if (!await CanManageAsync(target.TenantId, me, permissions, ct)) return Results.Forbid();
            var wanted = new List<EnvironmentPolicy>();
            foreach (var p in body)
            {
                if (string.IsNullOrWhiteSpace(p.Kind) || p.Kind.Length > 64 || p.ItemKey?.Length > 256
                    || !Enum.TryParse<EnvironmentOwnership>(p.Mode, ignoreCase: true, out var mode))
                {
                    return Results.BadRequest(new { error = "Each policy names a kind and a mode (mixed, local or managed)." });
                }
                if (mode != EnvironmentOwnership.Mixed && wanted.All(w => w.Kind != p.Kind || w.ItemKey != p.ItemKey))
                {
                    wanted.Add(new EnvironmentPolicy
                    {
                        Id = Guid.NewGuid(), TenantId = target.TenantId, EnvironmentId = target.Id, Kind = p.Kind, ItemKey = p.ItemKey, Mode = mode,
                    });
                }
            }

            using (target.Scope())
            {
                db.EnvironmentPolicies.RemoveRange(await db.EnvironmentPolicies.IgnoreTenantFilter()
                    .Where(p => p.TenantId == target.TenantId && p.EnvironmentId == target.Id).ToListAsync(ct));
                db.EnvironmentPolicies.AddRange(wanted);
                audit.Declared?.For("environment", target.Id, target.Name).With("policies", wanted.Select(w => $"{w.Kind}/{w.ItemKey ?? "*"}={w.Mode}"));
                await db.SaveChangesAsync(ct);

                // A site left to deployments takes code from them only, at the git server too.
                var unprotected = new List<string>();
                if (git.Enabled)
                {
                    var repos = (await sites.Sites.IgnoreTenantFilter().AsNoTracking()
                            .Where(s => s.TenantId == target.TenantId && s.GitRepoFullName != null).ToListAsync(ct))
                        .Select(s => (Repo: s.GitRepoFullName!, Kind: "sites", Key: s.KeyAcrossEnvironments, Branch: s.GitReleaseBranch))
                        .ToList();
                    // A plugin's repository (ADR 0029) is deployed by the plugin's own kind (its id), keyed by instance slug.
                    var bindings = await sites.RepoBindings.IgnoreTenantFilter().AsNoTracking()
                        .Where(b => b.TenantId == target.TenantId).ToListAsync(ct);
                    var instanceIds = bindings.Select(b => b.InstanceId).ToList();
                    var slugs = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
                        .Where(p => p.TenantId == target.TenantId && instanceIds.Contains(p.Id))
                        .ToDictionaryAsync(p => p.Id, p => p.Slug, ct);
                    repos.AddRange(bindings.Where(b => slugs.ContainsKey(b.InstanceId))
                        .Select(b => (Repo: b.RepoFullName, Kind: b.PluginId, Key: slugs[b.InstanceId], Branch: b.ReleaseBranch)));
                    var pluginRepos = bindings.Select(b => b.RepoFullName).ToHashSet();
                    foreach (var (repo, kind, key, branch) in repos)
                    {
                        // A plugin's release takes pushes from the platform only, managed or not:
                        // its editors may push their own git, and merging into release is a publish.
                        var locked = pluginRepos.Contains(repo)
                                     || EnvironmentPolicies.Ownership(wanted, kind, key) == EnvironmentOwnership.Managed;
                        try
                        {
                            // A branch an environment builds from in a repository environments share is the
                            // platform's alone, always: another environment's editors have write there.
                            var shared = await Dcms.AdminApi.Sites.Git.SharedRepoBranches.IsSharedAsync(sites, repo, ct);
                            if (locked || shared)
                            {
                                await using var exclusive = await access.ExclusiveAsync(target.TenantId, ct);
                                await git.LockReleaseAsync(repo, locked: true, ct, branch);
                            }
                            // Left to people again: to those who may publish, never open to every editor.
                            else await access.ReconcileRepoAsync(target.TenantId, repo, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Whatever it was, the repositories after it are still locked and this one is named.
                            logs.CreateLogger("Environments").LogWarning(ex, "Could not set release protection on {Repo}.", repo);
                            unprotected.Add(repo);
                        }
                    }
                }
                if (unprotected.Count > 0)
                {
                    // Not quietly: the policy says only deployments push here, and git does not yet agree.
                    return Results.Json(new
                    {
                        error = "The policy is saved, but the git server did not take it for these repositories. Save again to retry.",
                        repositories = unprotected,
                    }, statusCode: StatusCodes.Status502BadGateway);
                }
            }
            return Results.NoContent();
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentPoliciesChanged, "environment")
          .Cli("environments.set-locks", "Replaces an environment's locks (send the whole list back changed).", CliRisk.Dangerous, crossEnvironment: true);

        // Links (ADR 0026, 0028): this environment using another's resource, within the workspace --
        // an app's /api, sign-in, contract operations, or Dynamic Apps tables.
        app.MapGet("/api/admin/environments/{id:guid}/links", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db, CancellationToken ct) =>
        {
            if (await TargetAsync(environments, tenant, id, ct) is not { } target) return Results.NotFound();
            using var rls = target.Scope();
            return Results.Ok(await db.EnvironmentLinks.IgnoreTenantFilter().AsNoTracking()
                .Where(l => l.TenantId == target.TenantId && l.EnvironmentId == target.Id)
                .Select(l => new { id = l.Id, kind = l.Kind, targetEnvironmentId = l.TargetEnvironmentId, targetKey = l.TargetKey, access = l.Access.ToString(), grants = l.Grants })
                .ToListAsync(ct));
        }).RequireAuthorization()
          .Cli("environments.links", "An environment's links to another's tables.", CliRisk.Read, humanOnly: true);

        // ADR 0045: the link references bound here, each a name a link's configuration uses for the
        // environment it points at, so one link means each stage's own service.
        app.MapGet("/api/admin/environments/{id:guid}/link-references", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, CancellationToken ct) =>
            await TargetAsync(environments, tenant, id, ct) is { } target ? Results.Ok(target.LinkReferences()) : Results.NotFound())
          .RequireAuthorization()
          .Cli("environments.link-references", "The link references bound in an environment: each name and the environment it points at.", CliRisk.Read, crossEnvironment: true);

        app.MapPut("/api/admin/environments/{id:guid}/link-references", async (
            Guid id, Dictionary<string, Guid> body, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db,
            CurrentUser me, IPermissionResolver permissions, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (await TargetAsync(environments, tenant, id, ct) is not { } target) return Results.NotFound();
            // Who links what is decided in production, as for links themselves.
            if (!await CanManageAsync(target.TenantId, me, permissions, ct)) return Results.Forbid();
            var ids = (await environments.ListAsync(target.TenantId, ct)).Select(e => e.Id).ToHashSet();
            if (body.Count > 100 || body.Any(r => !IsEnvironmentName(r.Key) || !ids.Contains(r.Value) || r.Value == target.Id))
            {
                return Results.BadRequest(new { error = "Each reference is a name (lowercase letters, digits, dashes) bound to another environment of this workspace." });
            }
            using var rls = RlsScope.Tenant(target.TenantId);
            var row = await db.Environments.IgnoreTenantFilter().FirstAsync(e => e.TenantId == target.TenantId && e.Id == target.Id, ct);
            row.LinkReferencesJson = body.Count == 0 ? null : JsonSerializer.Serialize(new SortedDictionary<string, Guid>(body, StringComparer.Ordinal));
            await db.SaveChangesAsync(ct);
            environments.Evict(target.TenantId);
            audit.Declared?.For("environment", target.Id, target.Name).With("references", body);
            return Results.Ok(body);
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentLinkReferencesChanged, "environment")
          .Cli("environments.bind-link-references", "Binds an environment's link references, each name to the environment it points at.", CliRisk.Safe, crossEnvironment: true);

        // What another environment can use from this one through a link: every enabled app -- its
        // address (app links), operations (contracts links) and tables (tables links), as the grants
        // that name them -- so a link is picked from what is really there.
        app.MapGet("/api/admin/environments/{id:guid}/offers", async (
            Guid id, ITenantContext tenant, EnvironmentStore environments, Dcms.Shared.Data.Cms.CmsDbContext cms,
            Dcms.PluginSdk.Runtime.PluginRegistry registry, IEnumerable<IEnvironmentLinkTables> linkTables, CancellationToken ct) =>
        {
            if (await TargetAsync(environments, tenant, id, ct) is not { } target) return Results.NotFound();
            using var rls = target.Scope();
            var instances = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
                .Where(p => p.TenantId == target.TenantId && p.Enabled).OrderBy(p => p.Slug)
                .Select(p => new { p.Id, p.Slug, p.Name, p.PluginId }).ToListAsync(ct);
            var offers = new List<object>();
            foreach (var i in instances)
            {
                var operations = EnvironmentLinkRules.Operations(registry, i.PluginId)
                    .Select(o => new { grant = o.Grant, risk = o.Risk.ToString().ToLowerInvariant(), description = o.Description }).ToList();
                var tables = linkTables.FirstOrDefault(t => t.PluginId == i.PluginId) is { } provider
                    ? await provider.TablesAsync(target.TenantId, i.Id, ct)
                    : [];
                offers.Add(new { slug = i.Slug, name = i.Name, pluginId = i.PluginId, operations, tables });
            }
            return Results.Ok(offers);
        }).RequireAuthorization()
          .Cli("environments.offers", "What another environment offers to link.", CliRisk.Read, humanOnly: true);

        app.MapPost("/api/admin/environments/{id:guid}/links", async (
            Guid id, LinkRequest body, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db,
            Dcms.Shared.Data.Cms.CmsDbContext cms, CurrentUser me, IPermissionResolver permissions,
            Dcms.Shared.Caching.ICacheService cache, IAuditRecorder audit, IEnumerable<IEnvironmentLinksObserver> observers,
            Dcms.PluginSdk.Runtime.PluginRegistry registry, IEnumerable<IEnvironmentLinkTables> linkTables, CancellationToken ct) =>
        {
            if (await TargetAsync(environments, tenant, id, ct) is not { } consumer) return Results.NotFound();
            var tenantId = consumer.TenantId;
            if (!await CanManageAsync(tenantId, me, permissions, ct)) return Results.Forbid();
            if (await environments.GetAsync(tenantId, body.TargetEnvironmentId, ct) is not { } provider)
            {
                return Results.BadRequest(new { error = "A link names another environment of this workspace." });
            }
            var (link, refused) = await EnvironmentLinkRules.CheckAsync(db, cms, registry, linkTables, consumer, provider,
                body.Kind, body.TargetKey, body.Access, body.Grants, existing: null, ct);
            if (refused is not null)
            {
                return refused.Conflict ? Results.Conflict(new { error = refused.Error }) : Results.BadRequest(new { error = refused.Error });
            }
            using var scope = consumer.Scope();
            var row = new EnvironmentLink
            {
                Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = consumer.Id, TargetEnvironmentId = provider.Id, Kind = link!.Kind,
                TargetKey = link.TargetKey, Access = link.Access, Grants = link.Grants,
            };
            db.EnvironmentLinks.Add(row);
            audit.Declared?.For("environment_link", row.Id, row.TargetKey).With("environment", consumer.Name)
                .With("target", provider.Name).With("access", row.Access.ToString()).With("grants", row.Grants);
            await db.SaveChangesAsync(ct);
            await cache.RemoveAsync(EnvironmentLinkKinds.CacheKey(consumer.Id), ct);
            foreach (var observer in observers) await observer.LinkChangedAsync(tenantId, consumer.Id, provider.Id, row.Kind, ct);
            return Results.Created($"/api/admin/environments/{id}/links/{row.Id}", new { id = row.Id });
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentLinkCreated, "environment_link")
          .Cli("environments.link", "Links another environment's tables into this one.", CliRisk.Dangerous, humanOnly: true);

        app.MapDelete("/api/admin/environments/{id:guid}/links/{linkId:guid}", async (
            Guid id, Guid linkId, ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db, CurrentUser me,
            IPermissionResolver permissions, Dcms.Shared.Caching.ICacheService cache, IAuditRecorder audit,
            IEnumerable<IEnvironmentLinksObserver> observers, CancellationToken ct) =>
        {
            if (await TargetAsync(environments, tenant, id, ct) is not { } consumer) return Results.NotFound();
            if (!await CanManageAsync(consumer.TenantId, me, permissions, ct)) return Results.Forbid();
            using var rls = consumer.Scope();
            var link = await db.EnvironmentLinks.IgnoreTenantFilter()
                .FirstOrDefaultAsync(l => l.TenantId == consumer.TenantId && l.EnvironmentId == consumer.Id && l.Id == linkId, ct);
            if (link is null) return Results.NotFound();
            db.EnvironmentLinks.Remove(link);
            audit.Declared?.For("environment_link", link.Id, link.TargetKey).With("environment", consumer.Name);
            await db.SaveChangesAsync(ct);
            await cache.RemoveAsync(EnvironmentLinkKinds.CacheKey(consumer.Id), ct);
            foreach (var observer in observers) await observer.LinkChangedAsync(consumer.TenantId, consumer.Id, link.TargetEnvironmentId, link.Kind, ct);
            return Results.NoContent();
        }).RequireAuthorization().PermissionExempt(ProductionGate).WithAudit(AuditActions.EnvironmentLinkDeleted, "environment_link")
          .Cli("environments.unlink", "Removes an environment link.", CliRisk.Dangerous, humanOnly: true);

        return app;
    }

    /// <summary>The workspace's lanes, the main lane first (ADR 0046).</summary>
    private static async Task<List<EnvironmentLane>> LanesAsync(TenancyDbContext db, Guid tenantId, CancellationToken ct)
    {
        // rls: request tenant -- lanes are the workspace's, named by tenant.
        using var rls = RlsScope.Tenant(tenantId);
        return await db.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking().Where(l => l.TenantId == tenantId)
            .OrderBy(l => l.Order).ThenBy(l => l.Name).ToListAsync(ct);
    }

    private const string BadColor = "The colour is one of harbor, lagoon, ochre, heath, fern, slate.";

    private static string? LaneName(string? name) => name?.Trim() is { Length: >= 1 and <= 64 } n ? n : null;

    private static object LaneView(EnvironmentLane l) => new { id = l.Id, name = l.Name, color = l.Color, order = l.Order, isMain = l.IsMain };

    /// <summary>The first colour no lane has yet, else the one fewest have.</summary>
    private static string NextColor(IEnumerable<string> taken)
    {
        var counts = taken.GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        return EnvironmentLane.Colors.OrderBy(c => counts.GetValueOrDefault(c)).ThenBy(c => Array.IndexOf(EnvironmentLane.Colors, c)).First();
    }

    private static object View(TenantEnvironment e, bool isMember) => new
    {
        id = e.Id,
        name = e.Name,
        order = e.Order,
        purpose = e.Purpose.ToString().ToLowerInvariant(),
        isProduction = e.IsProduction,
        laneId = e.Lane,
        promotesFrom = e.PromotesFrom,
        forkedFrom = e.ForkedFrom,
        ready = e.IsReady,
        // The steps name what is being copied (roles, sites): only for someone who can open it.
        setup = isMember && e.SetupJson is { } setup ? JsonSerializer.Deserialize<List<SetupStep>>(setup, EnvironmentSetupLog.Json) : null,
        mergesOwnChangesOnly = e.MergesOwnChangesOnly,
        deleteWhenMerged = e.DeleteWhenMerged,
        // ADR 0044: the branch of the configuration repository it follows, once held in git.
        branch = e.HeadCommit is null ? null : e.BranchName,
        headCommit = e.HeadCommit,
        branchSources = e.BranchSources,
        autoDeployFrom = e.AutoDeployFrom,
        requiredApprovals = e.RequiredApprovals,
        isMember,
    };

    private static async Task<TenantEnvironment?> TargetAsync(EnvironmentStore environments, ITenantContext tenant, Guid id, CancellationToken ct) =>
        tenant.TenantId is { } tenantId ? await environments.GetAsync(tenantId, id, ct) : null;

    /// <summary>The environments the user holds a role in.</summary>
    private static async Task<HashSet<Guid>> OpenedByAsync(TenancyDbContext db, Guid tenantId, Guid userId, CancellationToken ct)
    {
        // rls: platform -- the caller's own role assignments in every environment of this tenant,
        // named by tenant and user.
        using var rls = RlsScope.Platform();
        return (await db.MemberRoles.IgnoreQueryFilters()
                .Where(r => r.TenantId == tenantId
                            && db.Memberships.IgnoreQueryFilters().Any(m => m.Id == r.MembershipId && m.TenantId == tenantId && m.UserId == userId))
                .Select(r => r.EnvironmentId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
    }

    /// <summary>environments:manage, held in production.</summary>
    internal static async Task<bool> CanManageAsync(
        Guid tenantId, CurrentUser me, IPermissionResolver permissions, CancellationToken ct)
    {
        if (me.IsSuperAdmin) return true;
        if (me.UserId is not { } userId) return false;
        using var production = RlsScope.Environment(tenantId, tenantId);
        return (await permissions.GetPermissionsAsync(tenantId, userId, ct)).Contains(PlatformPermissions.EnvironmentsManage);
    }

    // The gate the endpoint table cannot see: environments:manage held in production, not in the
    // environment the request names.
    private const string ProductionGate = "environments:manage in the production environment, checked in the handler (CanManageAsync).";


    private const string RealmTaken = "Another workspace signs its users in under that name already: choose another name.";

    /// <summary>Why a lane's stages cannot be put in this order, or null.</summary>
    /// <summary>
    /// The solutions installed in a lane's stages follow its new order in their own pipelines (ADR 0045):
    /// each takes from the nearest stage before that has it. Answers those that change.
    /// </summary>
    private static async Task<List<Guid>> RouteSolutionsAsync(TenancyDbContext db, List<StageRoute> routes, bool save, CancellationToken ct)
    {
        // Row security shows each environment only its own installs: read, and saved, in each one's scope.
        var installs = new List<SolutionEnvironment>();
        foreach (var route in routes)
        {
            using var there = route.Stage.Scope();
            installs.AddRange(await db.SolutionEnvironments.IgnoreTenantFilter().Where(s => s.EnvironmentId == route.Stage.Id).ToListAsync(ct));
        }
        var stages = routes.Select(r => r.Stage).ToList();
        var changed = new HashSet<Guid>();
        for (var i = 0; i < stages.Count; i++)
        {
            var before = stages.Take(i).ToList();
            foreach (var install in installs.Where(s => s.EnvironmentId == stages[i].Id))
            {
                // In none of them yet: the stage before, as an install starts out.
                var previous = before.LastOrDefault(e => installs.Any(s => s.SolutionId == install.SolutionId && s.EnvironmentId == e.Id)) ?? before.LastOrDefault();
                var (from, auto) = EnvironmentLanes.Follow(install, stages, previous);
                if (from.ToHashSet().SetEquals(install.PromotesFrom) && auto == install.AutoDeployFrom) continue;
                changed.Add(install.SolutionId);
                if (save) (install.PromotesFrom, install.AutoDeployFrom) = (from, auto);
            }
            if (!save) continue;
            using var here = stages[i].Scope();
            await db.SaveChangesAsync(ct);
        }
        return [.. changed];
    }

    private static string? OrderRefusal(List<TenantEnvironment> stages, IReadOnlyList<Guid> order) =>
        stages.Count == 0 || order.Count != stages.Count || !stages.Select(e => e.Id).ToHashSet().SetEquals(order)
            ? "Name every stage of the lane once, in the order wanted."
        : stages.Any(e => e.IsProduction && e.Id != order[^1]) ? "Production stays the last stage of the main lane."
        : null;

    private static bool IsEnvironmentName(string value) =>
        value.Length is > 0 and <= 32
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
        && !value.StartsWith('-') && !value.EndsWith('-');

    /// <param name="Empty">True for an environment without the source's configuration.</param>
    /// <param name="From">The environment whose roles and configuration it starts with; production when absent.</param>
    /// <param name="Copy">Data scopes to copy from it too (records, submissions, …): a duplicate rather than a fresh copy.</param>
    /// <param name="Feature">A feature environment: a branch of <paramref name="From"/>, merging back into it.</param>
    /// <param name="MergesOwnChangesOnly">Deploying from it offers only the migrations cut in it; a feature's default.</param>
    /// <param name="DeleteWhenMerged">A feature deleted once everything it cut is deployed into what it branched from.</param>
    /// <param name="Service">A service environment: outside the pipeline, used by the others through links.</param>
    private sealed record CreateEnvironmentRequest(
        string? Name, bool? Empty, Guid? From, List<string>? Copy, bool? Feature, bool? MergesOwnChangesOnly, bool? DeleteWhenMerged,
        bool? Service, Guid? Lane = null, int? Position = null);
    private sealed record LaneRequest(string? Name, string? Color, int? Order);
    /// <param name="Ids">All of them, in the order wanted.</param>
    private sealed record OrderRequest(List<Guid>? Ids);

    private sealed record EnableRequest(string? Name);
    private sealed record UpdateEnvironmentRequest(
        string? Name, int? Order, List<Guid>? PromotesFrom, bool? MergesOwnChangesOnly, bool? DeleteWhenMerged,
        string? BranchSources = null, string? AutoDeployFrom = null, int? RequiredApprovals = null);
    private sealed record PolicyRequest(string Kind, string? ItemKey, string Mode);
    /// <param name="Grants">What a contracts link may call (<c>contract/Operation</c>) or a tables link may do (<c>table:verb</c>).</param>
    private sealed record LinkRequest(string Kind, Guid TargetEnvironmentId, string? TargetKey, string? Access, List<string>? Grants);

    public sealed record PreviewBranchesRequest(string? Patterns);
}
