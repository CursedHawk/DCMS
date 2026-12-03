using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Shared.Data.Tenancy;

/// <summary>
/// Reads a tenant's overrides once a minute at most: a change from the platform console takes
/// effect within a minute in every process, with no message to miss. The tenants table is not
/// tenant-scoped, so no RLS scope is needed to read one row of it.
/// </summary>
public sealed class TenantLimitsReader(IServiceScopeFactory scopes, IMemoryCache cache) : ITenantLimits
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);

    public async Task<long?> GetAsync(Guid tenantId, string key, CancellationToken ct)
    {
        var limit = TenantLimits.Get(key);
        var overrides = await cache.GetOrCreateAsync(("tenant-limits", tenantId), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            var json = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString()).Select(t => t.LimitsJson).FirstOrDefaultAsync(ct);
            return TenantLimits.Parse(json);
        });
        return overrides!.TryGetValue(key, out var value) ? value : limit.Default;
    }

    /// <summary>Drops this process's copy: the console's own write is seen at once here.</summary>
    public void Evict(Guid tenantId) => cache.Remove(("tenant-limits", tenantId));
}
