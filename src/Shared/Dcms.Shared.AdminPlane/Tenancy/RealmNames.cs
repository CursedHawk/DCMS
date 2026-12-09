using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// Sign-in realms have names unique across the platform: production's is the workspace's identifier,
/// any other environment's <c>{identifier}-{environment}</c> (SiteGatePublisher). So a workspace
/// <c>acme-dev</c> and workspace <c>acme</c>'s <c>dev</c> environment would share one realm, as
/// would <c>a</c>'s <c>b-c</c> and <c>a-b</c>'s <c>c</c>. Checked wherever a workspace or an
/// environment gets its name.
/// </summary>
public static class RealmNames
{
    /// <summary>The realm name an environment of <paramref name="identifier"/> has.</summary>
    public static string Of(string identifier, string? environment) => environment is null ? identifier : $"{identifier}-{environment}";

    /// <summary>
    /// Whether <paramref name="realm"/> is already some workspace's or environment's realm name,
    /// leaving out the environment <paramref name="except"/> (one being renamed).
    /// </summary>
    public static async Task<bool> TakenAsync(TenancyDbContext db, string realm, CancellationToken ct, Guid? except = null)
    {
        // rls: platform -- workspace identifiers and environment names across tenants, to keep realm names unique.
        using var _ = RlsScope.Platform();
        if (await db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Identifier == realm, ct)) return true;
        for (var i = realm.IndexOf('-'); i > 0; i = realm.IndexOf('-', i + 1))
        {
            var (identifier, environment) = (realm[..i], realm[(i + 1)..]);
            var tenantId = await db.Tenants.IgnoreQueryFilters().Where(t => t.Identifier == identifier).Select(t => t.Id).FirstOrDefaultAsync(ct);
            if (tenantId is null || !Guid.TryParse(tenantId, out var id)) continue;
            if (await db.Environments.IgnoreQueryFilters()
                    .AnyAsync(e => e.TenantId == id && e.Id != id && e.Name == environment && e.Id != except, ct)) return true;
        }
        return false;
    }
}
