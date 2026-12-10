using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

public static class SolutionRepoQuery
{
    /// <summary>
    /// A workspace's solution repositories (ADR 0045): where a deployment also looks for the code
    /// commits a site or Functions app names, for code that arrived in a package.
    /// </summary>
    public static async Task<List<string>> ForTenantAsync(TenancyDbContext db, Guid tenantId, CancellationToken ct)
    {
        // rls: platform -- this tenant's own solution repository names; nothing else is read.
        using var rls = Dcms.Shared.Data.Rls.RlsScope.Platform();
        return await db.Solutions.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.RepoFullName != null).Select(s => s.RepoFullName!).ToListAsync(ct);
    }
}
