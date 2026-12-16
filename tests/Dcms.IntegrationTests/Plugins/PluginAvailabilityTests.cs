using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.IntegrationTests.Cms;
using Npgsql;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>
/// A plugin the platform takes from a workspace (ADR 0043): its apps stop at once with their data
/// kept, it cannot be added or switched on, and allowing it again brings back exactly those apps.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public class PluginAvailabilityTests(ContentFlowFixture fixture)
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();

    [DockerFact]
    public async Task A_denied_plugin_stops_and_comes_back_with_its_data()
    {
        var ct = TestContext.Current.CancellationToken;
        // The settings are read at start with a 5s limit; a slow container start leaves the defaults, and the pass waits for them.
        await fixture.Admin.Services.GetRequiredService<Dcms.Shared.Messaging.Platform.PlatformSettingsRefresher>().ReloadAsync(ct);
        var admin = fixture.Admin.CreateClient();
        var slug = "avail-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var created = await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        var tenantId = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid();

        var res = await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, slug,
            body: new { pluginId = "events", slug = "events", name = "Events", config = "{}" }), ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync(ct));
        var instance = (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();

        var denied = await admin.SendAsync(Req(HttpMethod.Put, $"/api/admin/tenants/{tenantId}/features", SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, object> { ["plugins.denied"] = new[] { "events" } } }), ct);
        denied.StatusCode.Should().Be(HttpStatusCode.OK, await denied.Content.ReadAsStringAsync(ct));
        (await denied.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("appsSwitchedOff").GetInt32().Should().Be(1);
        (await StateAsync(instance, ct)).Should().Be((false, true));

        (await admin.SendAsync(Req(HttpMethod.Post, $"/api/admin/plugins/instances/{instance}/enable", owner, slug), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "the workspace cannot switch on what the platform took away");
        (await admin.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, slug,
            body: new { pluginId = "events", slug = "events-2", name = "More", config = "{}" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        var marketplace = await (await admin.SendAsync(Req(HttpMethod.Get, "/api/admin/marketplace", owner, slug), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        marketplace.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "events")
            .GetProperty("allowed").GetBoolean().Should().BeFalse();

        var allowed = await admin.SendAsync(Req(HttpMethod.Put, $"/api/admin/tenants/{tenantId}/features", SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, object>() }), ct);
        (await allowed.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("appsSwitchedOn").GetInt32().Should().Be(1);
        (await StateAsync(instance, ct)).Should().Be((true, false));
    }

    private async Task<(bool Enabled, bool ByPlatform)> StateAsync(Guid instance, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""SELECT "Enabled", "DisabledByPlatform" FROM plugins.plugin_instances WHERE "Id" = @id""", conn);
        cmd.Parameters.AddWithValue("id", instance);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return (r.GetBoolean(0), r.GetBoolean(1));
    }

    private static HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string slug, string roles = "", object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (!string.IsNullOrEmpty(roles)) req.Headers.Add("X-Test-Roles", roles);
        if (slug.Length > 0) req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }
}
