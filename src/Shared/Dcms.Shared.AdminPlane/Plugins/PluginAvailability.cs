using System.Text.Json;
using Dcms.Shared.Caching;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Messaging;
using Dcms.Shared.Telemetry;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Dcms.AdminApi.Plugins;

/// <summary>
/// Makes each workspace's plugin instances match what it may use (ADR 0043). A plugin the
/// platform takes away has its instances switched off and marked <c>DisabledByPlatform</c>, so
/// every reader that checks <c>Enabled</c> stops it, and its data stays; allowing it again
/// switches back on exactly those. One statement, idempotent, so replicas may run it at once.
/// </summary>
public sealed class PluginAvailability(
    CmsDbContext db, IPlatformSettings settings, IEventPublisher events, ICacheService cache, DcmsMetrics metrics)
{
    private const string Sql = """
        WITH denied AS (
            SELECT t."Id"::uuid AS tenant_id, COALESCE(t."Features" -> 'plugins.denied', @defaults::jsonb) AS list
            FROM tenancy.tenants t
            WHERE @tenant::uuid IS NULL OR t."Id" = @tenant::text
        ),
        off AS (
            UPDATE plugins.plugin_instances p SET "Enabled" = false, "DisabledByPlatform" = true, "UpdatedAt" = now()
            FROM denied d
            WHERE p."TenantId" = d.tenant_id AND p."Enabled" AND jsonb_exists(d.list, p."PluginId")
            RETURNING p."TenantId", p."EnvironmentId", p."Id", p."PluginId", false AS "Enabled"
        ),
        back AS (
            UPDATE plugins.plugin_instances p SET "Enabled" = true, "DisabledByPlatform" = false, "UpdatedAt" = now()
            FROM denied d
            WHERE p."TenantId" = d.tenant_id AND p."DisabledByPlatform" AND NOT jsonb_exists(d.list, p."PluginId")
              AND NOT p."DisabledForUpgrade" -- an unsupported version comes back by its upgrade, not here (ADR 0047)
            RETURNING p."TenantId", p."EnvironmentId", p."Id", p."PluginId", true AS "Enabled"
        )
        SELECT * FROM off UNION ALL SELECT * FROM back
        """;

    public sealed class Change
    {
        public Guid TenantId { get; set; }
        public Guid EnvironmentId { get; set; }
        public Guid Id { get; set; }
        public string PluginId { get; set; } = "";
        public bool Enabled { get; set; }
    }

    /// <summary>One workspace, or every one (null). Returns the instances switched off or back on.</summary>
    public async Task<IReadOnlyList<Change>> ReconcileAsync(Guid? tenantId, CancellationToken ct)
    {
        // Not on the defaults alone: an empty default deny list would switch denied apps back on.
        if (settings.LoadedAt is null) return [];
        List<Change> changed;
        using (RlsScope.Platform())
        {
            changed = await db.Database.SqlQueryRaw<Change>(Sql,
                    new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = (object?)tenantId ?? DBNull.Value },
                    new NpgsqlParameter("defaults", NpgsqlDbType.Text)
                    {
                        Value = JsonSerializer.Serialize(settings.List(PlatformSettings.DefaultPluginsDenied)),
                    })
                .ToListAsync(ct);
        }
        foreach (var c in changed)
        {
            // Each process's cached instance list for that environment, and whoever follows instances.
            using var _ = RlsScope.Environment(c.TenantId, c.EnvironmentId);
            await PluginInstanceChanges.PublishChange(events, cache, metrics,
                new PluginInstance { Id = c.Id, TenantId = c.TenantId, EnvironmentId = c.EnvironmentId, PluginId = c.PluginId },
                c.Enabled ? PluginInstanceChangeKind.Enabled : PluginInstanceChangeKind.Disabled, ct);
        }
        return changed;
    }
}
