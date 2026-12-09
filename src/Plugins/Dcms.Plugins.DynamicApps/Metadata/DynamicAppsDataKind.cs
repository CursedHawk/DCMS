using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.Plugins.DynamicApps.Api;
using Dcms.Plugins.DynamicApps.Data;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Plugins.DynamicApps.Metadata;

/// <summary>
/// The rows of every application's system tables (epic #709), one item each, keyed
/// <c>{app}/{table}/{row key}</c>: a deployment reviews, merges, refuses and rolls back a row as
/// it does any configuration, and the environment's locks decide who may change it there. The
/// rows of every other table never move.
/// </summary>
// rls: EnvironmentMigrator calls every kind inside RlsScope.Environment, the environment it works
// on; IgnoreTenantFilter drops only the tenant filter, so queries stay in that environment.
internal sealed class DynamicAppsDataKind(CmsDbContext cms, PluginContextFactory contexts, IServiceProvider services) : IEnvironmentConfigKind
{
    public const string Name = "dynamic-apps-data";

    public string Kind => Name;

    public string? Permission => DynamicAppsPermissions.DataWrite;

    public string? InstanceOf(string key) => Parse(key).App;

    /// <summary>A system row lives in its app's published model, whose tables it fills.</summary>
    public IEnumerable<ConfigReference> References(string key, JsonElement value) => [new ConfigReference("dynamic-apps", Parse(key).App)];

    /// <summary>After the applications (100): a row lands in the table its model brought.</summary>
    public int Order => 110;

    public async Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct)
    {
        var instances = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.PluginId == DynamicAppsPlugin.PluginId)
            .OrderBy(p => p.Slug)
            .ToListAsync(ct);
        var items = new List<EnvironmentConfigItem>();
        foreach (var instance in instances)
        {
            using var scope = await DynamicAppsConfigKind.InstanceScopeAsync(contexts, services, tenantId, instance.Slug, ct);
            foreach (var row in await scope.ServiceProvider.GetRequiredService<RecordService>().SystemRowsAsync(ct))
            {
                items.Add(new EnvironmentConfigItem($"{instance.Slug}/{row.Table}/{row.Key}", JsonSerializer.SerializeToElement(row.Values))
                {
                    Label = $"{instance.Name} · {row.Table} · {row.Name ?? row.Key.ToString()}",
                });
            }
        }
        return items;
    }

    /// <summary>
    /// Rows after the rows they point at (a lookup's value is its target's key), so one that
    /// arrives with what it points at finds it; rows taken away last, in any order (a system row
    /// pointing at one is the deployment's to change too: the pointer is cleared). A cycle keeps
    /// the order it was given.
    /// </summary>
    public IReadOnlyList<int> ApplyOrder(IReadOnlyList<(string Key, JsonElement? Value)> writes)
    {
        var at = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < writes.Count; i++) at[writes[i].Key] = i;
        List<int> PointsAt(int i)
        {
            var (key, value) = writes[i];
            var app = key[..key.IndexOf('/')];
            var found = new List<int>();
            if (value is { ValueKind: JsonValueKind.Object } row)
            {
                foreach (var field in row.EnumerateObject())
                {
                    if (field.Value.ValueKind != JsonValueKind.String || !Guid.TryParse(field.Value.GetString(), out var target)) continue;
                    // Same app, any of its system tables: the key's table is not in the value.
                    found.AddRange(at.Where(a => a.Key.StartsWith(app + "/", StringComparison.Ordinal) && a.Key.EndsWith("/" + target, StringComparison.Ordinal)
                        && a.Value != i).Select(a => a.Value));
                }
            }
            return found;
        }
        var order = new List<int>();
        var seen = new bool[writes.Count]; // set on entry: a cycle stops where it started
        void Visit(int i)
        {
            if (seen[i]) return;
            seen[i] = true;
            foreach (var d in PointsAt(i).Where(d => writes[d].Value is not null)) Visit(d);
            order.Add(i);
        }
        for (var i = 0; i < writes.Count; i++) if (writes[i].Value is not null) Visit(i);
        order.AddRange(Enumerable.Range(0, writes.Count).Where(i => writes[i].Value is null));
        return order;
    }

    public async Task<string?> NoticeAsync(Guid tenantId, string key, JsonElement? value, CancellationToken ct)
    {
        if (value is not null) return null;
        var (app, table, row) = Parse(key);
        using var scope = await DynamicAppsConfigKind.InstanceScopeAsync(contexts, services, tenantId, app, ct);
        var found = await scope.ServiceProvider.GetRequiredService<RecordService>().ReferencesAsync(table, row, ct);
        return found.Count == 0 ? null : string.Join(" ", found.Select(f => f.Message));
    }

    public async Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct)
    {
        var (app, table, row) = Parse(key);
        try
        {
            using var scope = await DynamicAppsConfigKind.InstanceScopeAsync(contexts, services, tenantId, app, ct);
            var records = scope.ServiceProvider.GetRequiredService<RecordService>();
            if (value is null)
            {
                await records.UndeployRowAsync(table, row, new RecordService.Undeploy(context.Choice == ClearLinks), ct);
            }
            else
            {
                await records.DeployRowAsync(table, row, JsonNode.Parse(value.Value.GetRawText()) as JsonObject ?? [], ct);
            }
        }
        catch (RecordReferencedException e)
        {
            throw new EnvironmentConfigException(e.Required
                ? $"row {row} of {app}/{table}: {e.Message}"
                : $"row {row} of {app}/{table}: {e.Message} Choose to clear these links to deploy anyway.");
        }
        catch (Exception e) when (e is ContractValidationException or ContractConflictException or RecordValidationException)
        {
            throw new EnvironmentConfigException($"row {row} of {app}/{table}: {e.Message}");
        }
    }

    /// <summary>The engine's own resolution name (EnvironmentMigrator.ClearLinks), which the SDK carries as a string.</summary>
    private const string ClearLinks = "clear-links";

    private static (string App, string Table, Guid Row) Parse(string key)
    {
        var parts = key.Split('/');
        return parts.Length == 3 && Guid.TryParse(parts[2], out var row)
            ? (parts[0], parts[1], row)
            : throw new EnvironmentConfigException($"'{key}' is not a system table row");
    }
}
