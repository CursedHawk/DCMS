using System.Text.RegularExpressions;
using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// ADR 0044 GC3.5: each site's and each Functions app's per-environment repositories become one,
/// shared by every environment. Production's repository is kept (its id, webhook and history) and
/// renamed to a readable name; every other environment's branches are fetched into it:
/// <list type="bullet">
/// <item><c>release</c> → that environment's code branch (<c>env/&lt;name&gt;</c>), the platform's alone;</item>
/// <item>its publishing branches → <c>&lt;env&gt;/&lt;branch&gt;</c>, with their domains;</item>
/// <item>anything else → <c>import/&lt;env&gt;/&lt;branch&gt;</c>, with its IDE drafts;</item>
/// </list>
/// then the rows point at it and the old repositories are deleted (their branches live on in the
/// shared one; a repository any site or app still names is never deleted). Each branch
/// keeps its commits, so what every environment exports (its live commit) is unchanged. Idempotent:
/// a branch already where it should be is left alone, and a workspace done once is done.
/// </summary>
public sealed partial class CodeRepoUnifier(
    TenancyDbContext tenancy, SitesDbContext sites, CmsDbContext cms, ConfigRepository repository, ForgejoClient forgejo,
    SiteGitService git, Dcms.AdminApi.Tenancy.TenantDeleter deleter, ILogger<CodeRepoUnifier> logger)
{
    /// <param name="Live">The branch the row builds from in its own repository: <c>release</c>, or its environment's own (ADR 0045).</param>
    private sealed record Row(TenantEnvironment Environment, Guid Id, string Repo, string Live);

    /// <param name="Name">What the repository is named after: the app's slug, the site's key or, where that is its id, its name.</param>
    private sealed record Group(bool IsSite, string Name, List<Row> Rows);

    public async Task<bool> UnifyAsync(Guid tenantId, CancellationToken ct)
    {
        if (!repository.Enabled) throw new InvalidOperationException("Git is not configured here (no Forgejo token).");
        Tenant tenant;
        List<TenantEnvironment> environments;
        using (RlsScope.Tenant(tenantId))
        {
            tenant = await tenancy.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId.ToString(), ct);
            environments = await tenancy.Environments.IgnoreTenantFilter().AsNoTracking().Where(e => e.TenantId == tenantId).ToListAsync(ct);
        }
        if (tenant.CodeReposUnifiedAt is not null)
        {
            // Done before: what is left is the archived repositories an earlier run kept.
            var org = git.OrgFor(tenant.Identifier);
            await DeleteUnusedAsync(tenantId, [.. (await forgejo.ListOrgReposAsync(org, ct)).Where(r => r.Archived).Select(r => r.FullName)], ct);
            return false;
        }

        // Sites and plugin repositories of environments deleted before deletion swept them: nothing
        // shows or builds them, so they are swept now, not unified.
        List<Guid> vanished;
        // rls: platform -- which environments this tenant's site and plugin repositories belong to.
        using (RlsScope.Platform())
        {
            var known = environments.Select(e => e.Id).ToList();
            vanished = [.. (await sites.Sites.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId && !known.Contains(s.EnvironmentId))
                    .Select(s => s.EnvironmentId).ToListAsync(ct))
                .Concat(await sites.RepoBindings.IgnoreQueryFilters().AsNoTracking().Where(b => b.TenantId == tenantId && !known.Contains(b.EnvironmentId))
                    .Select(b => b.EnvironmentId).ToListAsync(ct))
                .Distinct()];
        }
        foreach (var gone in vanished)
        {
            await deleter.SweepVanishedEnvironmentAsync(tenantId, gone, ct);
        }

        var groups = new List<Group>();
        // rls: platform -- this tenant's site and plugin repositories in each of its environments, by
        // their key across environments; nothing else is read.
        using (RlsScope.Platform())
        {
            var siteRows = await sites.Sites.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.TenantId == tenantId && s.GitRepoFullName != null).ToListAsync(ct);
            groups.AddRange(siteRows.GroupBy(s => s.KeyAcrossEnvironments).Select(g => new Group(true,
                Guid.TryParse(g.Key, out _) ? (g.FirstOrDefault(s => s.EnvironmentId == tenantId) ?? g.First()).Name : g.Key,
                [.. g.Select(s => new Row(environments.First(e => e.Id == s.EnvironmentId), s.Id, s.GitRepoFullName!, s.GitReleaseBranch))])));
            var bindings = await sites.RepoBindings.IgnoreQueryFilters().AsNoTracking().Where(b => b.TenantId == tenantId).ToListAsync(ct);
            var ids = bindings.Select(b => b.InstanceId).ToList();
            var slugs = await cms.PluginInstances.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.TenantId == tenantId && ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Slug, ct);
            groups.AddRange(bindings.Where(b => slugs.ContainsKey(b.InstanceId)).GroupBy(b => (b.PluginId, Slug: slugs[b.InstanceId]))
                .Select(g => new Group(false, g.Key.Slug,
                    [.. g.Select(b => new Row(environments.First(e => e.Id == b.EnvironmentId), b.Id, b.RepoFullName, b.ReleaseBranch))])));
        }

        var unused = new List<string>();
        foreach (var group in groups)
        {
            unused.AddRange(await UnifyAsync(tenantId, group, ct));
        }
        await DeleteUnusedAsync(tenantId, unused, ct);
        using (RlsScope.Tenant(tenantId))
        {
            var row = await tenancy.Tenants.FirstAsync(t => t.Id == tenantId.ToString(), ct);
            row.CodeReposUnifiedAt = DateTimeOffset.UtcNow;
            await tenancy.SaveChangesAsync(ct);
        }
        return true;
    }

    /// <summary>
    /// Deletes <paramref name="repos"/>, permanently, except any that a site or app of the workspace,
    /// in any environment, still names: those are in use whatever else is true of them.
    /// </summary>
    private async Task DeleteUnusedAsync(Guid tenantId, IReadOnlyCollection<string> repos, CancellationToken ct)
    {
        if (repos.Count == 0) return;
        HashSet<string> used;
        // rls: platform -- the repository names this tenant's sites and apps use, in every environment.
        using (RlsScope.Platform())
        {
            used = [.. await sites.Sites.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId && s.GitRepoFullName != null)
                .Select(s => s.GitRepoFullName!).ToListAsync(ct)];
            used.UnionWith(await sites.RepoBindings.IgnoreQueryFilters().AsNoTracking().Where(b => b.TenantId == tenantId)
                .Select(b => b.RepoFullName).ToListAsync(ct));
        }
        foreach (var old in repos.Distinct(StringComparer.OrdinalIgnoreCase).Where(r => !used.Contains(r, StringComparer.OrdinalIgnoreCase)))
        {
            try
            {
                await forgejo.DeleteRepoAsync(old[..old.IndexOf('/')], old[(old.IndexOf('/') + 1)..], ct);
                logger.LogInformation("Deleted {Repo}: its branches are in the shared repository now.", old);
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException)
            {
                logger.LogWarning(e, "Could not delete {Repo}; it is no longer used.", old);
            }
        }
    }

    /// <summary>One site or app: its environments' code into production's repository. Returns the repositories it no longer uses.</summary>
    private async Task<List<string>> UnifyAsync(Guid tenantId, Group group, CancellationToken ct)
    {
        var keep = group.Rows.FirstOrDefault(r => r.Environment.IsProduction) ?? group.Rows.OrderBy(r => r.Environment.Order).First();
        var canonical = keep.Repo;
        // Renamed already by a run that stopped before the rows followed: Forgejo's API knows it only
        // by its new name (git still follows the old one), so everything below uses that.
        var (keptOrg, keptName) = (canonical[..canonical.IndexOf('/')], canonical[(canonical.IndexOf('/') + 1)..]);
        if (await forgejo.GetRepoAsync(keptOrg, keptName, ct) is null && await forgejo.RenamedToAsync(keptOrg, keptName, ct) is { } renamed)
        {
            canonical = renamed.FullName;
        }
        var others = group.Rows.Where(r => r != keep).ToList();
        await using (var clone = repository.Open(canonical))
        {
            foreach (var row in others.Where(r => r.Repo != canonical))
            {
                var publishing = await PublishingAsync(tenantId, group, row, ct);
                var fetched = $"fetched/{row.Environment.Name}";
                await clone.FetchAsync(repository.UrlFor(row.Repo), fetched, ct);
                foreach (var (name, sha) in await clone.ListRefsAsync(fetched, ct))
                {
                    var target = Target(row, name, publishing);
                    var current = await clone.ResolveAsync($"refs/heads/{target}", ct);
                    if (current == sha) continue;
                    // An environment's code branch a stopped run already brought in (and protected)
                    // moves to what that environment's own repository holds now: a force push, which a
                    // protected branch takes from nobody, so its protection is lifted for it.
                    var pushed = current is not null && target == CodeBranch(row.Environment)
                        ? await repository.UnprotectedAsync(canonical, target, () => clone.PushAsync(target, sha, current, ct), ct)
                        : await clone.PushAsync(target, sha, current, ct);
                    if (!pushed)
                    {
                        throw new InvalidOperationException($"{target} of {canonical} moved while its code was being brought in; run it again.");
                    }
                }
            }
        }

        var readable = await RenameAsync(canonical, group, ct);
        foreach (var row in group.Rows)
        {
            await RepointAsync(tenantId, group, row, readable, row == keep, ct);
        }
        return [.. others.Select(r => r.Repo).Where(r => r != canonical)];
    }

    private static string CodeBranch(TenantEnvironment environment) => SharedRepoBranches.LiveBranch(environment);

    /// <summary>
    /// Where one of another environment's branches goes in the shared repository: the one it builds
    /// from to its code branch; one already in its namespace (ADR 0045) stays as it is.
    /// </summary>
    private static string Target(Row row, string branch, IReadOnlySet<string> publishing)
    {
        var environment = row.Environment;
        return branch == row.Live || branch == SiteGitService.ReleaseBranch && row.Live == SiteGitService.ReleaseBranch ? CodeBranch(environment)
            : branch.StartsWith(environment.Name + "/", StringComparison.Ordinal) ? branch
            : publishing.Contains(branch) ? $"{environment.Name}/{branch}"
            : $"import/{environment.Name}/{branch}";
    }

    private async Task<IReadOnlySet<string>> PublishingAsync(Guid tenantId, Group group, Row row, CancellationToken ct)
    {
        if (!group.IsSite) return new HashSet<string>();
        using var rls = RlsScope.Environment(tenantId, row.Environment.Id);
        return (await sites.PublishBranches.IgnoreTenantFilter().AsNoTracking()
            .Where(p => p.SiteId == row.Id).Select(p => p.Branch).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The repository's readable name (GC3.2): the site's key or the app's slug, <c>-site</c> /
    /// <c>-fn</c> after it where that is taken. Returns its full name, renamed or not.
    /// </summary>
    private async Task<string> RenameAsync(string canonical, Group group, CancellationToken ct)
    {
        var (org, name) = (canonical[..canonical.IndexOf('/')], canonical[(canonical.IndexOf('/') + 1)..]);
        // Renamed already by a run that stopped before the rows followed: Forgejo redirects the old
        // name to the new one. Taken from there, or the rename would go round it again.
        if (await forgejo.GetRepoAsync(org, name, ct) is null && await forgejo.RenamedToAsync(org, name, ct) is { } current)
        {
            (canonical, name) = (current.FullName, current.Name);
        }
        var wanted = NotAllowed().Replace(group.Name.ToLowerInvariant(), "-").Trim('-', '.');
        if (wanted.Length == 0 || Guid.TryParse(wanted, out _)) return canonical;
        foreach (var candidate in new[] { wanted, wanted + (group.IsSite ? "-site" : "-fn") })
        {
            if (candidate == name) return canonical;
            if (candidate is LaneRepos.Legacy or LaneRepos.Default || await forgejo.GetRepoAsync(org, candidate, ct) is not null) continue;
            await forgejo.RenameRepoAsync(org, name, candidate, ct);
            return $"{org}/{candidate}";
        }
        return canonical;
    }

    [GeneratedRegex("[^a-z0-9_.-]+")]
    private static partial Regex NotAllowed();

    /// <summary>One environment's row onto the shared repository, with its drafts, publishing branches and domains renamed as its branches were.</summary>
    private async Task RepointAsync(Guid tenantId, Group group, Row row, string repo, bool kept, CancellationToken ct)
    {
        var environment = row.Environment;
        var codeBranch = kept ? null : CodeBranch(environment);
        using var rls = RlsScope.Environment(tenantId, environment.Id);
        if (group.IsSite)
        {
            var site = await sites.Sites.IgnoreTenantFilter().FirstAsync(s => s.Id == row.Id, ct);
            if (!kept && site.GitRepoFullName != repo)
            {
                var publishing = (await PublishingAsync(tenantId, group, row, ct));
                foreach (var p in await sites.PublishBranches.IgnoreTenantFilter().Where(p => p.SiteId == site.Id).ToListAsync(ct))
                {
                    p.Branch = Target(row, p.Branch, publishing);
                }
                foreach (var d in await tenancy.Domains.IgnoreTenantFilter().Where(d => d.SiteId == site.Id && d.Branch != null).ToListAsync(ct))
                {
                    d.Branch = Target(row, d.Branch!, publishing);
                }
                await tenancy.SaveChangesAsync(ct);
                foreach (var draft in await sites.Drafts.IgnoreTenantFilter().Where(d => d.SiteId == site.Id).ToListAsync(ct))
                {
                    draft.Branch = Target(row, draft.Branch, publishing);
                }
                // Its editors open the default branch it had, brought in under its own name: main is production's.
                (site.GitReleaseBranch, site.GitDefaultBranch) = (codeBranch!, Target(row, site.GitDefaultBranch ?? SiteGitService.DefaultBranch, publishing));
            }
            site.GitRepoFullName = repo;
        }
        else
        {
            var binding = await sites.RepoBindings.IgnoreTenantFilter().FirstAsync(b => b.Id == row.Id, ct);
            if (!kept && binding.RepoFullName != repo)
            {
                foreach (var draft in await sites.Drafts.IgnoreTenantFilter().Where(d => d.SiteId == binding.Id).ToListAsync(ct))
                {
                    draft.Branch = Target(row, draft.Branch, new HashSet<string>());
                }
                (binding.ReleaseBranch, binding.DefaultBranch) = (codeBranch!, Target(row, binding.DefaultBranch, new HashSet<string>()));
            }
            binding.RepoFullName = repo;
        }
        await sites.SaveChangesAsync(ct);
        // Every branch an environment builds or publishes from takes pushes from the platform only,
        // production's too: write to a shared repository moves nothing live anywhere.
        var live = new List<string> { codeBranch ?? (group.IsSite
            ? (await sites.Sites.IgnoreTenantFilter().AsNoTracking().Where(s => s.Id == row.Id).Select(s => s.GitReleaseBranch).FirstAsync(ct))
            : (await sites.RepoBindings.IgnoreTenantFilter().AsNoTracking().Where(b => b.Id == row.Id).Select(b => b.ReleaseBranch).FirstAsync(ct))) };
        if (group.IsSite)
        {
            live.AddRange(await sites.PublishBranches.IgnoreTenantFilter().AsNoTracking().Where(p => p.SiteId == row.Id).Select(p => p.Branch).ToListAsync(ct));
        }
        foreach (var branch in live)
        {
            await git.LockReleaseAsync(repo, locked: true, ct, branch);
        }
    }
}
