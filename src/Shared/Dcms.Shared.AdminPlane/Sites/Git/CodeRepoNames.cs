using System.Net;
using Dcms.Shared.Audit;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// A site's or app's repository follows its name: renamed in DCMS, renamed in git. Forgejo keeps
/// the old HTTPS address redirecting (not SSH: those clones need the new address); every
/// environment's row that uses the repository is pointed at the new name.
/// </summary>
public sealed class CodeRepoNames(ForgejoClient forgejo, SitesDbContext sites, IAuditRecorder audit, ILogger<CodeRepoNames> logger)
{
    /// <summary>App <paramref name="instanceId"/>'s repository, if it has one, after its new <paramref name="name"/>.</summary>
    public async Task FollowAppAsync(Guid tenantId, Guid instanceId, string name, CancellationToken ct)
    {
        string? repo;
        // rls: platform -- the repository bound to this one app instance of this tenant.
        using (RlsScope.Platform())
        {
            repo = await sites.RepoBindings.IgnoreQueryFilters().AsNoTracking()
                .Where(b => b.TenantId == tenantId && b.InstanceId == instanceId).Select(b => b.RepoFullName).FirstOrDefaultAsync(ct);
        }
        if (repo is not null && !string.IsNullOrWhiteSpace(name)) await FollowAsync(tenantId, repo, name, "app", ct);
    }

    /// <summary>
    /// Renames <paramref name="repoFullName"/> after <paramref name="name"/> (see
    /// <see cref="SiteGitService.RepoNameCandidates"/>) unless it already is, and returns its name
    /// after. Best-effort: a Forgejo failure leaves it as it was, under the name it had.
    /// </summary>
    public async Task<string> FollowAsync(Guid tenantId, string repoFullName, string name, string kind, CancellationToken ct)
    {
        var slash = repoFullName.IndexOf('/');
        var (org, current) = (repoFullName[..slash], repoFullName[(slash + 1)..]);
        try
        {
            foreach (var candidate in SiteGitService.RepoNameCandidates(name, kind))
            {
                if (candidate == current) return repoFullName;
                if (await forgejo.GetRepoAsync(org, candidate, ct) is not null) continue;
                // An old name of another repository leads its clones there; one of this repository's own is free.
                if (await forgejo.RenamedToAsync(org, candidate, ct) is { } elsewhere && elsewhere.FullName != repoFullName) continue;
                try
                {
                    await forgejo.RenameRepoAsync(org, current, candidate, ct);
                }
                catch (ForgejoApiException e) when (e.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
                {
                    continue; // taken meanwhile
                }
                var renamed = $"{org}/{candidate}";
                // rls: platform -- every environment's site and app rows of this tenant that use this repository.
                using (RlsScope.Platform())
                {
                    await sites.Sites.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.GitRepoFullName == repoFullName)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.GitRepoFullName, renamed), ct);
                    await sites.RepoBindings.IgnoreQueryFilters().Where(b => b.TenantId == tenantId && b.RepoFullName == repoFullName)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RepoFullName, renamed), ct);
                }
                logger.LogInformation("Renamed repository {From} to {To} after its {Kind}.", repoFullName, renamed, kind);
                audit.Record(AuditActions.GitRepoRenamed).InTenant(tenantId).For("repository", renamed)
                    .With("from", repoFullName).With("kind", kind);
                return renamed;
            }
        }
        catch (Exception e) when (e is HttpRequestException or ForgejoApiException)
        {
            logger.LogWarning(e, "Could not rename repository {Repo} after its {Kind}; it keeps its name.", repoFullName, kind);
        }
        return repoFullName;
    }
}
