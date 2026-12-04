using System.Text.Json;
using Dcms.Shared.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Shared.Data.Tenancy;

/// <param name="Default">The platform setting that is the default for every workspace; its kind and checks are this feature's.</param>
public sealed record FeatureDefinition(string Key, string Title, string Description, string Default);

/// <summary>
/// What a workspace may use (ADR 0043): each feature is a platform default (a platform setting)
/// that the console can override for one workspace, in <c>tenancy.tenants."Features"</c>.
/// </summary>
public static class TenantFeatures
{
    public const string PluginsDenied = "plugins.denied";
    public const string RenderModes = "sites.renderModes";
    public const string CustomDomains = "domains.custom";
    public const string AiPlatformKey = "ai.platformKey";

    public static readonly IReadOnlyList<FeatureDefinition> All =
    [
        new(PluginsDenied, "Plugins not offered", "Their apps stop working, with their data kept, until allowed again.", PlatformSettings.DefaultPluginsDenied),
        new(RenderModes, "Site kinds offered", "The kinds of site it may create; existing sites keep serving.", PlatformSettings.DefaultRenderModes),
        new(CustomDomains, "Own domains", "May add domains of its own; provided addresses are always allowed.", PlatformSettings.DefaultCustomDomains),
        new(AiPlatformKey, "Platform AI key", "May use the platform's AI key when it has none of its own.", PlatformSettings.DefaultAiPlatformKey),
    ];

    private static readonly Dictionary<string, FeatureDefinition> ByKey = All.ToDictionary(f => f.Key, StringComparer.Ordinal);

    public static bool Exists(string key) => ByKey.ContainsKey(key);

    public static string? Validate(string key, JsonElement value) =>
        ByKey.TryGetValue(key, out var f) ? PlatformSettings.Validate(f.Default, value) : $"There is no feature '{key}'.";

    /// <summary>The stored overrides that are still valid; anything else reads as the default.</summary>
    public static Dictionary<string, JsonElement> Parse(string? json)
    {
        var overrides = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return overrides;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return overrides;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (Validate(p.Name, p.Value) is null) overrides[p.Name] = p.Value.Clone();
            }
        }
        catch (JsonException)
        {
        }
        return overrides;
    }

    public static TenantFeatureSet Effective(IReadOnlyDictionary<string, JsonElement> overrides, IPlatformSettings settings)
    {
        IReadOnlyList<string> List(string key) => overrides.TryGetValue(key, out var v)
            ? [.. v.EnumerateArray().Select(e => e.GetString()!)]
            : settings.List(ByKey[key].Default);
        bool Bool(string key) => overrides.TryGetValue(key, out var v) ? v.GetBoolean() : settings.Bool(ByKey[key].Default);
        return new TenantFeatureSet(List(PluginsDenied), List(RenderModes), Bool(CustomDomains), Bool(AiPlatformKey));
    }

    public static string Refusal(string what) => $"{what} is not available on this workspace. Ask the platform's operators if you need it.";
}

public sealed record TenantFeatureSet(
    IReadOnlyList<string> DeniedPlugins, IReadOnlyList<string> RenderModes, bool CustomDomains, bool AiPlatformKey)
{
    public bool PluginAllowed(string pluginId) => !DeniedPlugins.Contains(pluginId, StringComparer.Ordinal);
    public bool RenderModeAllowed(string mode) => RenderModes.Contains(mode, StringComparer.OrdinalIgnoreCase);
}

/// <summary>A workspace's features: its overrides over the platform's defaults. Overrides are cached a minute per process.</summary>
public interface ITenantFeatures
{
    Task<TenantFeatureSet> GetAsync(Guid tenantId, CancellationToken ct);
    void Evict(Guid tenantId);
}

public sealed class TenantFeaturesReader(IServiceScopeFactory scopes, IMemoryCache cache, IPlatformSettings settings) : ITenantFeatures
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);

    public async Task<TenantFeatureSet> GetAsync(Guid tenantId, CancellationToken ct)
    {
        var overrides = await cache.GetOrCreateAsync(("tenant-features", tenantId), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            var json = await db.Tenants.IgnoreTenantFilter().AsNoTracking()
                .Where(t => t.Id == tenantId.ToString()).Select(t => t.FeaturesJson).FirstOrDefaultAsync(ct);
            return TenantFeatures.Parse(json);
        });
        return TenantFeatures.Effective(overrides!, settings);
    }

    public void Evict(Guid tenantId) => cache.Remove(("tenant-features", tenantId));
}
