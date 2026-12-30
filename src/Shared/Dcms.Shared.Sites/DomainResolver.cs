using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Dcms.Shared.Data.Rls;

using Dcms.Shared.Data;
namespace Dcms.Shared.Sites;

/// <param name="NoIndex">The domain serves a publishing branch, not release: kept out of search.</param>
public sealed record SiteRoute(Guid TenantId, string TenantSlug, Guid SiteId, string ArtifactPrefix, bool NoIndex = false)
{
    /// <summary>The environment the site is one of (ADR 0028); a host serves exactly one.</summary>
    public Guid EnvironmentId { get; init; }

    /// <summary>Its name, for the <c>X-Dcms-Environment</c> the delivery plane sets from it.</summary>
    public string EnvironmentName { get; init; } = TenantEnvironment.Production;

    /// <summary>What search engines may see of the site (#648), applied by site-host on every request.</summary>
    public SiteSearchSettings Search { get; init; } = SiteSearchSettings.Default;

    /// <summary>Only a Mode D site lists its pages itself; every other sitemap is what its people enter.</summary>
    public SiteRenderMode RenderMode { get; init; }

    /// <summary>Whether this site has a sitemap: Mode D always, any other once its people list a page.</summary>
    public bool HasSitemap => RenderMode == SiteRenderMode.ReactBuilder || Search.Include.Count > 0;

    /// <summary>An audit build's address (#649): served until then, and never cached past it.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Whether search engines may index anything here: not a branch's domain, not a hidden site.</summary>
    public bool Indexable => !NoIndex && Search.Indexable;
}

/// <summary>
/// Resolves an incoming Host header to the tenant + active build artifacts.
/// Only verified domains linked to a site with a succeeded build resolve.
/// Cached in-memory (short TTL); invalidated on site.published / domain events.
/// </summary>
public sealed class DomainResolver(IServiceProvider services, IMemoryCache cache)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    /// <summary>Short: the names nobody has are a stranger's to make up, and each one is kept in memory.</summary>
    private static readonly TimeSpan MissTtl = TimeSpan.FromSeconds(10);

    /// <summary>The longest name DNS allows.</summary>
    private const int MaxHostname = 253;

    public async Task<SiteRoute?> ResolveAsync(string host, CancellationToken ct)
    {
        var hostname = Normalize(host);
        if (hostname.Length > MaxHostname)
        {
            return null;
        }
        if (cache.TryGetValue<SiteRoute?>(Key(hostname), out var cached))
        {
            return cached;
        }

        var zone = SiteBuild.ManagedZone(services.GetService<Microsoft.Extensions.Configuration.IConfiguration>()?["Domains:ManagedZone"]);
        var route = AuditToken(hostname, zone) is { } token ? await LoadAuditAsync(token, ct) : await LoadAsync(hostname, ct);
        var until = DateTimeOffset.UtcNow + (route is null ? MissTtl : Ttl);
        cache.Set(Key(hostname), route, route?.ExpiresAt is { } expires && expires < until ? expires : until);
        return route;
    }

    /// <summary>
    /// TLS gate for the edge: a hostname may be issued a certificate only if it is
    /// a verified domain linked to a site (a published build is not required — the
    /// cert can be minted ahead of the first publish).
    /// </summary>
    public async Task<bool> IsTlsAllowedAsync(string host, CancellationToken ct)
    {
        var hostname = Normalize(host);
        // Every tenant's verified domains: the answer is platform-wide by nature (ADR 0015).
        using var rls = RlsScope.Platform();
        using var scope = services.CreateScope();
        var tenancy = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        return await tenancy.Domains.IgnoreTenantFilter().AsNoTracking()
            .AnyAsync(d => d.Hostname == hostname && d.VerifiedAt != null && d.SiteId != null, ct);
    }

    /// <summary>
    /// Every hostname that may hold a certificate right now.
    ///
    /// <para>The edge asks for this so it can issue ahead of the first visitor instead of inside
    /// their TLS handshake. That distinction is not a nicety: a full ACME order routinely takes
    /// longer than a handshake can wait, so a domain whose certificate is only ever attempted
    /// on demand fails the first visit, records a failure, backs off, and fails the next one
    /// further away — which is what an empty certificate store looks like from a browser.</para>
    ///
    /// <para>Answered here rather than read from tenancy by the edge, for the same reason
    /// <c>IsTlsAllowedAsync</c> is: the edge is the most exposed process on the platform and
    /// holds no grant on <c>tenancy.domains</c>. This is the same query it already trusts us
    /// for, returning the set instead of one answer.</para>
    /// </summary>
    public async Task<IReadOnlyList<string>> TlsAllowedHostnamesAsync(CancellationToken ct)
    {
        // Every tenant's verified domains: the answer is platform-wide by nature (ADR 0015).
        using var rls = RlsScope.Platform();
        using var scope = services.CreateScope();
        var tenancy = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        return await tenancy.Domains.IgnoreTenantFilter().AsNoTracking()
            .Where(d => d.VerifiedAt != null && d.SiteId != null)
            .Select(d => d.Hostname)
            .OrderBy(h => h)
            .ToListAsync(ct);
    }

    public void Invalidate(string host) => cache.Remove(Key(Normalize(host)));

    public void InvalidateAll()
    {
        // MemoryCache has no clear-all; entries expire within the TTL. Site-level
        // invalidation is keyed by host, handled by Invalidate where the host is known.
    }

    // The conditions below, in this order, are DomainServing.NotServingBecause's: keep the two in step.
    private async Task<SiteRoute?> LoadAsync(string hostname, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var tenancy = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        var sites = scope.ServiceProvider.GetRequiredService<SitesDbContext>();

        // The hostname is what says whose site this is, so only this lookup is platform-wide;
        // the site and build after it are read as the domain's tenant (ADR 0015).
        Domain? domain;
        using (RlsScope.Platform())
        {
            domain = await tenancy.Domains.IgnoreTenantFilter().AsNoTracking()
                .FirstOrDefaultAsync(d => d.Hostname == hostname && d.VerifiedAt != null && d.SiteId != null, ct);
        }
        if (domain?.SiteId is not { } siteId)
        {
            return null;
        }
        // The site is the domain's environment's (ADR 0028), and so is everything read after it.
        using var rls = RlsScope.Environment(domain.TenantId, domain.EnvironmentId);

        var site = await sites.Sites.IgnoreTenantFilter().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == siteId, ct);
        // A domain linked to a publishing branch serves that branch's live build (#277).
        var activeBuildId = domain.Branch is null
            ? site?.ActiveBuildId
            : await sites.PublishBranches.IgnoreTenantFilter().AsNoTracking()
                .Where(b => b.SiteId == siteId && b.Branch == domain.Branch)
                .Select(b => b.ActiveBuildId)
                .FirstOrDefaultAsync(ct);
        if (site is null || activeBuildId is not { } buildId)
        {
            return null;
        }

        var build = await sites.Builds.IgnoreTenantFilter().AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == buildId, ct);
        if (build is null)
        {
            return null;
        }

        var tenant = await tenancy.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == domain.TenantId.ToString(), ct);
        if (tenant is null)
        {
            return null;
        }

        // The delivery-plane half of suspension, and the half that actually matters: stopping
        // an operator's admin access while the public site keeps serving would suspend nothing
        // anyone can see. Enforced here rather than at the endpoint because every route to a
        // tenant's content goes through this resolver.
        //
        // Treated as "no route" rather than a distinct status: the caller is an anonymous
        // visitor on the public internet, and whether a hostname is unclaimed, unpublished or
        // suspended is not their business. TenantStatusInvalidator drops the cached entry the
        // moment the status changes, so this does not wait out the five-minute TTL.
        if (tenant.Status == TenantStatus.Suspended)
        {
            return null;
        }

        var environmentName = domain.EnvironmentId == domain.TenantId
            ? TenantEnvironment.Production
            : await tenancy.Environments.IgnoreTenantFilter().AsNoTracking()
                .Where(e => e.Id == domain.EnvironmentId).Select(e => e.Name).FirstOrDefaultAsync(ct);
        if (environmentName is null)
        {
            return null;
        }
        return new SiteRoute(domain.TenantId, tenant.Identifier, siteId, build.ArtifactPrefix, NoIndex: domain.Branch is not null)
        {
            EnvironmentId = domain.EnvironmentId,
            EnvironmentName = environmentName,
            Search = SiteSearchSettings.Parse(site.SearchSettingsJson),
            RenderMode = site.RenderMode,
        };
    }

    private static string Normalize(string host)
    {
        var h = host.Split(':')[0].Trim().ToLowerInvariant();
        return h;
    }

    private static string Key(string hostname) => $"siteroute:{hostname}";

    public const string AuditHostPrefix = SiteBuild.AuditHostPrefix;

    /// <summary>
    /// The token an audit build's address carries — <c>audit-{32 lowercase hex}.{zone}</c>, under the
    /// platform's own managed zone and nowhere else; null for any other host.
    /// </summary>
    public static string? AuditToken(string hostname, string zone)
    {
        return HexLabel(hostname, zone, AuditHostPrefix);
    }

    /// <summary>
    /// The site whose preview runner this address is, <c>run-{site id}.{zone}</c> (ADR 0052); null for
    /// any other host. Nothing is looked up: the runner is the same static page for every site, and has
    /// an address for each so that one site's code never shares a browser origin with another's.
    /// </summary>
    public static Guid? RunnerSite(string host, string zone) =>
        HexLabel(Normalize(host), zone, SiteBuild.RunnerHostPrefix) is { } id ? Guid.ParseExact(id, "N") : null;

    /// <summary>The 32 lowercase hex digits after <paramref name="prefix"/> in the zone's own first label.</summary>
    private static string? HexLabel(string hostname, string zone, string prefix)
    {
        var dot = hostname.IndexOf('.');
        if (dot < 0 || !string.Equals(hostname[(dot + 1)..], zone, StringComparison.Ordinal)) return null;
        var label = hostname[..dot];
        if (!label.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var hex = label[prefix.Length..];
        return hex.Length == 32 && hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? hex : null;
    }

    /// <summary>
    /// An audit build (#649), at the address PageSpeed Insights is given: the unpublished site as it
    /// would be served live (its search settings, no forced noindex — that would fail the SEO audit),
    /// until it expires. Found platform-wide by its token, as a domain is by its name.
    /// </summary>
    private async Task<SiteRoute?> LoadAuditAsync(string token, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var tenancy = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        var sites = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
        SiteBuild? build;
        using (RlsScope.Platform())
        {
            build = await sites.Builds.IgnoreTenantFilter().AsNoTracking()
                .FirstOrDefaultAsync(b => b.AuditToken == token, ct);
        }
        if (build is null || build.Status != SiteBuildStatus.Succeeded || build.AuditExpiresAt is not { } expires || expires <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        using var rls = RlsScope.Environment(build.TenantId, build.EnvironmentId);
        var site = await sites.Sites.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(s => s.Id == build.SiteId, ct);
        var tenant = await tenancy.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == build.TenantId.ToString(), ct);
        if (site is null || tenant is null || tenant.Status == TenantStatus.Suspended)
        {
            return null;
        }
        var environmentName = build.EnvironmentId == build.TenantId
            ? TenantEnvironment.Production
            : await tenancy.Environments.IgnoreTenantFilter().AsNoTracking()
                .Where(e => e.Id == build.EnvironmentId).Select(e => e.Name).FirstOrDefaultAsync(ct);
        if (environmentName is null)
        {
            return null;
        }
        return new SiteRoute(build.TenantId, tenant.Identifier, site.Id, build.ArtifactPrefix)
        {
            EnvironmentId = build.EnvironmentId,
            EnvironmentName = environmentName,
            Search = SiteSearchSettings.Parse(site.SearchSettingsJson),
            RenderMode = site.RenderMode,
            ExpiresAt = expires,
        };
    }
}
