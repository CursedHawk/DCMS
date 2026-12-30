using Dcms.Shared.Data.Audit;
using Dcms.SiteHost;
using Dcms.Shared.Data.Media;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Hosting;
using Dcms.Shared.Messaging;
using Dcms.Shared.Sites;
using Dcms.Shared.Storage;
using Microsoft.AspNetCore.HttpOverrides;
using Dcms.Shared.Data.Rls;

var builder = WebApplication.CreateBuilder(args);
builder.AddDcmsServiceDefaults("site-host");
builder.Services.AddDcmsMessaging(builder.Configuration);
builder.Services.AddDcmsObjectStorage(builder.Configuration);
builder.Services.AddMemoryCache();
builder.Services.AddHttpForwarder();

// Reads tenancy + sites with no ambient tenant (resolution is by Host header).
builder.Services.AddDcmsTenancyData(builder.Configuration);
builder.Services.AddDcmsSitesData(builder.Configuration);
builder.Services.AddDcmsAuditData(builder.Configuration);
// ADR 0015: sets app.tenant_id / app.scope per unit of work when Rls:Enforce is on; absent otherwise.
builder.Services.AddDcmsRlsEnforcement(builder.Configuration);
builder.Services.AddNullTenantContext();
// Host -> site, with its invalidators: suspension has to reach the delivery plane promptly, not at
// the next cache TTL. Shared with content-api, which serves a site's /api itself.
builder.Services.AddDcmsSiteRouting();
builder.Services.AddSingleton<SiteArtifactCache>();

var contentApi = builder.Configuration["Services:ContentApi"] ?? "http://localhost:5003";
builder.Services.AddSitemap(contentApi);

var app = builder.Build();
// First in the pipeline, so an exception anywhere below it becomes a ProblemDetails
// carrying the trace id instead of a bare Kestrel 500 with no body and nothing to quote.
app.UseDcmsProblemDetails();

// The edge terminates TLS and forwards over the compose network, so without this every request
// here looks like it came from the edge — including the client address site-host stamps onto the
// requests it proxies to content-api, which is what content-api's rate limiter partitions on.
var forwardedHeaders = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
};
// Only reachable through the edge on the internal network, so every upstream is trusted.
forwardedHeaders.KnownIPNetworks.Clear();
forwardedHeaders.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeaders);

app.UseDcmsSecurityHeaders();
app.UseSiteRunner(builder.Configuration);
app.MapDcmsDefaultEndpoints();

// TLS authorization for the edge: 200 only for verified+linked domains, so certificates are
// never issued for hostnames we don't actually host -- a public IP attracts names strangers
// have pointed at it, and issuing for those spends our CA budget on their domains.
app.MapGet("/internal/tls-allowed", async (string? domain, DomainResolver resolver, CancellationToken ct) =>
    !string.IsNullOrWhiteSpace(domain) && await resolver.IsTlsAllowedAsync(domain, ct)
        ? Results.Ok()
        : Results.NotFound());

// The same question asked for every domain at once, so the edge can issue AHEAD of the first
// visitor rather than inside their handshake. See DomainResolver.TlsAllowedHostnamesAsync for
// why that difference decides whether a domain ever gets a certificate at all.
//
// Internal only: it is not routed from any public host, so the compose network is the only way
// to reach it -- the same footing as /internal/tls-allowed, which has always returned the same
// fact one hostname at a time.
app.MapGet("/internal/tls-hostnames", async (DomainResolver resolver, CancellationToken ct) =>
    Results.Ok(await resolver.TlsAllowedHostnamesAsync(ct)));

app.MapApiProxy(contentApi);   // /api, /hub → content-api, for any that reach here rather than the edge's direct route
app.MapSitemap();              // /sitemap.xml, /robots.txt — the site's own, else made (#343)
app.MapSiteHost();             // everything else → static artifacts
await app.RunAsync();
