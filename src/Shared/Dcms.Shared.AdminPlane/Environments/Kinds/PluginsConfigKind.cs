using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Dcms.AdminApi.Plugins;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Caching;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;
using Dcms.Shared.Telemetry;
using Microsoft.EntityFrameworkCore;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Environments.Kinds;

/// <summary>
/// Plugin instances by slug (ADR 0026): which plugin, whether it is on, and its settings — which is
/// where content types live. Secrets stay in each environment; the data an instance holds is
/// content, and never moves.
/// </summary>
// rls: EnvironmentMigrator calls every kind inside RlsScope.Environment, the environment it works
// on; IgnoreTenantFilter drops only the tenant filter, so queries stay in that environment.
public sealed class PluginsConfigKind(
    CmsDbContext db, TenancyDbContext tenancy, IPluginCatalog catalog,
    IEventPublisher events, ICacheService cache, DcmsMetrics metrics, Dcms.Shared.Vault.ITransitEncryptor transit,
    Dcms.AdminApi.Sites.Git.CodeRepoNames repoNames) : IEnvironmentConfigKind
{
    public string Kind => "plugins";

    public string? Permission => PlatformPermissions.PluginsManage;

    public int Order => 20;

    /// <summary>A named secret of the instance (<c>IPluginSecrets</c>), from the environment's own value.</summary>
    public async Task ApplySecretAsync(Guid tenantId, string key, string name, string value, CancellationToken ct)
    {
        if (name.Length is 0 or > 128) throw new EnvironmentConfigException($"'{name}' is not a secret name.");
        var instance = await db.PluginInstances.IgnoreTenantFilter().AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.Slug == key, ct)
            ?? throw new EnvironmentConfigException($"No plugin instance '{key}' here to keep its secret.");
        var ciphertext = await transit.EncryptAsync(Dcms.PluginSdk.Runtime.Platform.PluginSecrets.KeyName, System.Text.Encoding.UTF8.GetBytes(value), ct);
        var row = await db.PluginSecrets.IgnoreTenantFilter()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.InstanceId == instance.Id && s.Name == name, ct);
        if (row is null)
        {
            db.PluginSecrets.Add(new PluginSecret
            {
                Id = Guid.CreateVersion7(), TenantId = tenantId, PluginId = instance.PluginId, InstanceId = instance.Id,
                Name = name, Ciphertext = ciphertext,
            });
        }
        else
        {
            row.Ciphertext = ciphertext;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    // Version (ADR 0047): the app's pinned plugin version, left out at 1.0.0 so files written before versions stay unchanged.
    private sealed record Value(string PluginId, string Name, string Description, JsonNode? Config, bool Enabled, bool AiToolsEnabled,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Version = null);

    /// <summary>
    /// The instances its configuration binds a consumed contract to, by slug (<see cref="ContractRequirement.BindingConfigKey"/>);
    /// a binding by id names another environment's row and is not followed.
    /// </summary>
    public IEnumerable<ConfigReference> References(string key, JsonElement value)
    {
        if (!value.TryGetProperty(nameof(Value.PluginId), out var id) || catalog.Find(id.GetString() ?? "") is not { } manifest
            || !value.TryGetProperty(nameof(Value.Config), out var config) || config.ValueKind != JsonValueKind.Object) yield break;
        foreach (var need in manifest.Consumes ?? [])
        {
            if (need.BindingConfigKey is { } binding && config.TryGetProperty(binding, out var bound) && bound.ValueKind == JsonValueKind.String
                && bound.GetString() is { Length: > 0 } slug && !Guid.TryParse(slug, out _) && slug != key && !slug.Contains("${{", StringComparison.Ordinal))
            {
                yield return new ConfigReference(Kind, slug, need.Optional);
            }
        }
    }

    public async Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct)
    {
        var instances = await db.PluginInstances.IgnoreTenantFilter().AsNoTracking()
            .Where(p => p.TenantId == tenantId)
            .ToListAsync(ct);
        return instances.Select(p => new EnvironmentConfigItem(p.Slug, JsonSerializer.SerializeToElement(new Value(
                // What the workspace wants: one the platform switched off (ADR 0043) is copied as on,
                // and the platform's pass switches it off where it is applied, to come back with it.
                p.PluginId, p.Name, p.Description, JsonNode.Parse(p.ConfigJson), p.Enabled || p.DisabledByPlatform, p.AiToolsEnabled,
                PluginVersions.IsInitial(p.PluginVersion) ? null : p.PluginVersion)))
            {
                Label = p.Name,
            })
            .ToList();
    }

    public async Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct)
    {
        // Taken away (a rollback of the deployment that brought it): switched off, as the console
        // does, never deleted -- its data would be left without an owner. Deployed again, it is on.
        if (value is null)
        {
            var gone = await db.PluginInstances.IgnoreTenantFilter().FirstOrDefaultAsync(p => p.TenantId == tenantId && p.Slug == key, ct);
            if (gone is not { Enabled: true }) return;
            gone.Enabled = false;
            gone.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            await PluginInstanceChanges.PublishChange(events, cache, metrics, gone, PluginInstanceChangeKind.Disabled, ct);
            return;
        }

        var wanted = value.Value.Deserialize<Value>()!;
        var manifest = catalog.Find(wanted.PluginId)
                       ?? throw new EnvironmentMigrationException("environments.errors.unknownPlugin", wanted.PluginId);
        if (PluginVersions.Compare(wanted.Version ?? PluginVersions.Initial, manifest.Version) > 0)
        {
            throw new EnvironmentMigrationException("environments.errors.pluginTooNew", $"{manifest.Name} {wanted.Version}, this platform runs {manifest.Version}");
        }
        var instance = await db.PluginInstances.IgnoreTenantFilter()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.Slug == key, ct);
        var created = instance is null;
        if (instance is null)
        {
            if (await Tenancy.EnvironmentLinkRules.AppLinkedAsync(tenancy, tenantId, key, ct))
            {
                throw new EnvironmentMigrationException("environments.errors.addressLinked", key);
            }
            instance = new PluginInstance
            {
                Id = Guid.NewGuid(), TenantId = tenantId, PluginId = manifest.Id, PluginVersion = manifest.Version, Slug = key,
            };
            db.PluginInstances.Add(instance);
        }
        else if (instance.PluginId != wanted.PluginId)
        {
            throw new EnvironmentMigrationException("environments.errors.slugTakenByOtherPlugin", key);
        }
        var wasEnabled = !created && instance.Enabled;
        var renamed = !created && instance.Name != wanted.Name;
        instance.Name = wanted.Name;
        instance.Description = wanted.Description;
        instance.ConfigJson = wanted.Config?.ToJsonString() ?? "{}";
        // The app runs the version it runs where it came from (ADR 0047): an upgrade travels with its deployment.
        instance.PluginVersion = wanted.Version ?? PluginVersions.Initial;
        instance.Enabled = wanted.Enabled;
        instance.AiToolsEnabled = wanted.AiToolsEnabled;
        instance.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        // A deployment that renames the app renames its repository here too.
        if (renamed) await repoNames.FollowAppAsync(tenantId, instance.Id, instance.Name, ct);
        // Owner holds everything on it; Member's permissions on it came with the roles (Order 10).
        if (created) await PluginDefaultGrants.ApplyAsync(tenancy, cache, tenantId, manifest, key, memberDefaults: false, ct);

        var change = created ? PluginInstanceChangeKind.Created
            : wasEnabled == instance.Enabled ? PluginInstanceChangeKind.Updated
            : instance.Enabled ? PluginInstanceChangeKind.Enabled : PluginInstanceChangeKind.Disabled;
        await PluginInstanceChanges.PublishChange(events, cache, metrics, instance, change, ct);
    }
}
