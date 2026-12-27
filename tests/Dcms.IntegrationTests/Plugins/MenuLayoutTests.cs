using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.IntegrationTests.Tenancy;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>ADR 0049: the console menu as each member arranges it, for themselves and in one workspace.</summary>
[Collection(AdminApiCollection.Name)]
public sealed class MenuLayoutTests(AdminApiFixture fixture)
{
    private static HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string? slug, object? body = null, string roles = "")
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (roles.Length > 0) req.Headers.Add("X-Test-Roles", roles);
        if (slug is not null) req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    [DockerFact]
    public async Task A_menu_is_its_members_own_in_one_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var (admin, owner) = (Guid.NewGuid(), Guid.NewGuid());
        async Task<string> WorkspaceAsync()
        {
            var slug = "menu-" + Guid.NewGuid().ToString("N")[..8];
            var res = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", admin, null,
                new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }, "SuperAdmin"), ct);
            res.StatusCode.Should().Be(HttpStatusCode.Created);
            return slug;
        }
        var (here, elsewhere) = (await WorkspaceAsync(), await WorkspaceAsync());
        async Task<List<(string To, bool Hidden)>> Menu(Guid who, string slug, string roles = "")
        {
            var res = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/navigation", who, slug, roles: roles), ct);
            return [.. (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("items").EnumerateArray()
                .Select(i => (i.GetProperty("to").GetString()!, i.GetProperty("hidden").GetBoolean()))];
        }
        Task<HttpResponseMessage> Save(Guid who, object body) => client.SendAsync(Req(HttpMethod.Put, "/api/admin/navigation/layout", who, here, body), ct);

        var plain = await Menu(owner, here);
        (await Save(owner, new { order = new[] { "/media", "/sites", "/content" }, hidden = new[] { "/marketplace" } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var mine = await Menu(owner, here);
        mine.Take(3).Should().Equal(("/media", false), ("/sites", false), ("/content", false));
        mine.Should().Contain(("/marketplace", true)).And.HaveCount(plain.Count, "hidden is not gone");
        (await Menu(owner, elsewhere)).Should().Equal(plain, "the other workspace keeps its menu");
        (await Menu(admin, here, "SuperAdmin")).Should().NotContain(i => i.Hidden, "someone else's menu is theirs");

        // An app added later is in the menu, after what was arranged.
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, here, new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        (await Menu(owner, here)).Should().EndWith(("/apps/news", false));

        // Saved again, not twice; and reset.
        (await Save(owner, new { order = new[] { "/content" } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Menu(owner, here))[0].To.Should().Be("/content");
        (await Save(owner, new { })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Menu(owner, here)).Take(plain.Count).Should().Equal(plain);

        (await Save(owner, new { order = new[] { "https://elsewhere.example" } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Save(Guid.NewGuid(), new { order = new[] { "/media" } })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "not a member here");
    }
}
