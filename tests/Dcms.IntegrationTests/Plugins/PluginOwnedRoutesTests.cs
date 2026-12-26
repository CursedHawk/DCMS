using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.IntegrationTests.Cms;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Messaging;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>
/// Analytics as a plugin that owns its whole path: the site beacon (content-api), the ingest
/// consumer and dashboard (admin-api), and analytics.tracking@1 for everyone else.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class PluginOwnedRoutesTests(ContentFlowFixture fixture)
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();

    [DockerFact]
    public async Task A_page_view_reaches_the_dashboard_and_the_contract_summary()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = Guid.NewGuid();
        var tenant = "stats-" + Guid.NewGuid().ToString("N")[..8];
        var admin = fixture.Admin.CreateClient();
        var content = fixture.Content.CreateClient();
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug = tenant, name = tenant, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var beacon = () => Site(tenant, "/api/stats/collect", new { type = "pageview", path = "/pricing?utm_source=news", sessionId = "s1" });
        (await content.SendAsync(beacon(), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, "no analytics instance yet");

        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, tenant,
            body: new { pluginId = "analytics", slug = "stats", name = "Stats", config = "{}" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        (await content.SendAsync(beacon(), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await content.SendAsync(Site(tenant, "/api/collect", new { path = "/" }), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await content.SendAsync(Beacon(tenant, "{ not json"), ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        JsonElement dashboard = default;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var res = await admin.SendAsync(Req(HttpMethod.Get, "/api/admin/analytics?days=1", owner, tenant), ct);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            dashboard = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (dashboard.GetRawText().Contains("/pricing", StringComparison.Ordinal))
            {
                break;
            }
            await Task.Delay(250, ct);
        }
        dashboard.GetRawText().Should().Contain("/pricing");

        var summary = await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/contracts/analytics.tracking@1/Summary?plane=admin",
            owner, tenant, body: new { days = 1 }), ct);
        summary.StatusCode.Should().Be(HttpStatusCode.OK, await summary.Content.ReadAsStringAsync(ct));
        var body = await summary.Content.ReadFromJsonAsync<JsonElement>(ct);
        body.GetProperty("pageviews").GetInt64().Should().Be(2);
        body.GetProperty("topPages").EnumerateArray().Select(p => p.GetProperty("path").GetString())
            .Should().Contain("/pricing?utm_source=news");
    }

    /// <summary>
    /// A tenant's sites are told apart (site-host stamps X-Dcms-Site), crawlers are not stored,
    /// and a batch delivered twice — committed, then its ack lost — is stored and counted once.
    /// </summary>
    [DockerFact]
    public async Task Hits_are_per_site_bots_are_dropped_and_a_redelivered_batch_counts_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = Guid.NewGuid();
        var tenant = "sites-" + Guid.NewGuid().ToString("N")[..8];
        var admin = fixture.Admin.CreateClient();
        var content = fixture.Content.CreateClient();
        var created = await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug = tenant, name = tenant, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var tenantId = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid();
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, tenant,
            body: new { pluginId = "analytics", slug = "stats", name = "Stats", config = "{}" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        Guid shop = Guid.NewGuid(), blog = Guid.NewGuid();
        HttpRequestMessage Hit(Guid site, string path, string? userAgent = null, string? referrer = null)
        {
            var req = Site(tenant, "/api/collect", new { path, sessionId = "s-" + path, referrer });
            req.Headers.Add("X-Dcms-Site", site.ToString());
            req.Headers.Add("X-Dcms-Site-Host", "shop.example");
            if (userAgent is not null) req.Headers.UserAgent.ParseAdd(userAgent);
            return req;
        }
        (await content.SendAsync(Hit(shop, "/cart", referrer: "https://shop.example/"), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await content.SendAsync(Hit(blog, "/post"), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await content.SendAsync(Hit(shop, "/crawled", userAgent: "Mozilla/5.0 (compatible; Googlebot/2.1)"), ct))
            .StatusCode.Should().Be(HttpStatusCode.Accepted, "a crawler is told nothing, it is just not stored");

        // The same batch twice, without a message id so JetStream's own dedupe cannot hide it.
        var batch = new AnalyticsEventBatch(Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId,
            [new AnalyticsEvent(DateTimeOffset.UtcNow, "pageview", "/twice", null, "s-twice", null, null, SiteId: shop)]);
        var publisher = fixture.Admin.Services.GetRequiredService<IEventPublisher>();
        await publisher.PublishAsync(Subjects.AnalyticsEvents, batch, ct);
        await publisher.PublishAsync(Subjects.AnalyticsEvents, batch, ct);

        async Task<JsonElement> Dashboard(string query)
        {
            var res = await admin.SendAsync(Req(HttpMethod.Get, $"/api/admin/analytics?days=1&{query}", owner, tenant), ct);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            return await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        }

        JsonElement shopView = default;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            shopView = await Dashboard($"site={shop}");
            if (shopView.GetRawText().Contains("/twice", StringComparison.Ordinal)
                && shopView.GetRawText().Contains("/cart", StringComparison.Ordinal))
            {
                break;
            }
            await Task.Delay(250, ct);
        }
        // Let a second copy of the batch land, if it were going to.
        await Task.Delay(1000, ct);
        shopView = await Dashboard($"site={shop}");

        var paths = shopView.GetProperty("topPaths").EnumerateArray()
            .ToDictionary(p => p.GetProperty("path").GetString()!, p => p.GetProperty("count").GetInt64());
        paths.Should().BeEquivalentTo(new Dictionary<string, long> { ["/cart"] = 1, ["/twice"] = 1 });
        shopView.GetProperty("series").EnumerateArray().Sum(d => d.GetProperty("events").GetInt64())
            .Should().Be(2, "the rollups counted the redelivered batch once");
        shopView.GetProperty("topSources").GetArrayLength().Should().Be(0, "a referrer on the site's own host is not a source");
        shopView.GetProperty("byHostname").EnumerateArray().Single().GetProperty("hostname").GetString()
            .Should().Be("shop.example");

        var blogView = await Dashboard($"site={blog}");
        blogView.GetProperty("topPaths").EnumerateArray().Select(p => p.GetProperty("path").GetString())
            .Should().Equal("/post");

        (await admin.SendAsync(Req(HttpMethod.Get, "/api/admin/analytics?site=nope", owner, tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// A beacon the database would refuse (a NUL, a decoded <c>%00</c>, an oversized field) used
    /// to be redelivered forever; it is trimmed at ingest and stored like any other.
    /// </summary>
    [DockerFact]
    public async Task A_malformed_beacon_is_trimmed_and_stored_not_redelivered_forever()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = Guid.NewGuid();
        var tenant = "poison-" + Guid.NewGuid().ToString("N")[..8];
        var admin = fixture.Admin.CreateClient();
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug = tenant, name = tenant, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, tenant,
            body: new { pluginId = "analytics", slug = "stats", name = "Stats", config = "{}" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var beacon = Site(tenant, "/api/collect", new
        {
            path = "/bad\0page?utm_source=%00x",
            sessionId = new string('s', 500),
            referrer = "https://elsewhere.example/" + new string('r', 2000),
            props = new { blob = new string('p', 10_000) },
        });
        (await fixture.Content.CreateClient().SendAsync(beacon, ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        var paths = new List<string>();
        for (var deadline = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < deadline && paths.Count == 0; await Task.Delay(250, ct))
        {
            var res = await admin.SendAsync(Req(HttpMethod.Get, "/api/admin/analytics?days=1", owner, tenant), ct);
            paths = (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("topPaths").EnumerateArray()
                .Select(p => p.GetProperty("path").GetString()!).ToList();
        }
        paths.Should().Equal("/badpage?utm_source=%00x"); // stored, the NUL taken out
    }

    [DockerFact]
    public async Task Each_environment_sees_its_own_sites_traffic()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = Guid.NewGuid();
        var tenant = "envstats-" + Guid.NewGuid().ToString("N")[..8];
        var admin = fixture.Admin.CreateClient();
        var created = await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug = tenant, name = tenant, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        var tenantId = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid();
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, tenant,
            body: new { pluginId = "analytics", slug = "stats", name = "Stats", config = "{}" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, tenant, body: new { name = "development" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        await Environments.EnvironmentTarget.OpenAsync(fixture.Admin.Services, tenant);

        HttpRequestMessage Dev(HttpMethod method, string url, object? body = null)
        {
            var req = Req(method, url, owner, tenant, body: body);
            req.Headers.Add("X-Dcms-Environment", "development");
            return req;
        }
        var site = await admin.SendAsync(Dev(HttpMethod.Post, "/api/admin/sites", new { name = "Draft", renderMode = "StaticPrerender" }), ct);
        site.StatusCode.Should().Be(HttpStatusCode.Created, await site.Content.ReadAsStringAsync(ct));
        var devSite = (await site.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();

        await fixture.Admin.Services.GetRequiredService<IEventPublisher>().PublishAsync(Subjects.AnalyticsEvents,
            new AnalyticsEventBatch(Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId,
            [
                new AnalyticsEvent(DateTimeOffset.UtcNow, "pageview", "/unclaimed", null, "s1", null, null),
                new AnalyticsEvent(DateTimeOffset.UtcNow, "pageview", "/draft", null, "s2", null, null, SiteId: devSite),
            ]), ct);

        async Task<List<string>> PathsAsync(HttpRequestMessage req)
        {
            var res = await admin.SendAsync(req, ct);
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(ct));
            return (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("topPaths").EnumerateArray()
                .Select(p => p.GetProperty("path").GetString()!).ToList();
        }
        var production = new List<string>();
        for (var deadline = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < deadline && production.Count == 0; await Task.Delay(250, ct))
        {
            production = await PathsAsync(Req(HttpMethod.Get, "/api/admin/analytics?days=1", owner, tenant));
        }
        production.Should().Equal("/unclaimed");
        (await PathsAsync(Dev(HttpMethod.Get, "/api/admin/analytics?days=1"))).Should().Equal("/draft");
    }

    [DockerFact]
    public async Task Branding_and_form_review_are_served_by_their_plugins()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = Guid.NewGuid();
        var tenant = "owned-" + Guid.NewGuid().ToString("N")[..8];
        var admin = fixture.Admin.CreateClient();
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug = tenant, name = tenant, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, tenant, body: new
        {
            pluginId = "branding", slug = "brand", name = "Brand",
            config = """{"public":{"name":"Acme","logo":"not-a-guid"},"private":{"items":[{"key":"crm","value":"secret"}]}}""",
        }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);

        var req = new HttpRequestMessage(HttpMethod.Get, "/api/brand/branding");
        req.Headers.Add("X-Dcms-Tenant", tenant);
        var res = await fixture.Content.CreateClient().SendAsync(req, ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await res.Content.ReadAsStringAsync(ct);
        text.Should().Contain("\"name\":\"Acme\"").And.Contain("\"logoUrl\":null").And.NotContain("secret");

        (await admin.SendAsync(Req(HttpMethod.Get, "/api/admin/forms", owner, tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>What a stranger may cost a tenant that has no analytics: no parsing (F205), no kept key (F110).</summary>
    [DockerFact]
    public async Task Without_analytics_a_beacon_is_neither_parsed_nor_remembered()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = Guid.NewGuid();
        var tenant = "quiet-" + Guid.NewGuid().ToString("N")[..8];
        var admin = fixture.Admin.CreateClient();
        var content = fixture.Content.CreateClient();
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug = tenant, name = tenant, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        (await content.SendAsync(Beacon(tenant, "{ not json"), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        var key = Guid.NewGuid().ToString();
        HttpRequestMessage Keyed(string url)
        {
            var req = Site(tenant, url, new { path = "/", sessionId = "s" });
            req.Headers.Add("Idempotency-Key", key);
            return req;
        }
        var redis = fixture.Content.Services.GetRequiredService<IConnectionMultiplexer>();
        int Kept() => redis.GetServers().SelectMany(s => s.Keys(pattern: $"idem:*{key}")).Count();

        (await content.SendAsync(Keyed("/api/stats/collect"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await content.SendAsync(Keyed("/api/stats/_contracts/analytics.reports@1/Get"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await content.SendAsync(Keyed("/no/such/route"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await content.SendAsync(Keyed("/api/analytics/status"), ct)).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        Kept().Should().Be(0);

        // An app that is on still performs one key once.
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, tenant,
            body: new { pluginId = "analytics", slug = "stats", name = "Stats", config = "{}" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await content.SendAsync(Keyed("/api/stats/collect"), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        Kept().Should().Be(1);
        (await content.SendAsync(Keyed("/api/stats/collect"), ct)).Headers.Contains("Idempotency-Replayed").Should().BeTrue();
    }

    /// <summary>On Kestrel, since the in-memory test server enforces no request size (F205).</summary>
    [DockerFact]
    public async Task A_beacon_over_its_limit_is_refused_by_the_real_server()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = Guid.NewGuid();
        var tenant = "big-" + Guid.NewGuid().ToString("N")[..8];
        var admin = fixture.Admin.CreateClient();
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug = tenant, name = tenant, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, tenant,
            body: new { pluginId = "analytics", slug = "stats", name = "Stats", config = "{}" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        // An address, not only a port: the CI image sets ASPNETCORE_HTTP_PORTS, which wins over a bare port.
        await using var host = fixture.Content.WithWebHostBuilder(b => b.UseSetting("urls", "http://127.0.0.1:0"));
        host.UseKestrel(0);
        using var content = host.CreateClient();
        string Json(int length) => $$"""{"path":"/","sessionId":"{{new string('s', length)}}"}""";
        foreach (var url in new[] { "/api/collect", "/api/stats/collect" })
        {
            (await content.SendAsync(Beacon(tenant, Json(10), url), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted, url);
            foreach (var chunked in new[] { false, true })
            {
                foreach (var key in new[] { null, Guid.NewGuid().ToString() })
                {
                    var big = Beacon(tenant, Json(70 * 1024), url);
                    big.Headers.TransferEncodingChunked = chunked;
                    if (key is not null) big.Headers.Add("Idempotency-Key", key);
                    (await content.SendAsync(big, ct)).StatusCode
                        .Should().Be(HttpStatusCode.RequestEntityTooLarge, $"{url}, chunked: {chunked}, with a key: {key is not null}");
                }
            }
        }
    }

    private static HttpRequestMessage Beacon(string tenant, string json, string url = "/api/collect")
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Dcms-Tenant", tenant);
        return req;
    }

    private static HttpRequestMessage Site(string tenant, string url, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        req.Headers.Add("X-Dcms-Tenant", tenant);
        return req;
    }

    private static HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string slug, string roles = "", object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (roles.Length > 0) req.Headers.Add("X-Test-Roles", roles);
        if (slug.Length > 0) req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }
}
