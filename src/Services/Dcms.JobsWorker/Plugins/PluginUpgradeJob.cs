using Dcms.Shared.Audit;
using Dcms.Shared.Jobs;

namespace Dcms.AdminApi.Plugins;

/// <summary>Upgrades one app to the plugin version the platform runs (ADR 0047), in the job's tenant and environment.</summary>
public sealed class PluginUpgradeJob(PluginUpgrades upgrades, IAuditRecorder audit) : IJobHandler<PluginUpgradePayload>
{
    public const string Kind = PluginUpgradePayload.Kind;

    public async Task<object?> RunAsync(PluginUpgradePayload payload, IJobContext context)
    {
        var tenantId = context.TenantId!.Value;
        try
        {
            var plan = await upgrades.RunAsync(tenantId, payload.InstanceId, payload.Unattended, context.Cancellation)
                       ?? throw new JobFailedException("jobs.error.noSuchApp", payload.InstanceId.ToString());
            if (plan.Needed)
            {
                audit.Record(AuditActions.PluginInstanceUpgraded).InTenant(tenantId).For("plugin_instance", plan.InstanceId, plan.Slug)
                    .With("plugin", plan.PluginId).With("from", plan.From).With("to", plan.To);
                await audit.FlushAsync(context.Cancellation);
            }
            return new { plan.Slug, plan.From, plan.To, upgraded = plan.Needed };
        }
        catch (PluginUpgradeRefused refused)
        {
            audit.Record(AuditActions.PluginInstanceUpgradeFailed).InTenant(tenantId).For("plugin_instance", refused.Plan.InstanceId, refused.Plan.Slug)
                .With("plugin", refused.Plan.PluginId).With("from", refused.Plan.From).With("to", refused.Plan.To).With("why", refused.Message);
            await audit.FlushAsync(context.Cancellation);
            throw new JobFailedException("jobs.error.upgradeRefused", refused.Message, refused);
        }
    }
}
