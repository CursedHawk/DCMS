using Dcms.Edge;
using Dcms.Edge.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Yarp.ReverseProxy.Configuration;

namespace Dcms.UnitTests.Edge;

/// <summary>
/// The edge's route table is the entire public ingress expressed as data, and the failure mode
/// of getting it wrong is traffic silently reaching the wrong service — a 404 on every tenant
/// domain, or admin-api answering for the platform console's own API. A config file encoded
/// this as block ordering and had no test at all; this is the port's replacement for reading it
/// carefully.
///
/// <para>Paths are matched with ASP.NET's own <see cref="TemplateMatcher"/>, the engine YARP
/// matches with, so these assertions test the patterns rather than a re-implementation of them.
/// Selection then follows YARP's documented contract: among routes whose host and path both
/// match, the lowest <see cref="RouteConfig.Order"/> wins.</para>
/// </summary>
public class PlatformRouteTableTests
{
    private const string Admin = "admin.example.test";
    private const string Platform = "platform.example.test";
    private const string Auth = "auth.example.test";
    private const string Grafana = "grafana.example.test";
    private const string Git = "git.example.test";
    private const string Landing = "example.test";

    private static readonly EdgeOptions Options = new()
    {
        AdminHost = Admin,
        PlatformHost = Platform,
        AuthHost = Auth,
        GrafanaHost = Grafana,
        GitHost = Git,
        LandingHost = Landing,
    };

    private static readonly IReadOnlyList<RouteConfig> Routes = PlatformRoutes.Build(Options).Routes;
    private static readonly IReadOnlyList<ClusterConfig> Clusters = PlatformRoutes.Build(Options).Clusters;

    [Theory]
    // ---- The auth host: everything identity serves, and nowhere else ----
    [InlineData(Auth, "/connect/authorize", PlatformRoutes.Identity)]
    [InlineData(Auth, "/connect/token", PlatformRoutes.Identity)]
    [InlineData(Auth, "/account/login", PlatformRoutes.Identity)]
    [InlineData(Auth, "/signin-google", PlatformRoutes.Identity)]
    [InlineData(Auth, "/.well-known/openid-configuration", PlatformRoutes.Identity)]
    [InlineData(Auth, "/", PlatformRoutes.Identity)]
    // ---- Admin host ----
    [InlineData(Admin, "/api/admin/domains", PlatformRoutes.AdminApi)]
    [InlineData(Admin, "/hub/ws", PlatformRoutes.AdminSpa)] // no hub on this host: the console's are under /api/hub
    [InlineData(Admin, "/", PlatformRoutes.AdminSpa)]
    [InlineData(Admin, "/sites/123/edit", PlatformRoutes.AdminSpa)]
    // ---- Platform host: the two specific /api prefixes must out-rank the general one ----
    [InlineData(Platform, "/api/platform/observability", PlatformRoutes.PlatformApi)]
    [InlineData(Platform, "/api/identity/users", PlatformRoutes.Identity)]
    // Nothing on the console host reaches admin-api. A stale bundle asking for one lands on the
    // SPA catch-all and gets 200 text/html, which is precisely why this route was removed last:
    // the http client hands that string to the query, and the page is blank with no error.
    [InlineData(Platform, "/api/admin/tenants", PlatformRoutes.PlatformSpa)]
    [InlineData(Platform, "/", PlatformRoutes.PlatformSpa)]
    // ---- The two third-party consoles ----
    [InlineData(Grafana, "/d/abc/dashboard", PlatformRoutes.Grafana)]
    [InlineData(Git, "/dcms/site-1.git/info/refs", PlatformRoutes.Forgejo)]
    // ---- The public landing site, on the apex ----
    [InlineData(Landing, "/", PlatformRoutes.LandingSpa)]
    [InlineData(Landing, "/privacy-policy", PlatformRoutes.LandingSpa)]
    [InlineData(Landing, "/terms-of-service", PlatformRoutes.LandingSpa)]
    // A subdomain of the apex is not the apex: it stays a tenant's.
    [InlineData("www.example.test", "/", PlatformRoutes.SiteHost)]
    // ---- Tenant custom domains: anything not named above ----
    [InlineData("shop.tenant.example", "/", PlatformRoutes.SiteHost)]
    // A tenant's API and hub go straight to content-api, which resolves the Host; site-host is not in the path.
    [InlineData("shop.tenant.example", "/api/content/pages", PlatformRoutes.ContentApi)]
    [InlineData("shop.tenant.example", "/hub/chat", PlatformRoutes.ContentApi)]
    [InlineData("shop.tenant.example", "/connect/authorize", PlatformRoutes.SiteHost)]
    // The consoles' own hosts no longer serve authentication at all: /connect on the admin host
    // is the SPA's client-side router now, not the token endpoint.
    [InlineData(Admin, "/connect/authorize", PlatformRoutes.AdminSpa)]
    [InlineData(Platform, "/connect/token", PlatformRoutes.PlatformSpa)]
    public void Routes_every_host_and_path_the_platform_serves(string host, string path, string expectedCluster)
        => ResolveCluster(host, path).Should().Be(expectedCluster);

    /// <summary>
    /// ASP.NET routing is case-insensitive and the cookie-auth challenge redirects to the
    /// capitalised "/Account/Login" while the endpoints are mapped lowercase. A path-matching edge needs an
    /// explicit <c>(?i)</c> flag for this; route templates need none, and this asserts that
    /// rather than assuming it.
    /// </summary>
    [Theory]
    [InlineData("/Account/Login")]
    [InlineData("/ACCOUNT/login")]
    [InlineData("/Connect/Authorize")]
    public void Matches_identity_paths_case_insensitively(string path)
        => ResolveCluster(Auth, path).Should().Be(PlatformRoutes.Identity);

    /// <summary>
    /// On the admin host there is no /api/platform block, so it falls through to admin-api —
    /// exactly as it did before, where those two prefixes lived only on the platform host.
    /// Asserted so a later "tidy-up" that hoists them to both hosts is a failing test rather
    /// than a change of behaviour nobody noticed.
    /// </summary>
    [Fact]
    public void Platform_console_api_prefixes_are_scoped_to_the_platform_host()
        => ResolveCluster(Admin, "/api/platform/observability").Should().Be(PlatformRoutes.AdminApi);

    /// <summary>
    /// The catch-all must never out-rank a named host, or every operator request would be
    /// handed to site-host and 404 as an unverified domain.
    /// </summary>
    [Fact]
    public void Tenant_catch_all_never_wins_on_a_platform_host()
    {
        foreach (var host in new[] { Admin, Platform, Grafana, Git, Landing })
        {
            ResolveCluster(host, "/anything/at/all").Should().NotBe(PlatformRoutes.SiteHost,
                $"{host} is a platform-owned host");
        }
    }

    /// <summary>
    /// The tenant API routes match /api and /hub on any host, so every named host's own routes must
    /// out-rank them: a platform host's /api is its own service's, never content-api for a tenant.
    /// </summary>
    [Fact]
    public void Tenant_api_never_wins_on_a_platform_host()
    {
        ResolveCluster(Admin, "/api/admin/domains").Should().Be(PlatformRoutes.AdminApi);
        ResolveCluster(Platform, "/api/platform/observability").Should().Be(PlatformRoutes.PlatformApi);
        foreach (var host in new[] { Auth, Grafana, Git, Landing })
        {
            ResolveCluster(host, "/api/anything").Should().NotBe(PlatformRoutes.ContentApi, $"{host} is a platform-owned host");
        }
    }

    [Fact]
    public void Every_route_names_a_cluster_that_exists()
    {
        var clusterIds = Clusters.Select(c => c.ClusterId).ToHashSet();
        Routes.Should().OnlyContain(r => clusterIds.Contains(r.ClusterId!));
    }

    /// <summary>YARP rejects a config with duplicate route ids, which would take the edge down.</summary>
    [Fact]
    public void Route_ids_are_unique()
        => Routes.Select(r => r.RouteId).Should().OnlyHaveUniqueItems();

    [Fact]
    public void Every_cluster_has_a_destination()
        => Clusters.Should().OnlyContain(c => c.Destinations != null && c.Destinations.Count > 0);

    /// <summary>
    /// Only the tenant routes -- the catch-all and its API and hub -- serve anonymous visitors, and they
    /// are the only routes on which tenant-selection headers are scrubbed. If another route ever gains
    /// that mark, the scrubbing has widened to somewhere the admin SPA legitimately sends X-Dcms-Tenant.
    /// </summary>
    [Fact]
    public void Only_the_tenant_routes_are_marked_public_plane()
    {
        var marked = Routes
            .Where(r => r.Metadata?.ContainsKey(PlatformRoutes.PublicPlaneMetadataKey) == true)
            .Select(r => r.RouteId);
        marked.Should().BeEquivalentTo(["tenant-sites", "tenant-api", "tenant-hub"]);
    }

    /// <summary>
    /// The edge may present an operator's session as a bearer token on exactly two routes
    /// (ADR 0014), and every one of them is on the admin host.
    ///
    /// <para>Marking anything else would hand a caller the console's API token on a route that
    /// was never meant to carry one — the public tenant plane most of all, where the caller is
    /// an anonymous visitor. This is the assertion that makes adding a third a decision
    /// somebody had to change a test for; it already refused <c>admin-account-api</c> once.</para>
    /// </summary>
    [Fact]
    public void Only_the_admin_hosts_own_api_routes_are_authenticated_from_the_edge_session()
    {
        var marked = Routes
            .Where(r => r.Metadata?.ContainsKey(Dcms.Edge.Auth.BffAuthentication.MetadataKey) == true)
            .ToList();

        marked.Select(r => r.RouteId)
            .Should().BeEquivalentTo(["admin-api", "admin-account-api"]);
        marked.Should().OnlyContain(r => r.Match.Hosts!.Contains(Admin));
    }

    /// <summary>
    /// Identity's account API answers on the admin host, ahead of admin-api's <c>/api</c>
    /// catch-all and ahead of the SPA's.
    ///
    /// <para>It is a different prefix, so nothing claims it today — but the order is stated
    /// rather than inferred for the same reason every other route's is: the failure of getting
    /// it wrong is the SPA's index.html being returned as a 200 to a JSON caller, which renders
    /// as a blank page with nothing in any log.</para>
    /// </summary>
    [Fact]
    public void The_account_api_on_the_admin_host_reaches_identity()
    {
        ResolveCluster(Admin, "/account/api/me").Should().Be(PlatformRoutes.Identity);
        ResolveCluster(Admin, "/account/api/ssh-keys").Should().Be(PlatformRoutes.Identity);

        // And only the API. The interactive account pages stay on the auth host, because they
        // set identity's own cookie and a second origin would scope that session too widely.
        ResolveCluster(Admin, "/account/login").Should().Be(PlatformRoutes.AdminSpa);
    }

    /// <summary>Replicates YARP's selection contract: host and path must both match; lowest Order wins.</summary>
    private static string? ResolveCluster(string host, string path)
        => Routes
            .Where(r => HostMatches(r.Match.Hosts, host) && PathMatches(r.Match.Path!, path))
            .OrderBy(r => r.Order ?? 0)
            .Select(r => r.ClusterId)
            .FirstOrDefault();

    private static bool HostMatches(IReadOnlyList<string>? hosts, string host)
        => hosts is null || hosts.Count == 0
           || hosts.Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase));

    private static bool PathMatches(string template, string path)
    {
        var matcher = new TemplateMatcher(TemplateParser.Parse(template), []);
        return matcher.TryMatch(new PathString(path), new RouteValueDictionary());
    }
}
