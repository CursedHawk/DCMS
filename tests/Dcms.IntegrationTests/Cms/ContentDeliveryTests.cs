using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Dcms.IntegrationTests.Cms;

[Collection(ContentFlowCollection.Name)]
public class ContentDeliveryTests(ContentFlowFixture fixture)
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();

    [DockerFact]
    public async Task Published_content_is_served_then_isolated_then_invalidated_on_unpublish()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = fixture.Admin.CreateClient();
        var content = fixture.Content.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "flow-" + Guid.NewGuid().ToString("N")[..8];
        var otherSlug = "other-" + Guid.NewGuid().ToString("N")[..8];

        // Provision two tenants (the second is the isolation control).
        await CreateTenant(admin, slug, owner, ct);
        await CreateTenant(admin, otherSlug, Guid.NewGuid(), ct);

        // Enable a blog instance and author + publish a post.
        var instanceId = await CreateInstance(admin, slug, owner, "blog", "news", ct);
        var itemId = await CreateContent(admin, slug, owner, instanceId, "post", "hello",
            new { title = "Hello world", body = "First post." }, ct);
        await Publish(admin, slug, owner, itemId, ct);

        // Delivery: the published post is served (DB read on cache miss).
        var served = await content.SendAsync(TenantReq(slug, "/api/news/post/hello"), ct);
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = await served.Content.ReadFromJsonAsync<JsonElement>(ct);
        dto.GetProperty("data").GetProperty("title").GetString().Should().Be("Hello world");

        // Isolation: another tenant has no such instance → not found.
        var crossTenant = await content.SendAsync(TenantReq(otherSlug, "/api/news/post/hello"), ct);
        crossTenant.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Unpublish → the outbox → cache-invalidation path eventually 404s.
        await Unpublish(admin, slug, owner, itemId, ct);
        await PollUntil(async () =>
        {
            var res = await content.SendAsync(TenantReq(slug, "/api/news/post/hello"), ct);
            return res.StatusCode == HttpStatusCode.NotFound;
        }, TimeSpan.FromSeconds(20));
    }

    [DockerFact]
    public async Task Markdown_is_served_as_it_was_written_and_as_html_to_a_site_that_asks()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = fixture.Admin.CreateClient();
        var content = fixture.Content.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "md-" + Guid.NewGuid().ToString("N")[..8];
        await CreateTenant(admin, slug, owner, ct);
        var instanceId = await CreateInstance(admin, slug, owner, "articles", "news", ct);
        var itemId = await CreateContent(admin, slug, owner, instanceId, "article", "bread", new { title = "**Bread**", body = "Rye and **wheat**" }, ct);
        await Publish(admin, slug, owner, itemId, ct);

        async Task<JsonElement> Item(string url)
        {
            var json = await (await content.SendAsync(TenantReq(slug, url), ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
            return (json.TryGetProperty("items", out var items) ? items[0] : json).GetProperty("data");
        }

        // Nobody can hide an item by asking for one whose slug spells another cache entry.
        foreach (var guess in new[] { "bread:html", "list:g0:p1:s20", "list:g1:p1:s20" })
        {
            (await content.SendAsync(TenantReq(slug, $"/api/news/article/{guess}"), ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        // Twice each: what the first answer put in the cache must not answer the other form.
        for (var i = 0; i < 2; i++)
        {
            foreach (var url in new[] { "/api/news/article/bread", "/api/news/article" })
            {
                (await Item(url)).GetProperty("body").GetString().Should().Be("Rye and **wheat**");
                var rendered = await Item(url + "?render=html");
                rendered.GetProperty("body").GetString().Should().Be("<p>Rye and <strong>wheat</strong></p>");
                rendered.GetProperty("title").GetString().Should().Be("**Bread**", "only Markdown fields are Markdown");
            }
        }

        // The builder's canvas gets the draft the same way.
        var drafts = await (await admin.SendAsync(AdminReq(HttpMethod.Get, $"/api/admin/content?instanceId={instanceId}&includeDraft=true&render=html", owner, slug), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        drafts.GetProperty("items")[0].GetProperty("draft").GetProperty("body").GetString().Should().Be("<p>Rye and <strong>wheat</strong></p>");

        await Unpublish(admin, slug, owner, itemId, ct);
        await PollUntil(async () =>
            (await content.SendAsync(TenantReq(slug, "/api/news/article/bread?render=html"), ct)).StatusCode == HttpStatusCode.NotFound,
            TimeSpan.FromSeconds(20));
    }

    [DockerFact]
    public async Task A_collection_is_newest_first_until_it_is_put_in_order_and_then_served_in_that_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = fixture.Admin.CreateClient();
        var content = fixture.Content.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "order-" + Guid.NewGuid().ToString("N")[..8];
        await CreateTenant(admin, slug, owner, ct);
        var instanceId = await CreateInstance(admin, slug, owner, "blog", "news", ct);
        var ids = new Dictionary<string, Guid>();
        async Task Add(string post)
        {
            ids[post] = await CreateContent(admin, slug, owner, instanceId, "post", post, new { title = post, body = "x", tags = post is "b" or "d" ? new[] { "even" } : [] }, ct);
            await Publish(admin, slug, owner, ids[post], ct);
        }
        async Task<string> Slugs(HttpClient client, HttpRequestMessage req) =>
            string.Concat((await (await client.SendAsync(req, ct)).Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("slug").GetString()));
        Task<string> Site(string query = "") => Slugs(content, TenantReq(slug, $"/api/news/post{query}"));
        Task<string> Console(string path) => Slugs(admin, AdminReq(HttpMethod.Get, $"/api/admin/content{path}instanceId={instanceId}&contentType=post", owner, slug));
        async Task<HttpStatusCode> Send(HttpMethod method, string path, object body) =>
            (await admin.SendAsync(AdminReq(method, $"/api/admin/content/order{path}", owner, slug, body: body), ct)).StatusCode;
        Task<HttpStatusCode> Switch(bool manual) => Send(HttpMethod.Put, "", new { instanceId, contentType = "post", manual });
        Task<HttpStatusCode> Move(string? before, params string[] moved) => Send(HttpMethod.Post, "/move",
            new { instanceId, contentType = "post", ids = moved.Select(m => ids[m]), beforeId = before is null ? (Guid?)null : ids[before] });
        Task Served(string order) => PollUntil(async () => await Site() == order, TimeSpan.FromSeconds(20));

        (await Switch(true)).Should().Be(HttpStatusCode.BadRequest, "an empty collection has nothing to put in order");
        foreach (var post in new[] { "a", "b", "c", "d" }) await Add(post);
        await Served("dcba");
        (await Move("a", "d")).Should().Be(HttpStatusCode.Conflict, "it is not in manual order");

        // Switching on changes nothing a visitor sees; moving does, at once.
        (await Switch(true)).Should().Be(HttpStatusCode.NoContent);
        (await Console("/page?")).Should().Be("dcba");
        (await Move("d", "a")).Should().Be(HttpStatusCode.NoContent);
        await Served("adcb");
        (await Move(null, "d", "a")).Should().Be(HttpStatusCode.NoContent);
        await Served("cbda");

        (await Move("a", "a")).Should().Be(HttpStatusCode.BadRequest);
        (await Send(HttpMethod.Post, "/move", new { instanceId, contentType = "post", ids = new[] { Guid.NewGuid() } })).Should().Be(HttpStatusCode.BadRequest);

        // Pages, tags, the console's list and the builder's all follow it.
        (await Site("?pageSize=3&page=1") + await Site("?pageSize=3&page=2")).Should().Be("cbda");
        (await Site("?tag=even")).Should().Be("bd");
        (await Console("?")).Should().Be("cbda");
        (await Console("/page?sort=slug&")).Should().Be("abcd");
        foreach (var path in new[] { "/page?", "?" })
        {
            var walked = "";
            string? cursor = null;
            do
            {
                var page = await (await admin.SendAsync(AdminReq(HttpMethod.Get, $"/api/admin/content{path}instanceId={instanceId}&contentType=post&limit=3"
                    + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"), owner, slug), ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
                walked += string.Concat(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()));
                cursor = page.GetProperty("nextCursor").GetString();
            }
            while (cursor is not null && walked.Length < 10);
            walked.Should().Be("cbda");
        }

        // New ones wait at the end, newest first, until they are given a place.
        await Add("e");
        await Add("f");
        await Served("cbdafe");
        (await Move("c", "e")).Should().Be(HttpStatusCode.NoContent);
        await Served("ecbdaf");

        async Task<HttpStatusCode> MoveAfter(Guid after) =>
            await Send(HttpMethod.Post, "/move", new { instanceId, contentType = "post", ids = new[] { ids["e"] }, afterId = after });
        (await MoveAfter(ids["d"])).Should().Be(HttpStatusCode.NoContent);
        await Served("cbdeaf");
        (await MoveAfter(ids["e"])).Should().Be(HttpStatusCode.BadRequest);
        (await MoveAfter(Guid.NewGuid())).Should().Be(HttpStatusCode.BadRequest);

        // Two people dragging at once: each move lands whole, and nothing is lost.
        await Task.WhenAll(Move("e", "f"), Move(null, "c"), Move("e", "a"));
        (await Console("/page?")).Order().Should().Equal("abcdef");

        // Another workspace can reach neither the collection nor its order.
        var otherSlug = "order-" + Guid.NewGuid().ToString("N")[..8];
        var stranger = Guid.NewGuid();
        await CreateTenant(admin, otherSlug, stranger, ct);
        (await admin.SendAsync(AdminReq(HttpMethod.Put, "/api/admin/content/order", stranger, otherSlug, body: new { instanceId, contentType = "post", manual = false }), ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent, "there is no such collection there, so nothing to switch");
        (await Move("b", "b", "a")).Should().Be(HttpStatusCode.BadRequest, "still in manual order");

        (await Switch(false)).Should().Be(HttpStatusCode.NoContent);
        await Served("fedcba");
    }

    [DockerFact]
    public async Task An_instance_cannot_take_a_slug_content_api_already_routes()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = fixture.Admin.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "reserved-" + Guid.NewGuid().ToString("N")[..8];
        await CreateTenant(admin, slug, owner, ct);

        // GET /api/tags is content-api's own route; an instance there could never be reached.
        var res = await admin.SendAsync(AdminReq(HttpMethod.Post, "/api/admin/plugins/instances", owner, slug, body:
            new { pluginId = "blog", slug = "tags", name = "Tags", config = "{}" }), ct);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString()
            .Should().Contain("reserved");
    }

    // ---- helpers ----

    private static HttpRequestMessage TenantReq(string slug, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("X-Dcms-Tenant", slug);
        return req;
    }

    private static HttpRequestMessage AdminReq(HttpMethod method, string url, Guid sub, string slug, string roles = "", object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (!string.IsNullOrEmpty(roles)) req.Headers.Add("X-Test-Roles", roles);
        if (slug.Length > 0) req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static async Task CreateTenant(HttpClient admin, string slug, Guid owner, CancellationToken ct)
    {
        var res = await admin.SendAsync(AdminReq(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static async Task<Guid> CreateInstance(HttpClient admin, string slug, Guid owner, string pluginId, string instanceSlug, CancellationToken ct)
    {
        var res = await admin.SendAsync(AdminReq(HttpMethod.Post, "/api/admin/plugins/instances", owner, slug, body:
            new { pluginId, slug = instanceSlug, name = instanceSlug, config = "{}" }), ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateContent(HttpClient admin, string slug, Guid owner, Guid instanceId, string type, string itemSlug, object data, CancellationToken ct)
    {
        var res = await admin.SendAsync(AdminReq(HttpMethod.Post, "/api/admin/content", owner, slug, body:
            new { pluginInstanceId = instanceId, contentType = type, slug = itemSlug, data }), ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
    }

    private static async Task Publish(HttpClient admin, string slug, Guid owner, Guid itemId, CancellationToken ct)
    {
        var res = await admin.SendAsync(AdminReq(HttpMethod.Post, $"/api/admin/content/{itemId}/publish", owner, slug), ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task Unpublish(HttpClient admin, string slug, Guid owner, Guid itemId, CancellationToken ct)
    {
        var res = await admin.SendAsync(AdminReq(HttpMethod.Post, $"/api/admin/content/{itemId}/unpublish", owner, slug), ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task PollUntil(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }
            await Task.Delay(500);
        }
        throw new TimeoutException("Condition not met within timeout.");
    }
}
