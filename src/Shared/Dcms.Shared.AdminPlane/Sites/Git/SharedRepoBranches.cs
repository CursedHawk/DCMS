using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// ADR 0044: once environments share a repository, the branches each of them builds or publishes
/// from belong to that environment alone. Nobody reaches them from another environment -- not
/// through the IDE, not by adopting one as a publishing branch -- and at the git server they take
/// pushes from the platform only (<see cref="ProtectAsync"/>), so write access to a shared
/// repository moves nothing live anywhere.
/// </summary>
public static class SharedRepoBranches
{
    /// <summary>Every branch an environment other than <paramref name="environmentId"/> builds or publishes from in <paramref name="repo"/>.</summary>
    public static async Task<HashSet<string>> OthersAsync(SitesDbContext db, string repo, Guid environmentId, CancellationToken ct)
    {
        // rls: platform -- the branch names of the rows that share this one repository, in the
        // tenant's other environments; nothing else is read.
        using var _ = RlsScope.Platform();
        var sites = await db.Sites.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.GitRepoFullName == repo && s.EnvironmentId != environmentId)
            .Select(s => new { s.Id, s.GitReleaseBranch }).ToListAsync(ct);
        var ids = sites.Select(s => s.Id).ToList();
        var publishing = await db.PublishBranches.IgnoreQueryFilters().AsNoTracking()
            .Where(p => ids.Contains(p.SiteId)).Select(p => p.Branch).ToListAsync(ct);
        var bindings = await db.RepoBindings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.RepoFullName == repo && b.EnvironmentId != environmentId).Select(b => b.ReleaseBranch).ToListAsync(ct);
        return [.. sites.Select(s => s.GitReleaseBranch), .. publishing, .. bindings];
    }

    /// <summary>Whether <paramref name="repo"/> is shared by several environments.</summary>
    public static async Task<bool> IsSharedAsync(SitesDbContext db, string repo, CancellationToken ct)
    {
        // rls: platform -- how many environments' rows name this repository.
        using var _ = RlsScope.Platform();
        var envs = await db.Sites.IgnoreQueryFilters().AsNoTracking().Where(s => s.GitRepoFullName == repo).Select(s => s.EnvironmentId)
            .Concat(db.RepoBindings.IgnoreQueryFilters().AsNoTracking().Where(b => b.RepoFullName == repo).Select(b => b.EnvironmentId))
            .Distinct().CountAsync(ct);
        return envs > 1;
    }
}
