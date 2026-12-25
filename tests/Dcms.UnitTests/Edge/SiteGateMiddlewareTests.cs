using Dcms.Edge.Auth;
using Dcms.Edge.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace Dcms.UnitTests.Edge;

/// <summary>
/// The gate as the edge runs it (ADR 0022): on what the tenant-sites route would proxy and
/// nothing else, closed until the rules are known, and refusing paths it could misread. With
/// site sign-in not configured, a gated path is a 503 — never the page.
/// </summary>
public class SiteGateMiddlewareTests
{
    private static readonly SiteGateEntry Corp = new(Guid.NewGuid(), "corp",
    [
        new SiteRule("/portal/news", SiteAccess.Public),
        new SiteRule("/portal", SiteAccess.SignedIn),
    ]);

    [Theory]
    [InlineData("corp.example", "/", 200)]
    [InlineData("corp.example", "/about", 200)]
    [InlineData("corp.example", "/portal/news/today", 200)]
    [InlineData("corp.example", "/portal", 503)]
    [InlineData("corp.example", "/portal_reports.html", 503)]
    [InlineData("CORP.example.", "/Portal/x", 503)]
    [InlineData("corp.example", "/portal%2Fx", 400)]
    [InlineData("corp.example", "/a\\portal", 400)]
    [InlineData("other.example", "/portal", 200)]
    public async Task A_tenant_site_request_meets_its_hosts_rules(string host, string path, int expected) =>
        (await SendAsync(Loaded(), host, path, tenantSite: true)).Should().Be(expected);

    [Fact]
    public async Task The_edges_own_endpoints_are_never_gated() =>
        // /.edge/site/signin is the edge's, not the tenant's: under a "/" rule it must still answer.
        (await SendAsync(Loaded(new SiteGateEntry(Corp.TenantId, "corp", [new SiteRule("/", SiteAccess.SignedIn)])),
            "corp.example", "/.edge/site/signin", tenantSite: false)).Should().Be(200);

    [Fact]
    public async Task A_path_that_only_looks_like_the_edges_is_judged_like_any_other() =>
        (await SendAsync(Loaded(new SiteGateEntry(Corp.TenantId, "corp", [new SiteRule("/", SiteAccess.SignedIn)])),
            "corp.example", "/.edge/anything", tenantSite: true)).Should().Be(503);

    [Fact]
    public async Task Before_the_rules_are_read_no_tenant_site_is_served() =>
        (await SendAsync(new SiteGates(), "anything.example", "/", tenantSite: true)).Should().Be(503);

    [Fact]
    public async Task Before_the_rules_are_read_the_platform_is_unaffected() =>
        (await SendAsync(new SiteGates(), "admin.example", "/", tenantSite: false)).Should().Be(200);

    private static SiteGates Loaded(SiteGateEntry? entry = null)
    {
        var gates = new SiteGates();
        gates.Replace(new Dictionary<string, SiteGateEntry>(StringComparer.OrdinalIgnoreCase) { ["corp.example"] = entry ?? Corp });
        return gates;
    }

    [Theory]
    [InlineData("/sitemap.xml")]
    [InlineData("/Sitemap.xml/")]
    public async Task A_gated_sites_sitemap_is_told_which_pages_need_signing_in(string path) =>
        // Only the gated prefix: /portal/news is public and stays listed (#343). However the
        // path is spelled, since site-host's routing is more forgiving than an exact compare.
        (await SendAsync(Loaded(), "corp.example", path, tenantSite: true,
            seen: c => c.Request.Headers[Dcms.Shared.Data.Sites.SitemapPages.GatedPrefixesHeader].ToString().Should().Be("%2Fportal")))
            .Should().Be(200);

    /// <summary>
    /// The person's own token goes along with a write only from the site's own pages: tenant sites
    /// under one domain are same-site, so another tenant's page could post with this one's cookie.
    /// </summary>
    [Theory]
    [InlineData("GET", null, null, true)]
    [InlineData("POST", "https://corp.example", "same-origin", true)]
    [InlineData("POST", "https://evil.example", "same-site", false)]
    [InlineData("POST", null, "cross-site", false)]
    [InlineData("DELETE", "https://evil.example", null, false)]
    public void A_write_from_another_site_is_not_sent_as_the_signed_in_person(string method, string? origin, string? fetchSite, bool forwarded)
    {
        var context = new DefaultHttpContext();
        (context.Request.Method, context.Request.Scheme, context.Request.Host) = (method, "https", new HostString("corp.example"));
        if (origin is not null) context.Request.Headers.Origin = origin;
        if (fetchSite is not null) context.Request.Headers["Sec-Fetch-Site"] = fetchSite;

        SiteAuthentication.ForwardSession(context, new SiteSession(
            Corp.TenantId, "ada", null, null, [], "realm-token", "refresh", DateTimeOffset.UtcNow.AddHours(1)));

        context.Request.Headers.ContainsKey(SiteAuthentication.RealmTokenHeader).Should().Be(forwarded);
    }

    private static async Task<int> SendAsync(SiteGates gates, string host, string path, bool tenantSite, Action<HttpContext>? seen = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(gates)
            // Site sign-in not configured: the gate must refuse rather than serve.
            .AddSingleton(Options.Create(new EdgeAuthOptions()))
            .BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseSiteGates();
        app.Run(context =>
        {
            seen?.Invoke(context);
            context.Response.StatusCode = 200;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Host = new HostString(host);
        context.Request.Path = path;
        context.SetEndpoint(tenantSite
            ? new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new RouteModel(
                new RouteConfig { RouteId = "tenant-sites", Metadata = new Dictionary<string, string> { [PlatformRoutes.PublicPlaneMetadataKey] = "true" } },
                cluster: null, HttpTransformer.Default)), "tenant-sites")
            : new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "edge"));
        await app.Build()(context);
        return context.Response.StatusCode;
    }
}

/// <summary>
/// <c>/.edge/site/access</c>, a single-page app's route guard (ADR 0022): the gate's own decision
/// for a path, as a word, so the guard can never disagree with what a direct load would get.
/// </summary>
public class SiteAccessDecisionTests
{
    private static readonly Guid Staff = Guid.NewGuid();

    private static readonly SiteGateEntry Corp = new(Guid.NewGuid(), "corp",
    [
        new SiteRule("/portal/news", SiteAccess.Public),
        new SiteRule("/portal/admin", SiteAccess.Groups, [Staff]),
        new SiteRule("/portal", SiteAccess.SignedIn),
    ]);

    private static SiteSession As(params Guid[] groups) =>
        new(Corp.TenantId, "u", null, null, groups, "a", "r", DateTimeOffset.UtcNow.AddMinutes(5));

    [Theory]
    [InlineData("/", null, "allow")]
    [InlineData("/portal/news/today?x=1", null, "allow")]
    [InlineData("/portal", null, "signin")]
    [InlineData("/portal/x#top", null, "signin")]
    [InlineData("/portal_x.html", null, "signin")]
    [InlineData("/portal/admin", "member", "allow")]
    [InlineData("/portal/admin", "outsider", "forbidden")]
    [InlineData("/portal%2Fadmin", "member", "forbidden")]
    public void Answers_as_the_gate_would(string path, string? who, string expected) =>
        SiteAuthentication.AccessOf(Corp, path, who switch { "member" => As(Staff), "outsider" => As(), _ => null }, sitesEnabled: true)
            .Should().Be(expected);

    [Fact]
    public void A_host_without_rules_is_open() =>
        SiteAuthentication.AccessOf(null, "/anything", null, sitesEnabled: true).Should().Be("allow");

    [Fact]
    public void Rules_the_edge_cannot_sign_anyone_in_for_are_unavailable() =>
        SiteAuthentication.AccessOf(Corp, "/portal", null, sitesEnabled: false).Should().Be("unavailable");
}

/// <summary>
/// An API call to a gated path without a session, with site sign-in configured: a problem
/// document a single-page app can act on, never a redirect to a sign-in page it cannot follow.
/// </summary>
public class SiteGateRefusalTests
{
    [Fact]
    public async Task An_api_call_without_a_session_is_told_to_sign_in()
    {
        var gates = new SiteGates();
        gates.Replace(new Dictionary<string, SiteGateEntry> { ["corp.example"] = new(Guid.NewGuid(), "corp", [new SiteRule("/portal", SiteAccess.SignedIn)]) });
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(gates)
            .AddSingleton(Options.Create(new EdgeAuthOptions { ClientSecret = "s", Authority = "https://id.example", SitesSecret = "x" }))
            .AddAuthentication().AddCookie(SiteAuthentication.CookieScheme).Services
            .BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseSiteGates();
        app.Run(_ => throw new InvalidOperationException("a gated call must not reach the site"));

        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Host = new HostString("corp.example");
        context.Request.Path = "/portal/api/items";
        context.Request.Headers.Accept = "application/json";
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new RouteModel(
            new RouteConfig { RouteId = "tenant-sites", Metadata = new Dictionary<string, string> { [PlatformRoutes.PublicPlaneMetadataKey] = "true" } },
            cluster: null, HttpTransformer.Default)), "tenant-sites"));
        await app.Build()(context);

        context.Response.StatusCode.Should().Be(401);
        context.Response.ContentType.Should().StartWith("application/problem+json");
        context.Response.Body.Position = 0;
        var body = await System.Text.Json.JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        body.RootElement.GetProperty("error").GetString().Should().Be("signin_required");
        body.RootElement.GetProperty("signInUrl").GetString().Should().Be("/.edge/site/signin");
    }
}
