namespace Dcms.AdminApi.Plugins;

/// <summary>
/// Every minute, every workspace's plugins brought in line with what it may use (ADR 0043): this
/// is what applies a change to the platform's default, and what catches any that the console's
/// own immediate pass missed. Idempotent, so every replica may run it.
/// </summary>
public sealed class PluginAvailabilityWorker(IServiceScopeFactory scopes, ILogger<PluginAvailabilityWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var changed = await scope.ServiceProvider.GetRequiredService<PluginAvailability>().ReconcileAsync(null, stoppingToken);
                if (changed.Count > 0) logger.LogInformation("Plugin availability: {Count} app(s) switched off or back on.", changed.Count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Plugin availability pass failed; the next one tries again.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
