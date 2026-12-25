extern alias PlatformApiApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Messaging;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Platform;

/// <summary>
/// The platform's settings as the console edits them (ADR 0043): platform-api on the admin
/// fixture's stack, with the header-driven test scheme in place of console tokens.
/// </summary>
[Collection(AdminApiCollection.Name)]
public sealed class PlatformSettingsEndpointTests(AdminApiFixture fixture)
{
    private const string Url = "/api/platform/settings";
    private const string Key = "maintenance.message";

    [DockerFact]
    public async Task An_operator_sets_and_resets_a_setting_and_a_bad_one_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var platform = Host();
        var client = platform.CreateClient();

        (await client.SendAsync(Req(HttpMethod.Get, superAdmin: false), ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Setting(client, ct)).GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null, "nothing stored: the default");

        (await Put(client, new { values = new Dictionary<string, object?> { ["no.such.setting"] = "x" } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Put(client, new { values = new Dictionary<string, object?> { ["no.such.setting"] = null } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Put(client, new { values = new Dictionary<string, object?> { ["maintenance.enabled"] = "yes" } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "a yes/no setting takes true or false");
        (await Put(client, new { values = new Dictionary<string, object?>() }, ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Put(client, new { values = new Dictionary<string, object?> { [Key] = null } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent, "resetting what was never set changes nothing");

        (await Put(client, new { values = new Dictionary<string, object?> { [Key] = "Back at noon." } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var set = await Setting(client, ct);
        set.GetProperty("value").GetString().Should().Be("Back at noon.");
        set.GetProperty("updatedBy").GetString().Should().Be("op@dcms.test");
        set.GetProperty("kind").GetString().Should().Be("text");

        // The same value again, then another: both answer alike, only one is a change.
        (await Put(client, new { values = new Dictionary<string, object?> { [Key] = "Back at noon." } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Put(client, new { values = new Dictionary<string, object?> { [Key] = "Back at one." } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Setting(client, ct)).GetProperty("value").GetString().Should().Be("Back at one.");

        (await Put(client, new { values = new Dictionary<string, object?> { [Key] = null } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Setting(client, ct)).GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [DockerFact]
    public async Task A_saved_setting_is_no_error_when_it_cannot_be_announced()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var platform = Host();
        await using var muted = platform.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IEventPublisher, NoBroker>()));
        var client = muted.CreateClient();

        (await Put(client, new { values = new Dictionary<string, object?> { [Key] = "Saved." } }, ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Setting(client, ct)).GetProperty("value").GetString().Should().Be("Saved.");
        (await Put(client, new { values = new Dictionary<string, object?> { [Key] = null } }, ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private sealed class NoBroker : IEventPublisher
    {
        public ValueTask PublishAsync<T>(string subject, T @event, CancellationToken ct = default, string? messageId = null)
            where T : IDcmsEvent => throw new InvalidOperationException("no broker");
    }

    private WebApplicationFactory<PlatformApiApp::Program> Host() =>
        new WebApplicationFactory<PlatformApiApp::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", fixture.PostgresConnectionString);
            builder.UseSetting("ConnectionStrings:Redis", fixture.RedisConnectionString);
            builder.UseSetting("Nats:Url", fixture.NatsUrl);
            builder.ConfigureTestServices(services =>
                services.AddAuthentication(TestAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { }));
        });

    private static HttpRequestMessage Req(HttpMethod method, bool superAdmin = true, object? body = null)
    {
        var req = new HttpRequestMessage(method, Url);
        req.Headers.Add("X-Test-Sub", Guid.NewGuid().ToString());
        req.Headers.Add("X-Test-Email", "op@dcms.test");
        if (superAdmin) req.Headers.Add("X-Test-Roles", "SuperAdmin");
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static Task<HttpResponseMessage> Put(HttpClient client, object body, CancellationToken ct) =>
        client.SendAsync(Req(HttpMethod.Put, body: body), ct);

    private static async Task<JsonElement> Setting(HttpClient client, CancellationToken ct)
    {
        var res = await client.SendAsync(Req(HttpMethod.Get), ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(ct));
        return (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray().Single(s => s.GetProperty("key").GetString() == Key);
    }
}
