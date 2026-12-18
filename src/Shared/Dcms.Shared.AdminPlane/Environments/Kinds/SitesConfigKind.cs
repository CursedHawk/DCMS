using Dcms.Shared.Messaging;
using System.Text.Json.Serialization;
using System.Text.Json;
using Dcms.AdminApi.Sites;
using Dcms.AdminApi.Sites.Git;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Environments.Kinds;

/// <summary>
/// Sites whose source is in git, by their identity across environments (ADR 0026): name, kind,
/// and the commit their <c>release</c> branch holds. Applying puts that commit's files on the
/// receiving environment's release as one commit — fetched from whichever environment of the
/// tenant has it — or, where that environment's code has moved on since, lays just the change's
/// commits onto it; never a force push, so a protected release takes it. The push builds and
/// deploys it there as any push to release does. Domains, publishing
/// branches, builds and uploaded (static-files) sites are each environment's own.
/// </summary>
// rls: EnvironmentMigrator calls every kind inside RlsScope.Environment, the environment it works
// on; IgnoreTenantFilter drops only the tenant filter, so queries stay in that environment.
public sealed class SitesConfigKind(
    SitesDbContext db, TenancyDbContext tenancy, SiteGitService git, SiteDeleter deleter,
    IEventPublisher events, ILogger<SitesConfigKind> logger, Config.ConfigRepository repository, RepoAccessReconciler repoAccess,
    CodeRepoNames repoNames)
    : IEnvironmentConfigKind
{
    public string Kind => "sites";

    public string? Permission => PlatformPermissions.SitePublish;

    public int Order => 40;

    /// <summary>The release commit is merged by git, never chosen between by the reviewer.</summary>
    public IReadOnlyCollection<string> SelfMergedProperties => ["Release"];

    /// <param name="Search">What search engines may see (#648); left out when the site has the defaults,
    /// so a site nobody touched exports exactly what it did before.</param>
    private sealed record Value(
        string Name, string RenderMode, string? Release,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SiteSearchSettings? Search = null);

    public async Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct)
    {
        var sites = await db.Sites.IgnoreTenantFilter().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.RenderMode != SiteRenderMode.StaticFiles)
            .ToListAsync(ct);
        var items = new List<EnvironmentConfigItem>(sites.Count);
        foreach (var site in sites)
        {
            var release = site.GitRepoFullName is { } repo && git.Enabled
                ? await git.HeadShaAsync(repo, site.GitReleaseBranch, ct)
                : null;
            items.Add(new EnvironmentConfigItem(site.KeyAcrossEnvironments, JsonSerializer.SerializeToElement(
                new Value(site.Name, site.RenderMode.ToString(), release, NonDefault(site.SearchSettingsJson)))) { Label = site.Name });
        }
        return items;
    }

    public async Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct)
    {
        var site = await FindAsync(tenantId, key, ct);
        if (value is null)
        {
            if (site is not null) await deleter.DeleteAsync(site.Id, tenantId, ct);
            return;
        }

        var wanted = value.Value.Deserialize<Value>()!;
        if (!Enum.TryParse<SiteRenderMode>(wanted.RenderMode, out var mode) || !mode.IsGitBacked())
        {
            throw new EnvironmentConfigException($"site '{wanted.Name}' has no source to deploy");
        }
        var created = site is null;
        if (site is null)
        {
            site = new Site { Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentKey = key, RenderMode = mode };
            db.Sites.Add(site);
        }
        var renamed = site.Name is { Length: > 0 } && site.Name != wanted.Name;
        (site.Name, site.RenderMode, site.UpdatedAt) = (wanted.Name, mode, DateTimeOffset.UtcNow);
        // A deployment that renames the site renames its repository here too.
        if (renamed && site.GitRepoFullName is { } repo) site.GitRepoFullName = await repoNames.FollowAsync(tenantId, repo, site.Name, "site", ct);
        var search = wanted.Search?.ToJson();
        var searchChanged = !created && search != site.SearchSettingsJson;
        site.SearchSettingsJson = search;
        await db.SaveChangesAsync(ct);
        if (searchChanged)
        {
            await SiteChangeNotice.PublishAsync(events, site, logger, ct);
        }

        if (wanted.Release is not { } sha || !git.Enabled) return;
        var sources = await SourcesAsync(tenantId, key, ct);
        var shared = false;
        if (site.GitRepoFullName is null)
        {
            var tenant = await tenancy.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString())
                .Select(t => new { t.Identifier, t.CodeReposUnifiedAt }).FirstAsync(ct);
            if (tenant.CodeReposUnifiedAt is not null && sources.Count > 0)
            {
                // ADR 0044: one repository for every environment; this one builds from its own code branch
                // there and works in its own namespace (ADR 0045).
                (site.GitRepoFullName, site.GitProvisionedAt) = (sources[0], DateTimeOffset.UtcNow);
                var environment = await tenancy.Environments.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(e => e.Id == site.EnvironmentId, ct);
                // Recorded before the push below: its webhook finds the site by repository and live
                // branch, and one that arrives first finds neither and builds nothing, ever.
                site.GitReleaseBranch = SharedRepoBranches.LiveBranch(environment);
                await db.SaveChangesAsync(ct);
                // Its live branch starts at the deployed commit itself, where it is not there yet.
                await FastForwardAsync(sources[0], site.GitReleaseBranch, null, sha, ct);
                (site.GitReleaseBranch, site.GitDefaultBranch) = await SharedRepoBranches.HomeAsync(tenancy, git, site.EnvironmentId, sources[0], ct);
                await db.SaveChangesAsync(ct);
                await git.EnsureReleaseBranchAsync(site.GitRepoFullName, ct, site.GitReleaseBranch);
                shared = true; // its editor's branch is already there
            }
            else
            {
                var info = await git.EnsureRepoAsync(tenant.Identifier, site.Id, site.Name, new Dictionary<string, string>(), null, null, ct);
                (site.GitRepoFullName, site.GitProvisionedAt) = (info.RepoFullName, DateTimeOffset.UtcNow);
                (site.GitReleaseBranch, site.GitDefaultBranch) = await SharedRepoBranches.HomeAsync(tenancy, git, site.EnvironmentId, info.RepoFullName, ct);
                await db.SaveChangesAsync(ct);
                await repoAccess.ReconcileRepoAsync(tenantId, info.RepoFullName, ct);
            }
            // A branch an environment builds from in a repository environments share is the platform's alone.
            if (shared || site.GitReleaseBranch.StartsWith("env/", StringComparison.Ordinal)
                || await SharedRepoBranches.IsSharedAsync(db, site.GitRepoFullName, ct)
                || await EnvironmentPolicies.IsManagedAsync(tenancy, tenantId, site.EnvironmentId, Kind, key, ct))
            {
                await git.LockReleaseAsync(site.GitRepoFullName, locked: true, ct, site.GitReleaseBranch);
            }
        }
        var head = await git.HeadShaAsync(site.GitRepoFullName, site.GitReleaseBranch, ct);
        if (head == sha) return;
        // ADR 0045 S4: an imported package's code is on its solution repository's code/ branches.
        sources = [.. sources, .. await SolutionRepoQuery.CodeSourcesAsync(tenancy, git, tenantId, Kind, key, sha, ct)];
        // ADR 0044/0045: in the repository environments share, the deployed commit itself becomes this
        // environment's code when nothing here moved past it -- one commit id everywhere, history kept.
        if (sources.Contains(site.GitRepoFullName, StringComparer.Ordinal) && await FastForwardAsync(site.GitRepoFullName, site.GitReleaseBranch, head, sha, ct))
        {
            return;
        }

        var from = context.Before?.Deserialize<Value>()?.Release;
        if (!created && head is not null && from is not null && head != from)
        {
            // This environment's code moved on since the change was made: lay only the change's
            // commits onto it, as a feature merge does, instead of replacing what is here.
            var result = await git.ApplyRangeAsync(sources, site.GitRepoFullName, from, sha, site.GitReleaseBranch,
                $"Deploy {wanted.Name}: {Short(from)}..{Short(sha)}", ct);
            if (!result.Found)
            {
                throw new EnvironmentConfigException($"no environment of this workspace has commits {Short(from)}..{Short(sha)} of site '{wanted.Name}' any more");
            }
            if (result.Conflicts.Count > 0)
            {
                throw new EnvironmentConfigException(
                    $"site '{wanted.Name}' changed here in the same places ({string.Join(", ", result.Conflicts.Take(10))}); " +
                    "bring this environment's code into the one deploying and deploy again, or skip this change here");
            }
            return;
        }
        if (await git.PutTreeAsync([.. sources, site.GitRepoFullName], site.GitRepoFullName, sha, site.GitReleaseBranch, $"Deploy {wanted.Name}: {Short(sha)}", ct) is not { } live)
        {
            throw new EnvironmentConfigException($"no environment of this workspace has commit {Short(sha)} of site '{wanted.Name}' any more");
        }
        // A site that arrived here gets its code on the branch its editor opens as well: the live
        // commit itself, so what is edited there publishes onto it (a copy of its source's commit
        // shared no history with live, and publishing refused to merge, test1 2026-12-17).
        if (created && !shared)
        {
            await git.TransplantAsync([], site.GitRepoFullName, live, site.GitDefaultBranch ?? SiteGitService.DefaultBranch, ct);
        }
    }

    public async Task<string?> ContentOfAsync(Guid tenantId, string key, string commit, CancellationToken ct)
    {
        if (!git.Enabled) return null;
        var own = (await FindAsync(tenantId, key, ct))?.GitRepoFullName;
        List<string> repos = [.. new[] { own }.OfType<string>(), .. await SourcesAsync(tenantId, key, ct),
            .. await SolutionRepoQuery.CodeSourcesAsync(tenancy, git, tenantId, Kind, key, commit, ct)];
        return await Config.CodeContent.TreeAsync(repository, repos, commit, ct);
    }

    private static string Short(string sha) => sha[..Math.Min(sha.Length, 12)];

    /// <summary>Moves <paramref name="branch"/> to <paramref name="sha"/> when that is a fast-forward from <paramref name="head"/>; false otherwise.</summary>
    private async Task<bool> FastForwardAsync(string repo, string branch, string? head, string sha, CancellationToken ct)
    {
        if (!repository.Enabled) return false;
        await using var clone = repository.Open(repo);
        if (await clone.ResolveAsync(sha, ct) is null) return false;
        if (head is not null && !await clone.IsAncestorAsync(head, sha, ct)) return false;
        return await clone.PushAsync(branch, sha, head, ct);
    }

    private Task<Site?> FindAsync(Guid tenantId, string key, CancellationToken ct)
    {
        var id = Guid.TryParse(key, out var g) ? g : Guid.Empty;
        return db.Sites.IgnoreTenantFilter()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && (s.EnvironmentKey == key || (s.EnvironmentKey == null && s.Id == id)), ct);
    }

    /// <summary>The same site's repositories in the tenant's other environments.</summary>
    private async Task<List<string>> SourcesAsync(Guid tenantId, string key, CancellationToken ct)
    {
        var here = Dcms.Shared.Data.Rls.RlsScope.EnvironmentFor(tenantId) ?? tenantId;
        var id = Guid.TryParse(key, out var g) ? g : Guid.Empty;
        // rls: platform -- one site's repository name in each of this tenant's other environments,
        // which the deployment already reviewed; nothing else is read.
        using var rls = Dcms.Shared.Data.Rls.RlsScope.Platform();
        return await db.Sites.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.EnvironmentId != here && s.GitRepoFullName != null
                        && (s.EnvironmentKey == key || (s.EnvironmentKey == null && s.Id == id)))
            .Select(s => s.GitRepoFullName!)
            .ToListAsync(ct);
    }

    private static SiteSearchSettings? NonDefault(string? json) =>
        SiteSearchSettings.Parse(json) is { IsDefault: false } settings ? settings : null;
}
