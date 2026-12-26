using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.IntegrationTests.Tenancy;

namespace Dcms.IntegrationTests.Cms;

[Collection(AdminApiCollection.Name)]
public class ScheduledPublishTests(AdminApiFixture fixture)
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();

    [DockerFact]
    public async Task Scheduled_content_publishes_when_due()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "sched-" + Guid.NewGuid().ToString("N")[..8];

        // Provision tenant + blog instance + a draft post.
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", owner, "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = "o@dcms.test" }, asSuperAdmin: true), ct))
            .EnsureSuccessStatusCode();

        var instanceId = await CreatedId(client, Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, slug: slug,
            body: new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct);
        var itemId = await CreatedId(client, Req(HttpMethod.Post, "/api/admin/content", owner, slug: slug,
            body: new { pluginInstanceId = instanceId, contentType = "post", slug = "soon", data = new { title = "Soon" } }), ct);

        // A draft may leave a required field (the body) empty; what readers get may not.
        foreach (var (action, asked) in new (string, object)[] { ("publish", new { }), ("schedule", new { publishAt = DateTimeOffset.UtcNow.AddSeconds(2) }) })
        {
            var early = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{itemId}/{action}", owner, slug: slug, body: asked), ct);
            early.StatusCode.Should().Be(HttpStatusCode.BadRequest, action);
            (await early.Content.ReadAsStringAsync(ct)).Should().Contain("body");
        }
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/content/{itemId}", owner, slug: slug,
            body: new { data = new { title = "Soon", body = "<p>Soon.</p>" } }), ct)).EnsureSuccessStatusCode();

        // Schedule ~2s out; the fast test scheduler (1s poll) should publish it.
        var schedule = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{itemId}/schedule", owner, slug: slug,
            body: new { publishAt = DateTimeOffset.UtcNow.AddSeconds(2) }), ct);
        schedule.StatusCode.Should().Be(HttpStatusCode.OK);

        await PollUntil(async () =>
        {
            var res = await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content/{itemId}", owner, slug: slug), ct);
            if (res.StatusCode != HttpStatusCode.OK) return false;
            var json = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
            return json.GetProperty("status").GetString() == "Published";
        }, TimeSpan.FromSeconds(20));
    }

    [DockerFact]
    public async Task One_item_that_cannot_be_published_does_not_stop_the_others()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "sched-bad-" + Guid.NewGuid().ToString("N")[..8];
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", owner, "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = "o@dcms.test" }, asSuperAdmin: true), ct))
            .EnsureSuccessStatusCode();
        var instanceId = await CreatedId(client, Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, slug: slug,
            body: new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct);
        var items = new List<Guid>();
        foreach (var name in new[] { "bad", "good" })
        {
            items.Add(await CreatedId(client, Req(HttpMethod.Post, "/api/admin/content", owner, slug: slug,
                body: new { pluginInstanceId = instanceId, contentType = "post", slug = name, data = new { title = name, body = "<p>x</p>" } }), ct));
        }
        await using var db = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString);
        await db.OpenAsync(ct);
        async Task Sql(string sql)
        {
            await using var cmd = new Npgsql.NpgsqlCommand(sql, db);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        // The database refuses the first item only.
        await Sql($"""
            CREATE FUNCTION cms.refuse_test() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RAISE EXCEPTION ''refused''; END';
            CREATE TRIGGER refuse_test BEFORE UPDATE ON cms.content_items FOR EACH ROW WHEN (NEW."Id" = '{items[0]}' AND NEW."PublishedVersionId" IS NOT NULL) EXECUTE FUNCTION cms.refuse_test();
            """);
        try
        {
            var at = DateTimeOffset.UtcNow.AddSeconds(2);
            foreach (var (item, publishAt) in new[] { (items[0], at), (items[1], at.AddMilliseconds(1)) })
            {
                (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{item}/schedule", owner, slug: slug, body: new { publishAt }), ct))
                    .EnsureSuccessStatusCode();
            }

            await PollUntil(async () =>
                (await (await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content/{items[1]}", owner, slug: slug), ct))
                    .Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("status").GetString() == "Published", TimeSpan.FromSeconds(20));

            await using var failed = new Npgsql.NpgsqlCommand($"""SELECT "Error" FROM cms.scheduled_publishes WHERE "ItemId" = '{items[0]}'""", db);
            (await failed.ExecuteScalarAsync(ct)).Should().Be("The item could not be published.");
        }
        finally
        {
            await Sql("DROP FUNCTION cms.refuse_test() CASCADE");
        }
    }

    [DockerTheory]
    [InlineData("publish")]
    [InlineData("unpublish")]
    public async Task Publishing_or_unpublishing_cancels_a_waiting_schedule(string action)
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "resched-" + Guid.NewGuid().ToString("N")[..8];
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", owner, "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = "o@dcms.test" }, asSuperAdmin: true), ct))
            .EnsureSuccessStatusCode();
        var instanceId = await CreatedId(client, Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, slug: slug,
            body: new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct);
        var itemId = await CreatedId(client, Req(HttpMethod.Post, "/api/admin/content", owner, slug: slug,
            body: new { pluginInstanceId = instanceId, contentType = "post", slug = "later", data = new { title = "Old", body = "<p>Old.</p>" } }), ct);
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{itemId}/schedule", owner, slug: slug,
            body: new { publishAt = DateTimeOffset.UtcNow.AddDays(1) }), ct)).EnsureSuccessStatusCode();
        async Task<JsonElement> Item() =>
            await (await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content/{itemId}", owner, slug: slug), ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
        (await Item()).GetProperty("scheduledPublishAt").ValueKind.Should().Be(JsonValueKind.String);

        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{itemId}/{action}", owner, slug: slug,
            body: action == "publish" ? new { data = new { title = "New", body = "<p>New.</p>" } } : new { }), ct)).EnsureSuccessStatusCode();

        var item = await Item();
        item.GetProperty("scheduledPublishAt").ValueKind.Should().Be(JsonValueKind.Null, "it would put the older version back");
        if (action == "publish")
        {
            item.GetProperty("draft").GetProperty("title").GetString().Should().Be("New");
            var versions = item.GetProperty("versions").EnumerateArray().ToList();
            versions.Select(v => v.GetProperty("versionNo").GetInt32()).Should().Equal(2, 1);
            versions[0].GetProperty("published").GetBoolean().Should().BeTrue();
        }
    }

    private static HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string roles = "", string? slug = null, object? body = null, bool asSuperAdmin = false)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (asSuperAdmin) req.Headers.Add("X-Test-Roles", "SuperAdmin");
        else if (!string.IsNullOrEmpty(roles)) req.Headers.Add("X-Test-Roles", roles);
        if (slug is not null) req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static async Task<Guid> CreatedId(HttpClient client, HttpRequestMessage req, CancellationToken ct)
    {
        var res = await client.SendAsync(req, ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
    }

    private static async Task PollUntil(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(500);
        }
        throw new TimeoutException("Scheduled item did not publish in time.");
    }
}
