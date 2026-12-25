extern alias EdgeApp;

using System.Net;
using Dcms.Shared.Caching;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Testcontainers.Redis;
using EdgeAuth = EdgeApp::Dcms.Edge.Auth;

namespace Dcms.IntegrationTests.Edge;

/// <summary>What ends a site session when its token is renewed, and what does not, against a real Redis.</summary>
public sealed class SiteSessionRefreshTests : IAsyncLifetime
{
    private static readonly EdgeAuth::SiteGateEntry Gate = new(Guid.NewGuid(), "", []);
    private readonly RedisContainer redis = new RedisBuilder("redis:7").Build();
    private readonly HttpListener identity = new();
    private ConnectionMultiplexer connection = null!;
    private EdgeAuth::SiteSessionStore store = null!;
    private EdgeAuth::EdgeAuthOptions auth = null!;
    private HttpStatusCode answer;

    public async ValueTask InitializeAsync()
    {
        await redis.StartAsync();
        connection = await ConnectionMultiplexer.ConnectAsync(redis.GetConnectionString());
        store = new EdgeAuth::SiteSessionStore(connection, NullLogger<EdgeAuth::SiteSessionStore>.Instance);
        using (var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            port.Start();
            var url = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}";
            port.Stop();
            identity.Prefixes.Add(url + "/");
            auth = new() { Authority = url, InternalAuthority = url, SitesSecret = "s" };
        }
        identity.Start();
        _ = Task.Run(async () =>
        {
            while (identity.IsListening)
            {
                var context = await identity.GetContextAsync();
                context.Response.StatusCode = (int)answer;
                context.Response.Close();
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        identity.Close();
        await connection.DisposeAsync();
        await redis.DisposeAsync();
    }

    [DockerFact]
    public async Task Only_a_refused_token_ends_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = Session(expiresIn: 30);
        var id = await store.CreateAsync(session);

        answer = HttpStatusCode.ServiceUnavailable;
        (await store.RefreshAsync(id, session, Gate, auth, ct))!.AccessToken.Should().Be("old", "it is still good for half a minute");
        (await store.GetAsync(id)).Should().NotBeNull("identity restarting says nothing about the session");

        answer = HttpStatusCode.BadRequest;
        (await store.RefreshAsync(id, session, Gate, auth, ct)).Should().BeNull();
        (await store.GetAsync(id)).Should().BeNull();
    }

    [DockerFact]
    public async Task A_request_waiting_on_anothers_refresh_never_gets_an_expired_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var expired = Session(expiresIn: -60);
        var id = await store.CreateAsync(expired);
        var db = connection.GetDatabase();
        await db.LockTakeAsync($"edge:site:{id}:lock", "other", TimeSpan.FromSeconds(30));

        var waiting = store.RefreshAsync(id, expired, Gate, auth, ct);
        await Task.Delay(600, ct);
        waiting.IsCompleted.Should().BeFalse("the other request is not done");
        await db.StringSetAsync($"edge:site:{id}", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Session(expiresIn: 600) with { AccessToken = "new" }));
        (await waiting)!.AccessToken.Should().Be("new");

        await store.RemoveAsync(id);
        (await store.RefreshAsync(id, expired, Gate, auth, ct)).Should().BeNull("the other request found the session ended");
    }

    [DockerFact]
    public async Task A_counter_always_has_an_expiry_and_does_not_push_it_forward()
    {
        var ct = TestContext.Current.CancellationToken;
        var cache = new RedisCacheService(connection);
        var db = connection.GetDatabase();
        // As a stop between the two old calls left it.
        await db.StringSetAsync("stuck", 5);

        (await cache.IncrementAsync("stuck", 1, TimeSpan.FromSeconds(60), ct)).Should().Be(6);
        (await db.KeyTimeToLiveAsync("stuck")).Should().NotBeNull();

        await cache.IncrementAsync("window", 1, TimeSpan.FromSeconds(10), ct);
        await cache.IncrementAsync("window", 1, TimeSpan.FromSeconds(600), ct);
        (await db.KeyTimeToLiveAsync("window")).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(10));
    }

    private static EdgeAuth::SiteSession Session(int expiresIn) =>
        new(Gate.TenantId, "sub", null, null, [], "old", "refresh", DateTimeOffset.UtcNow.AddSeconds(expiresIn));
}
