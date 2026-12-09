using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// ADR 0045: a non-production environment's site or Functions app builds from <c>env/{name}</c> and
/// works on <c>{name}/…</c>. Rows made before that rule still build from <c>release</c> (a site born
/// outside production keeps it through unification) or open an unprefixed branch, which is
/// production's. This moves them onto their own branches, laid from where they were, so nothing is
/// lost and production can take <c>release</c> when the site reaches it. Idempotent: a row already
/// home is left alone. Publishing branches keep their names: their builds and domains name them.
/// </summary>
public sealed class CodeBranchHomes(TenancyDbContext tenancy, SitesDbContext sites, SiteGitService git, ILogger<CodeBranchHomes> logger)
{
    /// <summary>Moves every row of <paramref name="tenantId"/> that is not home; returns how many moved.</summary>
    public async Task<int> RehomeAsync(Guid tenantId, CancellationToken ct)
    {
        if (!git.Enabled) return 0;
        List<TenantEnvironment> environments;
        // rls: platform -- this tenant's non-production environments: names and code branches.
        using (RlsScope.Platform())
        {
            environments = await tenancy.Environments.IgnoreQueryFilters().AsNoTracking()
                .Where(e => e.TenantId == tenantId && e.Id != tenantId).ToListAsync(ct);
        }
        var moved = 0;
        foreach (var environment in environments)
        {
            using var rls = RlsScope.Environment(tenantId, environment.Id);
            foreach (var site in await sites.Sites.IgnoreTenantFilter().Where(s => s.TenantId == tenantId && s.GitRepoFullName != null).ToListAsync(ct))
            {
                var publishing = (await sites.PublishBranches.IgnoreTenantFilter().AsNoTracking()
                    .Where(p => p.SiteId == site.Id).Select(p => p.Branch).ToListAsync(ct)).ToHashSet();
                if (await MoveAsync(site.GitRepoFullName!, environment, site.GitReleaseBranch, site.GitDefaultBranch ?? SiteGitService.DefaultBranch,
                        site.Id, publishing, ct) is not { } home) continue;
                (site.GitReleaseBranch, site.GitDefaultBranch) = home;
                moved++;
            }
            foreach (var binding in await sites.RepoBindings.IgnoreTenantFilter().Where(b => b.TenantId == tenantId).ToListAsync(ct))
            {
                if (await MoveAsync(binding.RepoFullName, environment, binding.ReleaseBranch, binding.DefaultBranch, binding.Id, new HashSet<string>(), ct) is not { } home) continue;
                (binding.ReleaseBranch, binding.DefaultBranch) = home;
                moved++;
            }
            await sites.SaveChangesAsync(ct);
        }
        return moved;
    }

    /// <summary>One row's new (live, default) branches, laid in git with its drafts renamed; null when it is home already.</summary>
    private async Task<(string Live, string Default)?> MoveAsync(
        string repo, TenantEnvironment environment, string oldLive, string oldDefault, Guid draftsOf, IReadOnlySet<string> publishing, CancellationToken ct)
    {
        var live = SharedRepoBranches.LiveBranch(environment);
        var ownership = new BranchOwnership(live, environment.Name, publishing, new HashSet<string>(), []);
        var liveMoves = oldLive != live;
        if (!liveMoves && ownership.Owns(oldDefault)) return null;

        if (liveMoves)
        {
            // Its code stays where it was too: production's namespace, which takes it when the site gets there.
            await EnsureAsync(repo, live, oldLive, ct);
            await git.LockReleaseAsync(repo, locked: true, ct, live);
        }
        // A row that built from release was born here, so its unprefixed branches are its own work: they
        // come along. One that already built from its own branch takes its working branch from there.
        string Home(string branch) => branch == oldLive ? live : ownership.Owns(branch) ? branch : $"{environment.Name}/{branch}";
        var @default = Home(oldDefault) is var d && d == live ? SharedRepoBranches.DefaultBranch(environment) : d;
        await EnsureAsync(repo, @default, liveMoves ? oldDefault : live, ct);
        await EnsureAsync(repo, @default, live, ct); // where that had nothing to lay it from

        if (liveMoves)
        {
            foreach (var draft in await sites.Drafts.IgnoreTenantFilter().Where(x => x.SiteId == draftsOf).ToListAsync(ct))
            {
                var target = Home(draft.Branch);
                if (target == draft.Branch) continue;
                if (await sites.Drafts.IgnoreTenantFilter().AnyAsync(x => x.SiteId == draftsOf && x.UserId == draft.UserId && x.Branch == target, ct))
                {
                    logger.LogWarning("Draft of {User} on {Branch} of {Repo} stays: they already have one on {Target}.", draft.UserId, draft.Branch, repo, target);
                    continue;
                }
                await EnsureAsync(repo, target, draft.Branch, ct);
                draft.Branch = target;
            }
        }
        logger.LogInformation("{Repo} in {Environment}: builds from {Live} (was {OldLive}), opens {Default} (was {OldDefault}).",
            repo, environment.Name, live, oldLive, @default, oldDefault);
        return (live, @default);
    }

    /// <summary>Creates <paramref name="branch"/> from <paramref name="from"/> where git has the one and not the other.</summary>
    private async Task EnsureAsync(string repo, string branch, string from, CancellationToken ct)
    {
        if (await git.HeadShaAsync(repo, branch, ct) is not null || await git.HeadShaAsync(repo, from, ct) is null) return;
        await git.CreateBranchAsync(repo, branch, from, ct);
    }
}
