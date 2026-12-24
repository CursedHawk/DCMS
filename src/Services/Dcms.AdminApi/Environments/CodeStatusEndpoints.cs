using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Functions;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC3.7: before configuration is committed or deployed, what of this environment's code
/// it would leave behind -- people's IDE drafts not yet committed, a live commit not yet built.
/// Configuration points at committed code only; this is what the console asks about first.
/// </summary>
public static class CodeStatusEndpoints
{
    public static IEndpointRouteBuilder MapCodeStatusEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/environments/code-status", async (
            Guid? of, ITenantContext tenant, EnvironmentStore environments, SitesDbContext sites, CmsDbContext cms,
            IServiceProvider services, SiteGitService git, CancellationToken ct) =>
        {
            // This environment's code, or (deploying from it) another environment's of the same workspace.
            var environment = of is { } other && tenant.TenantId is { } tenantId
                ? await environments.GetAsync(tenantId, other, ct)
                : await environments.CurrentAsync(tenant, ct);
            if (environment is null) return Results.NotFound();
            var items = new List<object>();
            if (!git.Enabled) return Results.Ok(items);
            using var rls = environment.Scope();

            var drafts = await sites.Drafts.IgnoreTenantFilter().AsNoTracking().ToListAsync(ct);
            var trees = new Dictionary<(string, string), Dictionary<string, string>>();
            async Task<List<string>> Uncommitted(Guid workspace, string repo)
            {
                var branches = new List<string>();
                foreach (var draft in drafts.Where(d => d.SiteId == workspace && d.BaseSha is not null))
                {
                    if (!trees.TryGetValue((repo, draft.BaseSha!), out var committed))
                    {
                        trees[(repo, draft.BaseSha!)] = committed = await git.ReadBaseAsync(repo, draft.BaseSha!, ct) ?? [];
                    }
                    var files = SiteFileMap.Parse(draft.DefinitionJson);
                    if (files.Count != committed.Count || files.Any(f => !committed.TryGetValue(f.Key, out var c) || c != f.Value))
                    {
                        branches.Add(draft.Branch);
                    }
                }
                return [.. branches.Distinct()];
            }

            foreach (var site in await sites.Sites.IgnoreTenantFilter().AsNoTracking().Where(s => s.GitRepoFullName != null).ToListAsync(ct))
            {
                var live = await git.HeadShaAsync(site.GitRepoFullName!, site.GitReleaseBranch, ct);
                var built = site.ActiveBuildId is { } active
                    ? await sites.Builds.IgnoreTenantFilter().AsNoTracking().Where(b => b.Id == active).Select(b => b.GitCommitSha).FirstOrDefaultAsync(ct)
                    : null;
                items.Add(new
                {
                    kind = "sites", key = site.KeyAcrossEnvironments, name = site.Name, id = site.Id, live, built,
                    unbuilt = live is not null && built != live,
                    drafts = await Uncommitted(site.Id, site.GitRepoFullName!),
                });
            }

            var functions = services.GetService<FunctionsDbContext>();
            var bindings = await sites.RepoBindings.IgnoreTenantFilter().AsNoTracking().ToListAsync(ct);
            var ids = bindings.Select(b => b.InstanceId).ToList();
            var instances = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
                .Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
            foreach (var binding in bindings.Where(b => instances.ContainsKey(b.InstanceId)))
            {
                var instance = instances[binding.InstanceId];
                var live = await git.HeadShaAsync(binding.RepoFullName, binding.ReleaseBranch, ct);
                var deployed = functions is null ? null : await functions.Deployments.IgnoreTenantFilter().AsNoTracking()
                    .Where(d => d.InstanceId == binding.InstanceId && d.Status == FunctionDeploymentStatus.Active)
                    .Select(d => d.CommitSha).FirstOrDefaultAsync(ct);
                items.Add(new
                {
                    kind = binding.PluginId, key = instance.Slug, name = instance.Name, id = binding.Id, live, built = deployed,
                    // A Functions app goes live by its own deploy, not by a push: merged but not deployed is the same question.
                    unbuilt = live is not null && deployed is not null && deployed != live,
                    drafts = await Uncommitted(binding.Id, binding.RepoFullName),
                });
            }
            return Results.Ok(items);
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("environments.code-status", "Before committing or deploying configuration: each site's and app's live commit, whether it is built, and who has drafts not yet committed.", CliRisk.Read, crossEnvironment: true);

        return app;
    }
}
