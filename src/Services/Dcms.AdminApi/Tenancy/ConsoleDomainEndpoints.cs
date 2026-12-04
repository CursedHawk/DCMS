using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Edge;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// A tenant's domains for the platform console (#696): every environment's, or one's, each with
/// what it serves, why it does not when it does not (the edge's own conditions,
/// <see cref="DomainServing.NotServingBecause"/>), the TXT record it still needs, and its
/// certificate: its own, a platform wildcard that covers it, or none. Plus a live DNS look and a
/// certificate reissue, the two things an operator helping a tenant needs.
/// </summary>
public static class ConsoleDomainEndpoints
{
    internal const string Managed = "dcms-managed";
    private const string ConsoleOnly = "A platform operator route, for the platform console: not a workspace operation.";

    public static IEndpointRouteBuilder MapConsoleDomainEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/tenants/{tenantId:guid}/domains", async (
            Guid tenantId, Guid? environment, ConsoleCaller console, TenancyDbContext db, SitesDbContext sites,
            EdgeDbContext edge, EnvironmentStore environments, TimeProvider clock, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct) is not { } tenant)
            {
                return Results.NotFound();
            }
            var names = (await environments.ListAsync(tenantId, ct)).ToDictionary(e => e.Id, e => e.Name);

            // rls: platform -- one tenant's domains, sites and builds in every environment, named by tenant.
            using var rls = RlsScope.Platform();
            var domains = await db.Domains.IgnoreTenantFilter().AsNoTracking()
                .Where(d => d.TenantId == tenantId && (environment == null || d.EnvironmentId == environment))
                .OrderBy(d => d.EnvironmentId == tenantId ? 0 : 1).ThenByDescending(d => d.IsPrimary).ThenBy(d => d.Hostname)
                .ToListAsync(ct);
            var siteIds = domains.Where(d => d.SiteId != null).Select(d => d.SiteId!.Value).Distinct().ToList();
            var linked = await sites.Sites.IgnoreTenantFilter().AsNoTracking()
                .Where(s => s.TenantId == tenantId && siteIds.Contains(s.Id))
                .Select(s => new { s.Id, s.Name, s.ActiveBuildId })
                .ToDictionaryAsync(s => s.Id, ct);
            var branches = await sites.PublishBranches.IgnoreTenantFilter().AsNoTracking()
                .Where(b => b.TenantId == tenantId && siteIds.Contains(b.SiteId))
                .Select(b => new { b.SiteId, b.Branch, b.ActiveBuildId })
                .ToListAsync(ct);
            Guid? Active(Domain d) => d.SiteId is not { } siteId ? null
                : d.Branch is null ? linked.GetValueOrDefault(siteId)?.ActiveBuildId
                : branches.FirstOrDefault(b => b.SiteId == siteId && b.Branch == d.Branch)?.ActiveBuildId;
            var activeIds = domains.Select(Active).OfType<Guid>().ToList();
            var builds = (await sites.Builds.IgnoreTenantFilter().AsNoTracking()
                .Where(b => b.TenantId == tenantId && activeIds.Contains(b.Id)).Select(b => b.Id).ToListAsync(ct)).ToHashSet();

            var hostnames = domains.Select(d => d.Hostname).ToList();
            var certificates = await edge.Certificates.AsNoTracking()
                .Where(c => hostnames.Contains(c.Hostname))
                .Select(c => new
                {
                    c.Hostname, c.Source, c.Issuer, c.NotAfter, c.LastError, c.ConsecutiveFailures,
                    HasKey = c.EncryptedPrivateKey != "", ReissueRequested = c.ReissueRequestedAt != null,
                })
                .ToDictionaryAsync(c => c.Hostname, ct);
            var coveredBy = CertificateCoverage.Matcher(await edge.Certificates.AsNoTracking().ManagedNames(clock.GetUtcNow()).ToListAsync(ct));

            return Results.Ok(domains.Select(d =>
            {
                var site = d.SiteId is { } siteId ? linked.GetValueOrDefault(siteId) : null;
                var active = Active(d);
                var own = certificates.GetValueOrDefault(d.Hostname);
                var wildcard = own is { HasKey: true } ? null : coveredBy(d.Hostname);
                return new
                {
                    id = d.Id,
                    hostname = d.Hostname,
                    environment = new { id = d.EnvironmentId, name = names.GetValueOrDefault(d.EnvironmentId, "?") },
                    // Provided: an address under the platform's zone, made and verified for the tenant.
                    kind = d.VerificationToken == Managed ? "provided" : "custom",
                    primary = d.IsPrimary,
                    branch = d.Branch,
                    createdAt = d.CreatedAt,
                    verifiedAt = d.VerifiedAt,
                    txt = d.VerifiedAt is null ? new { name = $"{DomainEndpoints.TxtPrefix}.{d.Hostname}", value = d.VerificationToken } : null,
                    site = d.SiteId is { } id ? new { id, name = site?.Name } : null,
                    notServing = DomainServing.NotServingBecause(
                        verified: d.VerifiedAt != null, linked: d.SiteId != null, siteExists: site is not null,
                        published: active is { } build && builds.Contains(build), tenantSuspended: tenant.Status == TenantStatus.Suspended),
                    certificate = own is { HasKey: true }
                        ? new Certificate("own", null, own.Source.ToString(), own.Issuer, own.NotAfter, own.LastError, own.ConsecutiveFailures, own.ReissueRequested)
                        : wildcard is not null
                            ? new Certificate("wildcard", wildcard, CertificateSource.DcmsManaged.ToString(), null, null, null, 0, false)
                            // None yet: a failed issuance leaves a row without a key, and its error.
                            : new Certificate("none", null, null, null, null, own?.LastError, own?.ConsecutiveFailures ?? 0, own?.ReissueRequested ?? false),
                };
            }));
        })
            .RequireAuthorization()
            .AllowConsoleService(
                "the platform console's tenant page shows the tenant's domains; its API holds dcms.console and "
                + "has already checked the operator holds platform:tenants:read.")
            .NotForCli(ConsoleOnly);

        // What DNS says about the domain now: never stored, so it never goes stale.
        app.MapPost("/api/admin/tenants/{tenantId:guid}/domains/{domainId:guid}/dns-check", async (
            Guid tenantId, Guid domainId, ConsoleCaller console, TenancyDbContext db, DnsTxtLookup dns,
            IConfiguration config, TimeProvider clock, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (await FindAsync(db, tenantId, domainId, ct) is not { } domain) return Results.NotFound();

            var zone = SiteBuild.ManagedZone(config["Domains:ManagedZone"]);
            var txtName = $"{DomainEndpoints.TxtPrefix}.{domain.Hostname}";
            try
            {
                var txt = await dns.GetTxtRecordsAsync(txtName, ct);
                var (cnames, addresses) = await dns.GetAddressesAsync(domain.Hostname, ct);
                var (_, platform) = await dns.GetAddressesAsync(zone, ct);
                return Results.Ok(new
                {
                    checkedAt = clock.GetUtcNow(),
                    txt = new { name = txtName, expected = domain.VerificationToken, found = txt, matches = txt.Contains(domain.VerificationToken) },
                    cnames,
                    addresses,
                    platformAddresses = platform,
                    // Reaches this platform when every address it resolves to is one of the platform's.
                    pointsHere = addresses.Count > 0 && addresses.All(platform.Contains),
                });
            }
            catch (DnsClient.DnsResponseException e)
            {
                return Results.Ok(new { checkedAt = clock.GetUtcNow(), error = e.Message });
            }
        })
            .RequireAuthorization()
            .AuditExempt("Asks DNS about a domain and stores nothing.")
            .AllowConsoleService(
                "the platform console checks a tenant domain's DNS; its API holds dcms.console and has already "
                + "checked the operator holds platform:tenants:read.")
            .NotForCli(ConsoleOnly);

        app.MapPost("/api/admin/tenants/{tenantId:guid}/domains/{domainId:guid}/certificate/reissue", async (
            Guid tenantId, Guid domainId, ConsoleCaller console, TenancyDbContext db, EdgeDbContext edge,
            IEventPublisher events, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (await FindAsync(db, tenantId, domainId, ct) is not { } domain) return Results.NotFound();
            audit.Declared?.Platform().For("domain", domain.Id, domain.Hostname).With("tenant", tenantId);
            return await DomainCertificateEndpoints.ReissueAsync(domain, edge, events, ct);
        })
            .RequireAuthorization()
            .WithAudit(AuditActions.PlatformTenantDomainCertificateReissued, "domain")
            .AllowConsoleService(
                "the platform console asks for a tenant domain's certificate again; its API holds dcms.console and "
                + "has already checked the operator holds platform:certificates:manage.")
            .NotForCli(ConsoleOnly);

        return app;
    }

    /// <param name="State"><c>own</c> (the domain's), <c>wildcard</c> (a platform certificate covers it) or <c>none</c>.</param>
    private sealed record Certificate(
        string State, string? CoveredBy, string? Source, string? Issuer, DateTimeOffset? NotAfter,
        string? LastError, int Failures, bool ReissueRequested);

    private static async Task<Domain?> FindAsync(TenancyDbContext db, Guid tenantId, Guid domainId, CancellationToken ct)
    {
        // rls: platform -- a domain of the tenant named, in whichever environment it is.
        using var rls = RlsScope.Platform();
        return await db.Domains.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(d => d.Id == domainId && d.TenantId == tenantId, ct);
    }
}
