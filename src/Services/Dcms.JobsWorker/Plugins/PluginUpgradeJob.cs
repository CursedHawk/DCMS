using Dcms.AdminApi.Notifications;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime;
using Dcms.Shared.Audit;
using Dcms.Shared.Caching;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Notifications;
using Dcms.Shared.Jobs;
using Dcms.Shared.Messaging;
using Dcms.Shared.Telemetry;
using Microsoft.EntityFrameworkCore;
using static Dcms.AdminApi.Plugins.PluginVersionNotices;

namespace Dcms.AdminApi.Plugins;

/// <summary>
/// Upgrades one app to the plugin version the platform runs (ADR 0047), in the job's tenant and
/// environment. Unattended (the end of support), an app moving across majors is announced when it
/// went through and switched off, data kept, when it could not.
/// </summary>
public sealed class PluginUpgradeJob(
    PluginUpgrades upgrades, IAuditRecorder audit, CmsDbContext db, PluginRegistry registry, PluginVersionNotices notices,
    IEventPublisher events, ICacheService cache, DcmsMetrics metrics) : IJobHandler<PluginUpgradePayload>
{
    public const string Kind = PluginUpgradePayload.Kind;

    public async Task<object?> RunAsync(PluginUpgradePayload payload, IJobContext context)
    {
        var tenantId = context.TenantId!.Value;
        var ct = context.Cancellation;
        var app = await db.PluginInstances.AsNoTracking().FirstOrDefaultAsync(p => p.Id == payload.InstanceId, ct)
                  ?? throw new JobFailedException("jobs.error.noSuchApp", payload.InstanceId.ToString());
        var name = registry.Find(app.PluginId)?.Name ?? app.PluginId;
        try
        {
            var plan = (await upgrades.RunAsync(tenantId, payload.InstanceId, payload.Unattended, ct))!;
            if (!plan.Needed) return new { plan.Slug, plan.From, plan.To, upgraded = false };
            audit.Record(AuditActions.PluginInstanceUpgraded).InTenant(tenantId).For("plugin_instance", plan.InstanceId, plan.Slug)
                .With("plugin", plan.PluginId).With("from", plan.From).With("to", plan.To).With("unattended", payload.Unattended);
            await audit.FlushAsync(ct);
            if (payload.Unattended && AcrossMajors(plan.From, plan.To))
            {
                await notices.RaiseAsync(app, NotificationKinds.PluginVersionUpgraded, NotificationSeverity.Success,
                    $"plugin.version.upgraded:{app.Id:N}:{plan.To}", name, plan.From, plan.To, null,
                    $"{app.Name} updated to {plan.To}",
                    $"<p>Support for {Enc(name)} {Enc(plan.From)} ended, so <strong>{Enc(app.Name)}</strong> was updated to {Enc(plan.To)}.</p>", ct);
            }
            return new { plan.Slug, plan.From, plan.To, upgraded = true };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not JobFailedException && !IsPassing(ex))
        {
            var why = ex is PluginUpgradeRefused refused ? refused.Message : "The upgrade failed: " + ex.Message;
            var from = string.IsNullOrEmpty(app.PluginVersion) ? PluginVersions.Initial : app.PluginVersion;
            var to = registry.Find(app.PluginId)?.Version ?? from;
            db.ChangeTracker.Clear();
            audit.Record(AuditActions.PluginInstanceUpgradeFailed).InTenant(tenantId).For("plugin_instance", app.Id, app.Slug)
                .With("plugin", app.PluginId).With("from", from).With("to", to).With("why", why).With("unattended", payload.Unattended);
            await audit.FlushAsync(ct);
            // Within a major the app already runs the current build; only an unsupported major is switched off.
            if (payload.Unattended && AcrossMajors(from, to))
            {
                await SwitchOffAsync(app.Id, ct);
                await notices.RaiseAsync(app, NotificationKinds.PluginVersionDisabled, NotificationSeverity.Error,
                    $"plugin.version.disabled:{app.Id:N}:{from}", name, from, to, null,
                    $"{app.Name} switched off",
                    $"<p>Support for {Enc(name)} {Enc(from)} ended and <strong>{Enc(app.Name)}</strong> could not be updated on its own: {Enc(why)}</p>"
                    + "<p>Its data is kept. Open it in your DCMS admin and update it to switch it back on.</p>", ct);
                return new { app.Slug, from, to, upgraded = false, switchedOff = true, why };
            }
            throw new JobFailedException("jobs.error.upgradeRefused", why, ex);
        }
    }

    /// <summary>The database, the broker or another service out of reach: the job tries again, and the app stays on.</summary>
    internal static bool IsPassing(Exception ex) =>
        ex is System.Data.Common.DbException { IsTransient: true } or TimeoutException or HttpRequestException or NATS.Client.Core.NatsException
        || (ex.InnerException is { } inner && IsPassing(inner));

    private static bool AcrossMajors(string from, string to) => PluginVersions.Major(from) < PluginVersions.Major(to);

    private async Task SwitchOffAsync(Guid id, CancellationToken ct)
    {
        var app = await db.PluginInstances.FirstAsync(p => p.Id == id, ct);
        app.Enabled = false;
        app.DisabledForUpgrade = true;
        app.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await PluginInstanceChanges.PublishChange(events, cache, metrics, app, PluginInstanceChangeKind.Disabled, ct);
    }
}
