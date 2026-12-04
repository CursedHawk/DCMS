using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Dcms.Shared.Messaging.Platform;

/// <summary>
/// Keeps this process's <see cref="PlatformSettingsSnapshot"/> current (ADR 0043): read before the
/// host starts serving, again every minute, and at once when the console publishes
/// <c>platform.settings.changed</c> (an ordered consumer, as every replica must see every change;
/// only where NATS is registered — ai-gateway relies on the minute).
/// </summary>
public sealed class PlatformSettingsRefresher(
    IServiceScopeFactory scopes,
    PlatformSettingsSnapshot snapshot,
    IServiceProvider services,
    ILogger<PlatformSettingsRefresher> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(60);

    /// <summary>The first read happens before the host serves: a request must not see the defaults
    /// for a moment after a start (open sign-up on an invite-only platform, say).</summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await ReloadAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A database too slow to answer does not stop the host: the defaults, then the minute poll.
            logger.LogWarning("Platform settings were not read within 5s of starting; using the defaults until they are.");
        }
        await base.StartAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(PollAsync(stoppingToken), ListenAsync(stoppingToken));

    public async Task ReloadAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var rows = await db.Settings.AsNoTracking().Select(s => new { s.Key, s.Value }).ToListAsync(ct);
            snapshot.Replace(rows.Select(r => (r.Key, r.Value)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The last good snapshot stays (the catalogue defaults until one is read).
            logger.LogWarning(ex, "Platform settings could not be read; keeping those read {LoadedAt}.", snapshot.LoadedAt);
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync(ct))
        {
            await ReloadAsync(ct);
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        if (services.GetService<INatsJSContext>() is not { } jetStream) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var consumer = await jetStream.CreateOrderedConsumerAsync(
                    Streams.Tenancy,
                    new NatsJSOrderedConsumerOpts
                    {
                        DeliverPolicy = ConsumerConfigDeliverPolicy.New,
                        FilterSubjects = [Subjects.PlatformSettingsChanged],
                    },
                    ct);
                await foreach (var _ in consumer.ConsumeAsync<PlatformSettingsChanged>(cancellationToken: ct))
                {
                    await ReloadAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Platform settings listener unavailable; retrying in 5s (the minute poll still runs).");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }
}

public static class PlatformSettingsServiceCollectionExtensions
{
    /// <summary>
    /// <see cref="IPlatformSettings"/> for this process (ADR 0043): the snapshot, kept current by
    /// <see cref="PlatformSettingsRefresher"/>. Reads <c>platform.settings</c> through
    /// <see cref="PlatformDbContext"/>, so the service's role needs <c>SELECT</c> on it
    /// (<c>CrossSchemaGrants</c> for the edge and identity; <c>dcms_app</c> has the schema).
    /// </summary>
    public static IServiceCollection AddDcmsPlatformSettings(this IServiceCollection services, IConfiguration configuration)
    {
        if (services.Any(d => d.ServiceType == typeof(PlatformSettingsSnapshot))) return services;
        if (services.All(d => d.ServiceType != typeof(PlatformDbContext))) services.AddDcmsPlatformData(configuration);
        services.AddSingleton<PlatformSettingsSnapshot>();
        services.AddSingleton<IPlatformSettings>(sp => sp.GetRequiredService<PlatformSettingsSnapshot>());
        services.AddSingleton<PlatformSettingsRefresher>();
        services.AddHostedService(sp => sp.GetRequiredService<PlatformSettingsRefresher>());
        return services;
    }

    /// <summary>
    /// <see cref="ITenantFeatures"/> (ADR 0043): the workspace overrides over the platform's
    /// defaults, so the platform settings and the tenancy data both.
    /// </summary>
    public static IServiceCollection AddDcmsTenantFeatures(this IServiceCollection services, IConfiguration configuration)
    {
        if (services.Any(d => d.ServiceType == typeof(TenantFeaturesReader))) return services;
        services.AddDcmsTenantLimits(configuration);
        services.AddDcmsPlatformSettings(configuration);
        services.AddSingleton<TenantFeaturesReader>();
        services.AddSingleton<ITenantFeatures>(sp => sp.GetRequiredService<TenantFeaturesReader>());
        return services;
    }
}
