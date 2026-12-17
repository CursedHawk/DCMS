using System.Text;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// How a lane's configuration repository is named (ADR 0048): <c>default</c> for the main lane of a
/// workspace that runs production alone, otherwise the lane's name as a slug ("Website" →
/// <c>website</c>). Repository names share the workspace's Forgejo org with solutions, sites and
/// apps, so a lane cannot take a name another repository there has.
/// </summary>
public static class LaneRepos
{
    public const string Default = "default";

    /// <summary>The single repository every lane shared before ADR 0048.</summary>
    public const string Legacy = "configuration";

    public static string Slug(string name, string fallback = "lane")
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 60) slug = slug[..60].Trim('-');
        return slug.Length == 0 ? fallback : slug;
    }

    /// <summary>The repository name in <c>org/name</c>.</summary>
    public static string ShortName(string fullName) => fullName[(fullName.IndexOf('/') + 1)..];
}

/// <summary>
/// ADR 0048: a workspace whose lanes all shared one configuration repository gets one per lane.
/// The main lane keeps the old repository, renamed after the lane (<c>default</c> while the
/// workspace runs production alone); each service lane's branches are pushed, history and all,
/// into a new repository of its own and then deleted from the old one, so every recorded commit
/// stays valid. Idempotent and resumable: a run that stopped partway picks up where it was.
/// </summary>
public sealed class LaneRepoConversion(
    Dcms.Shared.Data.Tenancy.TenancyDbContext db, ConfigRepository repository, ILogger<LaneRepoConversion> logger)
{
    public async Task<bool> ConvertAsync(Guid tenantId, CancellationToken ct)
    {
        if (!repository.Enabled) return false;
        Tenant? tenant;
        List<EnvironmentLane> lanes;
        List<TenantEnvironment> environments;
        using (RlsScope.Tenant(tenantId))
        {
            tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct);
            lanes = await db.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking().Where(l => l.TenantId == tenantId).ToListAsync(ct);
            environments = await db.Environments.IgnoreTenantFilter().AsNoTracking().Where(e => e.TenantId == tenantId).ToListAsync(ct);
        }
        if (tenant is null || tenant.LaneReposAt is not null || tenant.ConfigRepoFullName is not { } old) return false;

        var main = lanes.FirstOrDefault(l => l.Id == tenantId) ?? new EnvironmentLane { Id = tenantId, TenantId = tenantId };
        main.RepoFullName ??= old;
        var mainName = environments.Count <= 1 ? LaneRepos.Default : LaneRepos.Slug(main.Name);
        try
        {
            await repository.RenameLaneAsync(tenant, main, mainName, ct);
        }
        catch (EnvironmentMigrationException ex) when (ex.Key == "environments.errors.laneRepoTaken")
        {
            logger.LogWarning("Workspace {Tenant}: {Name} is taken, its main lane keeps {Repo}.", tenantId, mainName, old);
        }
        await repository.EnsureLaneAsync(tenant, main, LaneRepos.ShortName(main.RepoFullName!),
            environments.Where(e => e.Lane == tenantId), ct);
        var source = tenant.ConfigRepoFullName!;

        foreach (var lane in lanes.Where(l => l.Id != tenantId))
        {
            var own = environments.Where(e => e.Lane == lane.Id).ToList();
            if (lane.RepoFullName is null && own.All(e => e.HeadCommit is null)) continue;
            var name = LaneRepos.Slug(lane.Name);
            var repo = await EnsureFreeAsync(tenant, lane, name, own, ct);
            await using var git = repository.Open(repo.FullName);
            await using var from = repository.Open(source);
            await git.FetchAsync(repository.UrlFor(source), "from", ct);
            var held = await git.ListRefsAsync("from", ct);
            foreach (var e in own)
            {
                if (!held.TryGetValue(e.BranchName, out var sha)) continue;
                var there = await git.ResolveAsync(e.BranchName, ct);
                if (there != sha && !await git.PushAsync(e.BranchName, sha, there, ct))
                {
                    throw new InvalidOperationException($"{repo.FullName}: {e.BranchName} moved while it was being copied.");
                }
                await repository.ProtectAsync(source, e.BranchName, ct, on: false);
                await from.DeleteBranchAsync(e.BranchName, ct);
            }
        }

        using (RlsScope.Tenant(tenantId))
        {
            var row = await db.Tenants.FirstAsync(t => t.Id == tenantId.ToString(), ct);
            row.LaneReposAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        logger.LogInformation("Workspace {Tenant}: each of its {Lanes} lanes now has its own configuration repository.", tenantId, lanes.Count);
        return true;
    }

    /// <summary>The lane's repository; a lane whose name another repository has takes a numbered one.</summary>
    private async Task<Dcms.AdminApi.Sites.Git.ForgejoClient.RepoInfo> EnsureFreeAsync(
        Tenant tenant, EnvironmentLane lane, string name, List<TenantEnvironment> own, CancellationToken ct)
    {
        for (var n = 1; ; n++)
        {
            try
            {
                return await repository.EnsureLaneAsync(tenant, lane, n == 1 ? name : $"{name}-{n}", own, ct);
            }
            catch (EnvironmentMigrationException ex) when (ex.Key == "environments.errors.laneRepoTaken" && n < 20)
            {
            }
        }
    }
}
