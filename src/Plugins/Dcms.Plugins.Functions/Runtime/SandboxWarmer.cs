using Dcms.Plugins.Functions.Build;
using Dcms.PluginSdk.Runtime.Hosting;
using Dcms.Shared.Data.Functions;
using Dcms.Shared.Data.Rls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dcms.Plugins.Functions.Runtime;

/// <summary>
/// Starts function sandboxes before their first call (ADR 0041), in jobs-worker: a cold sandbox
/// took ~3 s to answer its first call. At start-up, which follows every platform deploy (the deploy
/// replaces every sandbox), it warms the live deployment of each app instance called in the last
/// <see cref="Recent"/>; afterwards every deployment activated since its last look. Warming twice
/// is harmless (a warm sandbox just answers), so replicas need no coordination.
/// </summary>
public sealed class SandboxWarmer(IServiceProvider services, PluginHandlerRunner handlers, ILogger<SandboxWarmer> logger) : BackgroundService
{
    private static readonly TimeSpan Recent = TimeSpan.FromHours(6);
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    /// <summary>For script-runner and sandbox-runner, rolled by the same deploy, to come up first.</summary>
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(20);

    private sealed class Live
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public Guid EnvironmentId { get; init; }
        public Guid InstanceId { get; init; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            var since = DateTimeOffset.UtcNow;
            await PassAsync(() => RecentlyCalledAsync(since - Recent, stoppingToken), stoppingToken);
            using var timer = new PeriodicTimer(Every);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var now = DateTimeOffset.UtcNow;
                if (await PassAsync(() => ActivatedSinceAsync(since, stoppingToken), stoppingToken)) since = now;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One look; a failure is logged and the next tick looks again (a throw here would stop jobs-worker).</summary>
    private async Task<bool> PassAsync(Func<Task<List<Live>>> find, CancellationToken ct)
    {
        try
        {
            await WarmAsync(await find(), ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Looking for function sandboxes to warm failed; trying again.");
            return false;
        }
    }

    private async Task<List<Live>> RecentlyCalledAsync(DateTimeOffset after, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        using var platform = RlsScope.Platform();
        var db = scope.ServiceProvider.GetRequiredService<FunctionsDbContext>();
        // rls: RlsScope.Platform, every tenant's live deployments. The newest runs survive pruning (RunWorker).
        return await db.Database.SqlQuery<Live>($"""
            SELECT d."Id", d."TenantId", d."EnvironmentId", d."InstanceId" FROM functions.deployments d
            WHERE d."Status" = 'Active' AND d."Number" > 0
              AND EXISTS (SELECT 1 FROM functions.runs r
                          WHERE r."TenantId" = d."TenantId" AND r."EnvironmentId" = d."EnvironmentId"
                            AND r."InstanceId" = d."InstanceId" AND r."CreatedAt" > {after})
            """).ToListAsync(ct);
    }

    private async Task<List<Live>> ActivatedSinceAsync(DateTimeOffset after, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        using var platform = RlsScope.Platform();
        var db = scope.ServiceProvider.GetRequiredService<FunctionsDbContext>();
        // rls: RlsScope.Platform, every tenant's deployments activated since.
        return await db.Database.SqlQuery<Live>($"""
            SELECT d."Id", d."TenantId", d."EnvironmentId", d."InstanceId" FROM functions.deployments d
            WHERE d."Status" = 'Active' AND d."Number" > 0 AND d."ActivatedAt" > {after}
            """).ToListAsync(ct);
    }

    private async Task WarmAsync(List<Live> deployments, CancellationToken ct)
    {
        // One at a time: each starts a sandbox, and many at once would load a small host.
        foreach (var live in deployments)
        {
            try
            {
                using var environment = RlsScope.Environment(live.TenantId, live.EnvironmentId);
                await handlers.RunAsync(live.TenantId, FunctionsPlugin.PluginId, live.InstanceId, async (_, sp) =>
                {
                    var db = sp.GetRequiredService<FunctionsDbContext>();
                    var deployment = await RunTargets.Slim(db.Deployments).FirstAsync(d => d.Id == live.Id, ct);
                    var artifacts = await RunTargets.ArtifactsAsync(db, deployment, ct);
                    // C#: one load serves every function of the deployment (one assembly). TypeScript is
                    // a bundle per function: the first one called over HTTP, else the first.
                    var function = artifacts.Functions.FirstOrDefault(f => f.Runtime == FunctionManifest.Dotnet)
                                   ?? artifacts.Functions.FirstOrDefault(f => f.Http.Count > 0)
                                   ?? (artifacts.Functions.Count > 0 ? artifacts.Functions[0] : null);
                    if (function is null || RunTargets.Of(deployment, artifacts, function.Name, deployment.VouchedPermissions) is not { } target)
                    {
                        return;
                    }
                    var warmed = await sp.GetRequiredService<FunctionRunner>().WarmAsync(target, ct);
                    logger.LogInformation("Function sandbox for deployment {Number} of {Instance} {Result}.",
                        deployment.Number, live.InstanceId, warmed ? "warmed" : "not warmed");
                }, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Could not warm the sandbox of deployment {Deployment}.", live.Id);
            }
        }
    }
}
