using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

public static class SolutionRepoQuery
{
    /// <summary>
    /// The workspace's solution repositories (ADR 0045 S4) holding <paramref name="sha"/> as the code
    /// a package brought for this very item: the tip of its <c>code/{kind}/{key}</c> branch. A
    /// deployment looks there too, and only there, so an item never takes another item's code or
    /// a solution's configuration commits.
    /// </summary>
    public static async Task<List<string>> CodeSourcesAsync(
        TenancyDbContext db, Dcms.AdminApi.Sites.Git.SiteGitService git, Guid tenantId, string kind, string key, string sha, CancellationToken ct)
    {
        List<string> repos;
        // rls: platform -- this tenant's own solution repository names; nothing else is read.
        using (Dcms.Shared.Data.Rls.RlsScope.Platform())
        {
            repos = await db.Solutions.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.TenantId == tenantId && s.RepoFullName != null).Select(s => s.RepoFullName!).ToListAsync(ct);
        }
        var branch = $"code/{kind}/{key}";
        var found = new List<string>();
        foreach (var repo in repos)
        {
            if ((await git.BranchesAsync(repo, ct)).Any(b => b.Name == branch && string.Equals(b.Commit?.Id, sha, StringComparison.OrdinalIgnoreCase)))
            {
                found.Add(repo);
            }
        }
        return found;
    }
}
