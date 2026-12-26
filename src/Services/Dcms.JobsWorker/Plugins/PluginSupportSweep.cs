using Dcms.AdminApi.Notifications;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Notifications;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Jobs;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;
using static Dcms.AdminApi.Plugins.PluginVersionNotices;

namespace Dcms.AdminApi.Plugins;

/// <summary>
/// Hourly (ADR 0047): for each app behind the plugin version the platform runs -- an older minor of
/// the current major moves forward; an app on an older major is told an update is out, warned 30,
/// 7 and 1 days before its major's support ends, and upgraded unattended once it has (the job
/// switches it off when that cannot be done).
/// </summary>
public sealed class PluginSupportSweep(
    PluginRegistry registry, CmsDbContext cms, PlatformDbContext platform, PluginVersionNotices notices,
    IJobQueue jobs, TimeProvider clock) : IJobHandler<RecurringTick>
{
    public const string Kind = "plugins.support";
    private static readonly int[] WarnDays = [30, 7, 1];

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context)
    {
        var ct = context.Cancellation;
        var now = clock.GetUtcNow();
        List<PluginInstance> apps;
        using (RlsScope.Platform())
        {
            apps = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking().Where(p => !p.DisabledForUpgrade).ToListAsync(ct);
        }
        var releases = await platform.PluginReleases.AsNoTracking().ToListAsync(ct);
        int moved = 0, warned = 0, upgrading = 0;
        foreach (var app in apps)
        {
            if (registry.Find(app.PluginId) is not { } manifest) continue;
            var pinned = string.IsNullOrEmpty(app.PluginVersion) ? PluginVersions.Initial : app.PluginVersion;
            if (PluginVersions.Compare(pinned, manifest.Version) >= 0) continue;
            if (PluginVersions.Major(pinned) == PluginVersions.Major(manifest.Version))
            {
                // A minor or patch release is additive within its major: the app already runs it.
                await UpgradeAsync(app, pinned, manifest.Version, ct);
                moved++;
                continue;
            }

            await notices.RaiseAsync(app, NotificationKinds.PluginVersionAvailable, NotificationSeverity.Info,
                $"plugin.version.available:{app.Id:N}:{manifest.Version}", manifest.Name, pinned, manifest.Version, null,
                $"Update available for {app.Name}",
                $"<p>{Enc(manifest.Name)} {Enc(manifest.Version)} is out. <strong>{Enc(app.Name)}</strong> runs {Enc(pinned)}.</p>"
                + "<p>Open the app in your DCMS admin to see what updating changes.</p>", ct);

            // The major's support ends with its newest release's (the build its apps run).
            var ends = releases.Where(r => r.PluginId == app.PluginId && r.Major == PluginVersions.Major(pinned))
                .OrderByDescending(r => r.Minor).ThenByDescending(r => r.Patch).FirstOrDefault()?.SupportEnds;
            if (ends is null) continue;
            if (ends <= now)
            {
                await UpgradeAsync(app, pinned, manifest.Version, ct);
                upgrading++;
                continue;
            }
            var days = (ends.Value - now).TotalDays;
            if (WarnDays.Where(w => days <= w).DefaultIfEmpty(0).Min() is var within and > 0)
            {
                await notices.RaiseAsync(app, NotificationKinds.PluginVersionSupportEnding, NotificationSeverity.Warning,
                    $"plugin.version.support-ending:{app.Id:N}:{pinned}:{within}", manifest.Name, pinned, manifest.Version, ends,
                    $"{app.Name}: support ends {ends:yyyy-MM-dd}",
                    $"<p>{Enc(manifest.Name)} {Enc(pinned)} is supported until {ends:yyyy-MM-dd}.</p>"
                    + $"<p>Update <strong>{Enc(app.Name)}</strong> to {Enc(manifest.Version)} before then, or it is updated for you; "
                    + "if that cannot be done, it is switched off and its data kept.</p>", ct);
                warned++;
            }
        }
        return new { moved, warned, upgrading };
    }

    private async Task UpgradeAsync(PluginInstance app, string from, string to, CancellationToken ct) =>
        await jobs.EnqueueAsync(new JobSpec(
            PluginUpgradePayload.Kind, app.TenantId, new PluginUpgradePayload(app.Id, Unattended: true),
            "jobs.kinds.pluginUpgrade.title", Params: new { app = app.Slug, to },
            RequiredPermission: PlatformPermissions.PluginsManage,
            // Once a day: one that failed yesterday is tried again.
            DedupeKey: $"plugins.upgrade:{app.Id:N}:{from}:{to}:unattended:{clock.GetUtcNow():yyyyMMdd}", MaxAttempts: 3) { EnvironmentId = app.EnvironmentId }, ct);
}
