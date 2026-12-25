extern alias SiteHostApp;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Microsoft.Extensions.Options;
using Dcms.Shared.Storage;
using Dcms.Shared.Data.Sites;
using Microsoft.AspNetCore.TestHost;
using SitemapEndpoints = SiteHostApp::Dcms.SiteHost.SitemapEndpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Sites;

[Collection(SitePublishCollection.Name)]
public class SitePublishTests(SitePublishFixture fixture)
{
    private static readonly Guid Owner = Guid.NewGuid();

    [DockerFact]
    public async Task Published_site_is_served_on_its_verified_domain_and_isolated_from_others()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = fixture.Admin.CreateClient();
        var hostClient = fixture.Host.CreateClient();
        var slug = "site-" + Guid.NewGuid().ToString("N")[..8];
        var hostname = $"{slug}.example.com";

        // Tenant + site with a one-page source tree, in the Mode A file-map format
        // the visual builder commits (site.json + pages/*.html + styles/*.css).
        var tenantId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/tenants", slug,
            new { slug, name = slug, ownerUserId = Owner, ownerEmail = "o@dcms.test" }, superAdmin: true), ct);

        var manifest = """
            {
              "version": 2,
              "theme": { "colors": {}, "fonts": {} },
              "nav": [],
              "pages": [
                { "id": "home", "slug": "home", "path": "/", "title": "Home", "home": true,
                  "seo": { "title": "Hello Site" } }
              ]
            }
            """;
        var definition = new
        {
            files = new Dictionary<string, string>
            {
                ["site.json"] = manifest,
                ["pages/home.html"] = "<section class=\"hero\"><h1>Welcome Visitor</h1></section>",
                ["styles/global.css"] = "body{margin:0}",
                ["styles/pages/home.css"] = ".hero{padding:2rem}",
            },
        };
        var siteId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/sites", slug,
            new { name = "Main", renderMode = "StaticPrerender", definition = JsonSerializer.Serialize(definition) }), ct);

        // Domain: add → verify (AutoVerify) → link to the site.
        var domainId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/domains", slug, new { hostname }), ct);
        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/domains/{domainId}/verify", slug, null), ct))
            .EnsureSuccessStatusCode();
        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/domains/{domainId}/site", slug, new { siteId }), ct))
            .EnsureSuccessStatusCode();

        // Publish → site-builder renders → site-host serves.
        var publish = await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/sites/{siteId}/publish", slug, null), ct);
        publish.EnsureSuccessStatusCode();
        var buildId = (await publish.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("buildId").GetGuid();

        await PollUntil(async () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/");
            req.Headers.Host = hostname;
            var res = await hostClient.SendAsync(req, ct);
            if (res.StatusCode != HttpStatusCode.OK) return false;
            var html = await res.Content.ReadAsStringAsync(ct);
            return html.Contains("Welcome Visitor");
        }, TimeSpan.FromSeconds(30));

        // The pages' own script comes from site-host, not from the build: a fix in it reaches every site.
        var script = new HttpRequestMessage(HttpMethod.Get, "/_dcms/hydrate.js");
        script.Headers.Host = hostname;
        var runtime = await hostClient.SendAsync(script, ct);
        runtime.Content.Headers.ContentType!.MediaType.Should().Be("text/javascript");
        (await runtime.Content.ReadAsStringAsync(ct)).Should().Contain("dcms-components");

        // The build's log lies beside the pages, and is not one of them.
        using (var scope = fixture.Admin.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IObjectStorage>().PutAsync(
                scope.ServiceProvider.GetRequiredService<IOptions<StorageOptions>>().Value.SitesBucket,
                $"{tenantId}/{siteId}/{buildId}/{SiteBuild.LogFile}", new MemoryStream("npm said a lot"u8.ToArray()), 14, "text/plain", ct);
        }
        foreach (var path in new[] { "/_dcms-build.log", "/_DCMS-build.log", "//_dcms-build.log", "/_dcms-build.log/" })
        {
            var log = new HttpRequestMessage(HttpMethod.Get, new Uri("http://localhost" + path));
            log.Headers.Host = hostname;
            (await (await hostClient.SendAsync(log, ct)).Content.ReadAsStringAsync(ct)).Should().NotContain("npm said", path);
        }

        // The build was a job on the ledger under its own id, and site-builder's reports over the
        // bus carried it through to Succeeded (ADR 0024).
        await PollUntil(async () =>
        {
            var res = await admin.SendAsync(Admin(HttpMethod.Get, $"/api/admin/jobs/{buildId}", slug, null), ct);
            if (!res.IsSuccessStatusCode) return false;
            var job = (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("job");
            return job.GetProperty("kind").GetString() == "site.build" && job.GetProperty("status").GetString() == "Succeeded";
        }, TimeSpan.FromSeconds(30));

        // Isolation: an unknown domain serves nothing.
        var foreign = new HttpRequestMessage(HttpMethod.Get, "/");
        foreign.Headers.Host = "unknown.example.com";
        (await hostClient.SendAsync(foreign, ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The edge's certificate gate reads every tenant's domains (RlsScope.Platform); under the
        // app role a missing scope would refuse every certificate rather than leak anything.
        (await hostClient.GetAsync($"/internal/tls-allowed?domain={hostname}", ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await hostClient.GetAsync("/internal/tls-allowed?domain=unknown.example.com", ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await hostClient.GetFromJsonAsync<string[]>("/internal/tls-hostnames", ct))
            .Should().Contain(hostname);

        // The site's own /api is content-api's, reached straight from the edge with nothing but the
        // Host: content-api resolves it with the same DomainResolver site-host uses (ADR 0010).
        var content = fixture.Content.CreateClient();
        HttpRequestMessage Api(string host)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/api/openapi.json");
            req.Headers.Host = host;
            return req;
        }
        (await content.SendAsync(Api(hostname), ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await content.SendAsync(Api("unknown.example.com"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Suspension reaches the public site through TenantStatusInvalidator, which reads the
        // tenant's domains as that tenant. If it read nothing, the route would stay cached for
        // its five-minute TTL and the suspended site would keep serving well past this poll.
        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/tenants/{tenantId}/suspend", slug, null, superAdmin: true), ct))
            .EnsureSuccessStatusCode();
        await PollUntil(async () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/");
            req.Headers.Host = hostname;
            return (await hostClient.SendAsync(req, ct)).StatusCode == HttpStatusCode.NotFound;
        }, TimeSpan.FromSeconds(15));
        // And its API, through content-api's own copy of the same invalidator.
        await PollUntil(async () => (await content.SendAsync(Api(hostname), ct)).StatusCode == HttpStatusCode.NotFound,
            TimeSpan.FromSeconds(15));
    }

    [DockerFact]
    public async Task A_publishing_branch_domain_serves_the_branch_build_and_is_kept_out_of_search()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = fixture.Admin.CreateClient();
        var hostClient = fixture.Host.CreateClient();
        var slug = "branch-" + Guid.NewGuid().ToString("N")[..8];
        var tenantId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/tenants", slug,
            new { slug, name = slug, ownerUserId = Owner, ownerEmail = "o@dcms.test" }, superAdmin: true), ct);

        string Definition(string heading) => JsonSerializer.Serialize(new
        {
            files = new Dictionary<string, string>
            {
                ["site.json"] = """{ "version": 2, "theme": { "colors": {}, "fonts": {} }, "nav": [], "pages": [ { "id": "home", "slug": "home", "path": "/", "title": "Home", "home": true } ] }""",
                ["pages/home.html"] = $"<h1>{heading}</h1>",
                ["styles/global.css"] = "",
            },
        });
        var siteId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/sites", slug,
            new { name = "Main", renderMode = "StaticPrerender", definition = Definition("Released") }), ct);

        var release = $"{slug}.example.com";
        var dev = $"dev.{slug}.example.com";
        foreach (var hostname in new[] { release, dev })
        {
            var domainId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/domains", slug, new { hostname }), ct);
            (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/domains/{domainId}/verify", slug, null), ct)).EnsureSuccessStatusCode();
            (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/domains/{domainId}/site", slug, new { siteId }), ct)).EnsureSuccessStatusCode();
        }

        // Two builds: the released one, then the one the branch will serve.
        async Task<Guid> PublishAsync()
        {
            var res = await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/sites/{siteId}/publish", slug, null), ct);
            res.EnsureSuccessStatusCode();
            var buildId = (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("buildId").GetGuid();
            await PollUntil(async () =>
            {
                using var scope = fixture.Admin.Services.CreateScope();
                using var rls = Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId);
                var db = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>();
                return await db.Builds.IgnoreQueryFilters().AnyAsync(
                    b => b.Id == buildId && b.Status == Dcms.Shared.Data.Sites.SiteBuildStatus.Succeeded, ct);
            }, TimeSpan.FromSeconds(30));
            return buildId;
        }
        var released = await PublishAsync();
        (await admin.SendAsync(Admin(HttpMethod.Put, $"/api/admin/sites/{siteId}/definition", slug,
            JsonDocument.Parse(Definition("On dev")).RootElement), ct)).EnsureSuccessStatusCode();
        var devBuild = await PublishAsync();

        // The branch and its domain, as the publish-branch endpoints leave them (they need git,
        // which this fixture does not run), with release put back on the first build.
        using (var scope = fixture.Admin.Services.CreateScope())
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>();
            db.PublishBranches.Add(new Dcms.Shared.Data.Sites.SitePublishBranch
            {
                Id = Guid.NewGuid(), TenantId = tenantId, SiteId = siteId, Branch = "dev", ActiveBuildId = devBuild,
            });
            var site = await db.Sites.IgnoreQueryFilters().SingleAsync(s => s.Id == siteId, ct);
            site.ActiveBuildId = released;
            await db.SaveChangesAsync(ct);
            var tenancy = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Tenancy.TenancyDbContext>();
            await tenancy.Domains.IgnoreQueryFilters().Where(d => d.Hostname == dev)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.Branch, "dev"), ct);
        }

        async Task<HttpResponseMessage> GetAsync(string hostname)
        {
            fixture.Host.Services.GetRequiredService<Dcms.Shared.Sites.DomainResolver>().Invalidate(hostname);
            var req = new HttpRequestMessage(HttpMethod.Get, "/");
            req.Headers.Host = hostname;
            return await hostClient.SendAsync(req, ct);
        }
        var onRelease = await GetAsync(release);
        (await onRelease.Content.ReadAsStringAsync(ct)).Should().Contain("Released");
        onRelease.Headers.Contains("X-Robots-Tag").Should().BeFalse();

        var onDev = await GetAsync(dev);
        (await onDev.Content.ReadAsStringAsync(ct)).Should().Contain("On dev");
        onDev.Headers.GetValues("X-Robots-Tag").Should().ContainSingle().Which.Should().Contain("noindex");
    }

    private sealed record MapSite(HttpClient Admin, string Slug, string Hostname, Guid TenantId, Guid SiteId,
        Func<string, Task<HttpResponseMessage>> GetAsync, IAsyncDisposable Host, HttpClient HostClient);

    /// <summary>A published one-page-plus Mode A site with an Events instance (two published events,
    /// one draft), served by a site-host that lists items through the in-memory content-api.</summary>
    private async Task<MapSite> PublishMapSiteAsync(CancellationToken ct)
    {
        var admin = fixture.Admin.CreateClient();
        var slug = "map-" + Guid.NewGuid().ToString("N")[..8];
        var hostname = $"{slug}.example.com";
        var tenantId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/tenants", slug,
            new { slug, name = slug, ownerUserId = Owner, ownerEmail = "o@dcms.test" }, superAdmin: true), ct);

        var events = await Id(admin, Admin(HttpMethod.Post, "/api/admin/plugins/instances", slug,
            new { pluginId = "events", slug = "events", name = "Events", config = "{}" }), ct);
        foreach (var (item, published) in new[] { ("opening", true), ("closing", true), ("draft-only", false) })
        {
            var id = await Id(admin, Admin(HttpMethod.Post, "/api/admin/content", slug, new
            {
                pluginInstanceId = events, contentType = "event", slug = item,
                data = new { title = item, date = "2026-12-01T20:00:00Z", venue = "Roxy" },
            }), ct);
            if (published)
            {
                (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/content/{id}/publish", slug, null), ct)).EnsureSuccessStatusCode();
            }
        }

        var definition = new
        {
            files = new Dictionary<string, string>
            {
                ["site.json"] = """
                    { "version": 2, "theme": { "colors": {}, "fonts": {} }, "nav": [], "pages": [
                      { "id": "home", "slug": "home", "path": "/", "title": "Home", "home": true, "seo": { "title": "Home" } },
                      { "id": "about", "slug": "about", "path": "/about", "title": "About", "seo": { "title": "About" } } ] }
                    """,
                ["pages/home.html"] = "<h1>Mapped</h1>",
                ["pages/about.html"] = "<p>About</p>",
            },
        };
        var siteId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/sites", slug,
            new { name = "Main", renderMode = "StaticPrerender", definition = JsonSerializer.Serialize(definition) }), ct);
        var domainId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/domains", slug, new { hostname }), ct);
        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/domains/{domainId}/verify", slug, null), ct)).EnsureSuccessStatusCode();
        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/domains/{domainId}/site", slug, new { siteId }), ct)).EnsureSuccessStatusCode();
        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/sites/{siteId}/publish", slug, null), ct)).EnsureSuccessStatusCode();

        // site-host lists Mode D's items through content-api: here, the in-memory one.
        var hostFactory = fixture.Host.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddHttpClient(SitemapEndpoints.ContentApiClient).ConfigurePrimaryHttpMessageHandler(() => fixture.Content.Server.CreateHandler())));
        var host = hostFactory.CreateClient();
        async Task<HttpResponseMessage> GetAsync(string path)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Host = hostname;
            return await host.SendAsync(req, ct);
        }
        await PollUntil(async () => (await GetAsync("/")).StatusCode == HttpStatusCode.OK, TimeSpan.FromSeconds(30));
        return new MapSite(admin, slug, hostname, tenantId, siteId, GetAsync, hostFactory, host);
    }

    private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";

    private static async Task<List<string>> LocsAsync(MapSite site, CancellationToken ct)
    {
        var res = await site.GetAsync("/sitemap.xml");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(ct));
        return XDocument.Parse(await res.Content.ReadAsStringAsync(ct)).Root!
            .Elements(SitemapNs + "url").Select(u => u.Element(SitemapNs + "loc")!.Value).ToList();
    }

    private static Task<HttpResponseMessage> PutSearchAsync(MapSite site, object settings, CancellationToken ct) =>
        site.Admin.SendAsync(Admin(HttpMethod.Put, $"/api/admin/sites/{site.SiteId}/search", site.Slug, settings), ct);

    [DockerFact]
    public async Task A_sites_sitemap_is_the_pages_its_people_list_and_hidden_pages_answer_noindex()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await PublishMapSiteAsync(ct);
        await using var _ = site.Host;

        // Nothing listed yet (#648): no sitemap, and robots.txt names none.
        (await site.GetAsync("/sitemap.xml")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await (await site.GetAsync("/robots.txt")).Content.ReadAsStringAsync(ct)).Should().NotContain("Sitemap:");
        var view = await (await site.Admin.SendAsync(Admin(HttpMethod.Get, $"/api/admin/sites/{site.SiteId}/search", site.Slug, null), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        view.GetProperty("automaticPages").GetBoolean().Should().BeFalse();
        view.GetProperty("pages").ValueKind.Should().Be(JsonValueKind.Null);
        view.GetProperty("sitemapUrl").ValueKind.Should().Be(JsonValueKind.Null);

        (await PutSearchAsync(site, new { indexable = true, exclude = new[] { "about" }, include = Array.Empty<string>() }, ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "a rule is an absolute path");
        (await PutSearchAsync(site, new { indexable = true, exclude = new[] { "/about" }, include = new[] { "/", "/about", "/landing" } }, ct))
            .EnsureSuccessStatusCode();

        // No rebuild: site.settings.changed drops site-host's route, and the next request reads the rules.
        await PollUntil(async () => (await site.GetAsync("/about")).Headers.TryGetValues("X-Robots-Tag", out var tag)
            && tag.Single() == "noindex", TimeSpan.FromSeconds(15));
        (await site.GetAsync("/")).Headers.Contains("X-Robots-Tag").Should().BeFalse();
        (await LocsAsync(site, ct)).Should().Equal($"http://{site.Hostname}/", $"http://{site.Hostname}/landing");
        (await (await site.GetAsync("/robots.txt")).Content.ReadAsStringAsync(ct)).Should().Contain($"Sitemap: http://{site.Hostname}/sitemap.xml");

        // The whole site hidden: every page noindex, no sitemap, robots.txt shuts the door.
        (await PutSearchAsync(site, new { indexable = false, exclude = Array.Empty<string>(), include = new[] { "/" } }, ct))
            .EnsureSuccessStatusCode();
        await PollUntil(async () => (await site.GetAsync("/sitemap.xml")).StatusCode == HttpStatusCode.NotFound, TimeSpan.FromSeconds(15));
        (await site.GetAsync("/")).Headers.GetValues("X-Robots-Tag").Single().Should().Be("noindex, nofollow");
        (await (await site.GetAsync("/robots.txt")).Content.ReadAsStringAsync(ct)).Should().Contain("Disallow: /");
    }

    [DockerFact]
    public async Task A_visual_sites_sitemap_lists_its_own_pages_and_published_items_with_its_peoples_say_on_top()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await PublishMapSiteAsync(ct);
        await using var _ = site.Host;

        // What a Mode D build leaves (#343): a ReactBuilder site whose build holds its page list. Its
        // real build is a Vite build this fixture cannot run.
        using (var scope = fixture.Admin.Services.CreateScope())
        using (RlsScope.Environment(site.TenantId, site.TenantId))
        {
            var sites = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
            var row = await sites.Sites.IgnoreTenantFilter().SingleAsync(x => x.Id == site.SiteId, ct);
            row.RenderMode = SiteRenderMode.ReactBuilder;
            var prefix = await sites.Builds.IgnoreTenantFilter().Where(b => b.Id == row.ActiveBuildId).Select(b => b.ArtifactPrefix).SingleAsync(ct);
            await sites.SaveChangesAsync(ct);
            var bytes = SitemapPages.Serialize([new SitemapPage("/"), new SitemapPage("/about"), new SitemapPage("/events/:slug", "events", "event")]);
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            var bucket = scope.ServiceProvider.GetRequiredService<IOptions<StorageOptions>>().Value.SitesBucket;
            await storage.PutAsync(bucket, $"{prefix}/{SitemapPages.Key}", new MemoryStream(bytes), bytes.Length, "application/json", ct);
        }
        // Saving the settings is what tells site-host the site changed.
        (await PutSearchAsync(site, new { indexable = true, exclude = new[] { "/events/closing" }, include = new[] { "/landing" } }, ct))
            .EnsureSuccessStatusCode();

        await PollUntil(async () => (await site.GetAsync("/sitemap.xml")).StatusCode == HttpStatusCode.OK, TimeSpan.FromSeconds(15));
        (await LocsAsync(site, ct)).Should().BeEquivalentTo(
            [$"http://{site.Hostname}/", $"http://{site.Hostname}/about", $"http://{site.Hostname}/events/opening", $"http://{site.Hostname}/landing"],
            "its pages and published items, less what its people hide, plus what they add");
        (await site.GetAsync("/_dcms/pages.json")).StatusCode.Should().Be(HttpStatusCode.NotFound, "it names gated pages too");

        var view = await (await site.Admin.SendAsync(Admin(HttpMethod.Get, $"/api/admin/sites/{site.SiteId}/search", site.Slug, null), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        view.GetProperty("automaticPages").GetBoolean().Should().BeTrue();
        view.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("path").GetString()).Should().Equal("/", "/about", "/events/:slug");
        view.GetProperty("sitemapUrl").GetString().Should().Be($"https://{site.Hostname}/sitemap.xml");
    }

    [DockerFact]
    public async Task A_site_is_audited_live_and_unpublished_through_PageSpeed_Insights()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await PublishMapSiteAsync(ct);
        await using var _ = site.Host;

        async Task<JsonElement> AuditAsync(object body)
        {
            var res = await site.Admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/sites/{site.SiteId}/audits", site.Slug, body), ct);
            res.StatusCode.Should().Be(HttpStatusCode.Accepted, await res.Content.ReadAsStringAsync(ct));
            var auditId = (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("auditId").GetGuid();
            JsonElement audit = default;
            await PollUntil(async () =>
            {
                audit = await (await site.Admin.SendAsync(Admin(HttpMethod.Get, $"/api/admin/sites/{site.SiteId}/audits/{auditId}", site.Slug, null), ct))
                    .Content.ReadFromJsonAsync<JsonElement>(ct);
                var status = audit.GetProperty("status").GetString();
                status.Should().NotBe("Failed", audit.GetProperty("error").ToString());
                return status == "Succeeded";
            }, TimeSpan.FromSeconds(90));
            return audit;
        }

        // The live site: its own address, on both strategies, with the platform's key.
        var live = await AuditAsync(new { target = "live" });
        live.GetProperty("mobile").GetProperty("scores").GetProperty("performance").GetInt32().Should().Be(62);
        live.GetProperty("desktop").GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .Should().Equal("render-blocking-resources", "uses-optimized-images", "image-alt", "errors-in-console", "meta-description");
        fixture.PageSpeed.Calls.Where(c => c.Url == $"https://{site.Hostname}/").Select(c => (c.Strategy, c.Key))
            .Should().BeEquivalentTo([("mobile", "test-key"), ("desktop", "test-key")]);

        // The unpublished site (#649): built, never made live, and served at its own address meanwhile.
        Guid? liveBuild;
        using (var scope = fixture.Admin.Services.CreateScope())
        using (RlsScope.Environment(site.TenantId, site.TenantId))
        {
            liveBuild = (await scope.ServiceProvider.GetRequiredService<SitesDbContext>().Sites.IgnoreTenantFilter()
                .SingleAsync(x => x.Id == site.SiteId, ct)).ActiveBuildId;
        }
        var draft = await AuditAsync(new { target = "draft" });
        draft.GetProperty("target").GetString().Should().Be("draft");
        draft.GetProperty("url").ValueKind.Should().Be(JsonValueKind.Null, "an unpublished site's address is not handed out");

        SiteBuild auditBuild;
        using (var scope = fixture.Admin.Services.CreateScope())
        using (RlsScope.Environment(site.TenantId, site.TenantId))
        {
            var sites = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
            auditBuild = await sites.Builds.IgnoreTenantFilter().AsNoTracking().SingleAsync(b => b.SiteId == site.SiteId && b.AuditToken != null, ct);
            (await sites.Sites.IgnoreTenantFilter().SingleAsync(x => x.Id == site.SiteId, ct)).ActiveBuildId
                .Should().Be(liveBuild, "an audit build never goes live");
        }
        var auditHost = $"audit-{auditBuild.AuditToken}.dcms.highgeek.eu";
        fixture.PageSpeed.Calls.Select(c => c.Url).Should().Contain($"https://{auditHost}/");

        var page = new HttpRequestMessage(HttpMethod.Get, "/");
        page.Headers.Host = auditHost;
        var served = await site.HostClient.SendAsync(page, ct);
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        (await served.Content.ReadAsStringAsync(ct)).Should().Contain("Mapped");
        served.Headers.Contains("X-Robots-Tag").Should().BeFalse("PageSpeed's SEO audit must see the site as it would go live");

        var builds = await (await site.Admin.SendAsync(Admin(HttpMethod.Get, $"/api/admin/sites/{site.SiteId}/builds", site.Slug, null), ct))
            .Content.ReadAsStringAsync(ct);
        builds.Should().NotContain(auditBuild.Id.ToString(), "an audit build is no deployment");
        (await site.Admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/sites/{site.SiteId}/builds/{auditBuild.Id}/activate", site.Slug, null), ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "an audit build is never made live, not even by a rollback");

        // A site with sign-in rules: its temporary address would skip them, so no unpublished audit.
        using (var scope = fixture.Admin.Services.CreateScope())
        using (RlsScope.Environment(site.TenantId, site.TenantId))
        {
            var userAuth = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.UserAuth.UserAuthDbContext>();
            userAuth.Gates.Add(new Dcms.Shared.Data.UserAuth.SiteGate
            {
                Id = Guid.NewGuid(), TenantId = site.TenantId, EnvironmentId = site.TenantId, SiteId = site.SiteId, PathPrefix = "/portal",
            });
            await userAuth.SaveChangesAsync(ct);
        }
        var gated = await site.Admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/sites/{site.SiteId}/audits", site.Slug, new { target = "draft" }), ct);
        gated.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await gated.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString().Should().Be("audit_gated");

        // Its hour over, the address answers nothing.
        using (var scope = fixture.Admin.Services.CreateScope())
        using (RlsScope.Environment(site.TenantId, site.TenantId))
        {
            var sites = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
            (await sites.Builds.IgnoreTenantFilter().SingleAsync(b => b.Id == auditBuild.Id, ct)).AuditExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await sites.SaveChangesAsync(ct);
        }
        await using var fresh = fixture.Host.WithWebHostBuilder(_ => { });
        var expired = new HttpRequestMessage(HttpMethod.Get, "/");
        expired.Headers.Host = auditHost;
        (await fresh.CreateClient().SendAsync(expired, ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// An uploaded-files site (Mode C): a zip is staged at upload, and the build unpacks it into
    /// the files site-host serves, each under its own path.
    /// </summary>
    [DockerFact]
    public async Task An_uploaded_zip_is_published_file_by_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = fixture.Admin.CreateClient();
        var hostClient = fixture.Host.CreateClient();
        var slug = "zip-" + Guid.NewGuid().ToString("N")[..8];
        var hostname = $"{slug}.example.com";
        await Id(admin, Admin(HttpMethod.Post, "/api/admin/tenants", slug,
            new { slug, name = slug, ownerUserId = Owner, ownerEmail = "o@dcms.test" }, superAdmin: true), ct);
        var siteId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/sites", slug, new { name = "Files", renderMode = "StaticFiles" }), ct);
        var domainId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/domains", slug, new { hostname }), ct);
        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/domains/{domainId}/verify", slug, null), ct)).EnsureSuccessStatusCode();
        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/domains/{domainId}/site", slug, new { siteId }), ct)).EnsureSuccessStatusCode();

        using var zip = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in new[] { ("index.html", "<h1>Zipped Home</h1>"), ("css/", ""), ("css/site.css", "h1{color:teal}") })
            {
                var entry = archive.CreateEntry(path);
                if (text.Length == 0) continue;
                await using var w = new StreamWriter(await entry.OpenAsync(ct));
                await w.WriteAsync(text);
            }
        }
        var upload = Admin(HttpMethod.Post, $"/api/admin/sites/{siteId}/upload", slug, null);
        upload.Content = new MultipartFormDataContent { { new ByteArrayContent(zip.ToArray()), "file", "site.zip" } };
        var staged = await admin.SendAsync(upload, ct);
        staged.EnsureSuccessStatusCode();
        var bundle = await staged.Content.ReadFromJsonAsync<JsonElement>(ct);
        bundle.GetProperty("fileCount").GetInt32().Should().Be(2, "the directory entry is not a file");
        bundle.GetProperty("hasIndex").GetBoolean().Should().BeTrue();

        (await admin.SendAsync(Admin(HttpMethod.Post, $"/api/admin/sites/{siteId}/publish", slug, null), ct)).EnsureSuccessStatusCode();

        async Task<string?> GetAsync(string path)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Host = hostname;
            var res = await hostClient.SendAsync(req, ct);
            return res.StatusCode == HttpStatusCode.OK ? await res.Content.ReadAsStringAsync(ct) : null;
        }
        await PollUntil(async () => (await GetAsync("/"))?.Contains("Zipped Home") == true, TimeSpan.FromSeconds(30));
        (await GetAsync("/css/site.css")).Should().Be("h1{color:teal}");
    }

    /// <summary>
    /// ADR 0044 GC3.6: a commit one environment built is not built again for another environment of
    /// the same repository: its files are copied into the new build's own folder, and it goes live.
    /// ADR 0045: nor are the same files under another commit (a copy made by a deployment onto a branch
    /// that moved on), found by their hash -- whatever order the snapshot lists them in.
    /// </summary>
    [DockerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_built_once_is_copied_not_rebuilt_for_another_site_of_the_repository(bool copyOfTheCommit)
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = fixture.Admin.CreateClient();
        var slug = "reuse-" + Guid.NewGuid().ToString("N")[..8];
        var tenantId = await Id(admin, Admin(HttpMethod.Post, "/api/admin/tenants", slug,
            new { slug, name = slug, ownerUserId = Owner, ownerEmail = "o@dcms.test" }, superAdmin: true), ct);
        var (built, wanted) = (Guid.NewGuid(), Guid.NewGuid());
        var (siteA, siteB) = (Guid.NewGuid(), Guid.NewGuid());
        const string sha = "0123456789abcdef0123456789abcdef01234567";
        var sourceSha = copyOfTheCommit ? "fedcba9876543210fedcba9876543210fedcba98" : sha;
        const string files = """{"files":{"package.json":"{}","src/main.js":"x"}}""";
        var sourceFiles = copyOfTheCommit ? """{"files":{"src/main.js":"x","package.json":"{}"}}""" : files;
        using var scope = fixture.Admin.Services.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var bucket = scope.ServiceProvider.GetRequiredService<IOptions<StorageOptions>>().Value.SitesBucket;
        // A copy usually comes from another environment of the workspace (a deployment, a copied environment).
        var sourceEnvironment = copyOfTheCommit ? Guid.NewGuid() : tenantId;
        using (RlsScope.Environment(tenantId, sourceEnvironment))
        {
            var db = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
            // A copy may sit in another repository of the workspace (a package's site, say).
            db.Sites.Add(new Site { Id = siteA, TenantId = tenantId, EnvironmentId = sourceEnvironment, Name = "App A", RenderMode = SiteRenderMode.ReactApp,
                GitRepoFullName = copyOfTheCommit ? $"tenant-{slug}/other" : $"tenant-{slug}/app" });
            db.Builds.Add(new SiteBuild { Id = built, TenantId = tenantId, EnvironmentId = sourceEnvironment, SiteId = siteA, Status = SiteBuildStatus.Succeeded, GitCommitSha = sourceSha,
                ArtifactPrefix = $"{tenantId}/{siteA}/{built}", CompletedAt = DateTimeOffset.UtcNow, DefinitionSnapshotJson = sourceFiles,
                // Built before builds had a hash (the commit is what finds it), or after.
                ContentHash = copyOfTheCommit ? SiteFileMap.ContentHash(sourceFiles) : null });
            await db.SaveChangesAsync(ct);
        }
        using (RlsScope.Environment(tenantId, tenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
            db.Sites.Add(new Site { Id = siteB, TenantId = tenantId, EnvironmentId = tenantId, Name = "App B", RenderMode = SiteRenderMode.ReactApp, GitRepoFullName = $"tenant-{slug}/app" });
            db.Builds.Add(new SiteBuild { Id = wanted, TenantId = tenantId, EnvironmentId = tenantId, SiteId = siteB, Status = SiteBuildStatus.Queued, GitCommitSha = sha,
                ArtifactPrefix = $"{tenantId}/{siteB}/{wanted}", DefinitionSnapshotJson = files });
            await db.SaveChangesAsync(ct);
        }
        var html = "<h1>Built once</h1>"u8.ToArray();
        await storage.PutAsync(bucket, $"{tenantId}/{siteA}/{built}/index.html", new MemoryStream(html), html.Length, "text/html", ct);

        var events = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Messaging.IEventPublisher>();
        // Published as the console does, from its environment: the builder works in that environment.
        using (RlsScope.Environment(tenantId, tenantId))
        {
            await events.PublishAsync(Dcms.Shared.Contracts.Messaging.Subjects.SitePublishSubjectFor("ReactApp"),
                new Dcms.Shared.Contracts.Events.SitePublishRequested(Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId, siteB, wanted, "ReactApp", false), ct,
                messageId: $"build:{wanted}");
        }

        SiteBuild? after = null;
        await PollUntil(async () =>
        {
            using var check = fixture.Admin.Services.CreateScope();
            using var rls = RlsScope.Environment(tenantId, tenantId);
            after = await check.ServiceProvider.GetRequiredService<SitesDbContext>().Builds.IgnoreTenantFilter().AsNoTracking().FirstAsync(b => b.Id == wanted, ct);
            return after.Status is SiteBuildStatus.Succeeded or SiteBuildStatus.Failed;
        }, TimeSpan.FromSeconds(30));
        after!.Status.Should().Be(SiteBuildStatus.Succeeded, after.Error);
        after.ReusedFromBuildId.Should().Be(built);
        after.ContentHash.Should().Be(SiteFileMap.ContentHash(files));
        await using (var copied = await storage.GetAsync(bucket, $"{tenantId}/{siteB}/{wanted}/index.html", ct))
        using (var reader = new StreamReader(copied))
        {
            (await reader.ReadToEndAsync(ct)).Should().Be("<h1>Built once</h1>", "its own copy, in its own folder");
        }
        await using (var log = await storage.GetAsync(bucket, $"{tenantId}/{siteB}/{wanted}/_dcms-build.log", ct))
        using (var reader = new StreamReader(log))
        {
            (await reader.ReadToEndAsync(ct)).Should().Contain("built already").And.Contain(built.ToString());
        }
        using (var check = fixture.Admin.Services.CreateScope())
        using (RlsScope.Environment(tenantId, tenantId))
        {
            (await check.ServiceProvider.GetRequiredService<SitesDbContext>().Sites.IgnoreTenantFilter().AsNoTracking().FirstAsync(s => s.Id == siteB, ct))
                .ActiveBuildId.Should().Be(wanted);
        }
    }

    private static HttpRequestMessage Admin(HttpMethod method, string url, string slug, object? body, bool superAdmin = false)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", Owner.ToString());
        req.Headers.Add("X-Test-Email", "o@dcms.test");
        if (superAdmin) req.Headers.Add("X-Test-Roles", "SuperAdmin");
        req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static async Task<Guid> Id(HttpClient client, HttpRequestMessage req, CancellationToken ct)
    {
        var res = await client.SendAsync(req, ct);
        var raw = await res.Content.ReadAsStringAsync(ct);
        res.IsSuccessStatusCode.Should().BeTrue(
            $"request to {req.RequestUri} should succeed but was {res.StatusCode}: {raw}");
        var json = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        return json.TryGetProperty("id", out var id) ? id.GetGuid()
            : json.TryGetProperty("tenantId", out var tenant) ? tenant.GetGuid()
            : json.GetProperty("siteId").GetGuid();
    }

    private static async Task PollUntil(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(500);
        }
        throw new TimeoutException("Site-host did not reach the expected state in time.");
    }
}
