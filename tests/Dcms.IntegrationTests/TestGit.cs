using System.Runtime.CompilerServices;
using Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments.Config;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests;

/// <summary>
/// Deployments run in git only (ADR 0044 GC2.6): a test that deploys needs a host with git on and
/// a workspace converted. One Forgejo serves the whole test run, started on first use (Testcontainers'
/// reaper removes it); each fixture's host gets one git-on copy, kept for the run.
/// </summary>
internal static class TestGit
{
    private static readonly Lazy<Task<TestForgejo>> Forgejo = new(TestForgejo.StartAsync);
    private static readonly ConditionalWeakTable<object, Task<object>> Hosts = new();
    private static readonly Lock Gate = new();

    /// <summary><paramref name="factory"/> with git on: Forgejo set, its webhook pointed nowhere.</summary>
    public static async Task<WebApplicationFactory<TProgram>> HostAsync<TProgram>(WebApplicationFactory<TProgram> factory)
        where TProgram : class
    {
        Task<object> host;
        lock (Gate)
        {
            host = Hosts.GetValue(factory, f => Make((WebApplicationFactory<TProgram>)f));
        }
        return (WebApplicationFactory<TProgram>)await host;
    }

    /// <summary>The Forgejo every git-on host talks to.</summary>
    public static Task<TestForgejo> ForgejoAsync() => Forgejo.Value;

    private static async Task<object> Make<TProgram>(WebApplicationFactory<TProgram> factory) where TProgram : class
    {
        var forgejo = await Forgejo.Value;
        return factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Forgejo:BaseUrl", forgejo.BaseUrl);
            builder.UseSetting("Forgejo:Token", forgejo.Token);
            builder.UseSetting("Forgejo:WebhookUrl", "http://127.0.0.1:9/hook");
            builder.UseSetting("Forgejo:WebhookSecret", "test-webhook-secret");
        });
    }

    /// <summary>Moves a workspace into git, as the job its creation queues does.</summary>
    public static async Task ConvertAsync(IServiceProvider services, Guid tenantId, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
            .ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct);
    }
}
