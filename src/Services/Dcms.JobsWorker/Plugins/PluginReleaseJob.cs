using Dcms.Shared.Jobs;

namespace Dcms.AdminApi.Plugins;

/// <summary>Records the plugin versions this platform runs (ADR 0047); see <see cref="PluginReleases"/>.</summary>
public sealed class PluginReleaseJob(PluginReleases releases) : IJobHandler<RecurringTick>
{
    public const string Kind = "plugins.releases";

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context) =>
        new { published = await releases.PublishAsync(context.Cancellation) };
}
