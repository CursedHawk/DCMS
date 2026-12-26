extern alias EdgeApp;

using System.Net;
using System.Text;
using EdgeApp::Dcms.Edge.Protection;
using Microsoft.AspNetCore.Http;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace Dcms.IntegrationTests.Edge;

/// <summary>The addresses an account signed in from outlive the edge that saw them (F112).</summary>
public sealed class GitPasswordGuardRedisTests : IAsyncLifetime
{
    private readonly RedisContainer _redis = new RedisBuilder("redis:7").Build();

    public ValueTask InitializeAsync() => new(_redis.StartAsync());

    public ValueTask DisposeAsync() => _redis.DisposeAsync();

    [DockerFact]
    public async Task A_known_address_stays_known_after_a_restart_and_git_works_without_redis()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
        using (var before = new GitPasswordGuard(TimeProvider.System, connection))
        {
            (await SendAsync(before, "10.0.0.1", answer: 200)).Should().Be(200);
        }
        var key = connection.GetServers().Single().Keys(pattern: "edge:git-known:*").Should().ContainSingle().Subject;
        key.ToString().Should().NotContain("owner").And.NotContain("10.0.0.1");
        (await connection.GetDatabase().KeyTimeToLiveAsync(key)).Should().BeCloseTo(TimeSpan.FromDays(30), TimeSpan.FromMinutes(1));

        using var after = new GitPasswordGuard(TimeProvider.System, connection);
        for (var i = 0; i < GitPasswordGuard.PerAccount; i++)
        {
            await SendAsync(after, $"10.0.1.{i}", answer: 401);
        }
        (await SendAsync(after, "10.0.2.1", answer: 200)).Should().Be(429);
        (await SendAsync(after, "10.0.0.1", answer: 200)).Should().Be(200, "the owner's address was known before the restart");

        await _redis.StopAsync();
        using var alone = new GitPasswordGuard(TimeProvider.System, connection);
        (await SendAsync(alone, "10.0.0.1", answer: 200)).Should().Be(200);
    }

    private static async Task<int> SendAsync(GitPasswordGuard guard, string address, int answer)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(address);
        http.Request.Method = "GET";
        http.Request.Path = "/api/v1/user";
        http.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("owner:guess"));
        await guard.InvokeAsync(http, context =>
        {
            context.Response.StatusCode = answer;
            return Task.CompletedTask;
        });
        return http.Response.StatusCode;
    }
}
