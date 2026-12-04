using System.Text.Json;

namespace Dcms.Shared.Data.Platform;

public enum SettingKind { Int, Bool, Enum, Text, List }

/// <param name="Key">Stable: what the stored overrides and every reader name.</param>
/// <param name="Default">The platform's value until the console overrides it: a long, bool, string or string[].</param>
/// <param name="Min">Int: the lowest override. List: unused.</param>
/// <param name="Max">Int: the highest override. Text: the most characters. List: the most entries.</param>
/// <param name="Options">Enum: the allowed values. List: when set, the allowed entries.</param>
public sealed record SettingDefinition(
    string Key, string Group, string Title, string Description, SettingKind Kind, object Default,
    long? Min = null, long? Max = null, IReadOnlyList<string>? Options = null)
{
    public JsonElement DefaultJson { get; } = JsonSerializer.SerializeToElement(Default);
}

/// <summary>
/// One overridden platform setting (ADR 0043): only overrides are stored; a key absent here is
/// the catalogue's default.
/// </summary>
public sealed class PlatformSetting
{
    public string Key { get; set; } = string.Empty;

    /// <summary>The value as JSON (jsonb): a number, boolean, string or array of strings.</summary>
    public string Value { get; set; } = "null";

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Who set it, as the console showed them: the operator's email or subject.</summary>
    public string? UpdatedBy { get; set; }
}

/// <summary>
/// Every platform-wide setting the platform console can change (ADR 0043): its default, kind and
/// range. The single source of the defaults. <b>No secrets</b>: API keys and passwords stay in
/// Vault, where the deploy puts them; a test holds this list to that.
/// </summary>
public static class PlatformSettings
{
    public const string DeletionGraceDays = "tenants.deletionGraceDays";

    public static readonly IReadOnlyList<SettingDefinition> All =
    [
        new(DeletionGraceDays, "Workspaces", "Deletion grace period",
            "Days a deleted workspace stays suspended, and can be restored, before it is purged.",
            SettingKind.Int, 30L, Min: 1, Max: 365),
    ];

    private static readonly Dictionary<string, SettingDefinition> ByKey = All.ToDictionary(s => s.Key, StringComparer.Ordinal);

    public static SettingDefinition Get(string key) =>
        ByKey.TryGetValue(key, out var setting) ? setting : throw new ArgumentException($"No platform setting '{key}'.", nameof(key));

    public static bool Exists(string key) => ByKey.ContainsKey(key);

    /// <summary>What is wrong with <paramref name="value"/> for <paramref name="key"/>, or null.</summary>
    public static string? Validate(string key, JsonElement value)
    {
        if (!ByKey.TryGetValue(key, out var s)) return $"There is no setting '{key}'.";
        switch (s.Kind)
        {
            case SettingKind.Int:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var n)) return $"{s.Title} must be a whole number.";
                if ((s.Min is { } min && n < min) || (s.Max is { } max && n > max)) return $"{s.Title} must be between {s.Min:N0} and {s.Max:N0}.";
                return null;
            case SettingKind.Bool:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : $"{s.Title} must be on or off.";
            case SettingKind.Enum:
                return value.ValueKind == JsonValueKind.String && s.Options!.Contains(value.GetString()!, StringComparer.Ordinal)
                    ? null
                    : $"{s.Title} must be one of: {string.Join(", ", s.Options!)}.";
            case SettingKind.Text:
                if (value.ValueKind != JsonValueKind.String) return $"{s.Title} must be text.";
                return value.GetString()!.Length > (s.Max ?? 2_000) ? $"{s.Title} is at most {s.Max ?? 2_000:N0} characters." : null;
            case SettingKind.List:
                if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
                {
                    return $"{s.Title} must be a list of text entries.";
                }
                var entries = value.EnumerateArray().Select(e => e.GetString()!).ToList();
                if (entries.Count > (s.Max ?? 500)) return $"{s.Title} has at most {s.Max ?? 500:N0} entries.";
                if (entries.Any(e => e.Length is 0 or > 256)) return $"Each entry of {s.Title} is 1-256 characters.";
                if (s.Options is { } options && entries.FirstOrDefault(e => !options.Contains(e, StringComparer.Ordinal)) is { } bad)
                {
                    return $"'{bad}' is not one of {s.Title}'s choices: {string.Join(", ", options)}.";
                }
                return null;
            default:
                return $"{s.Title} cannot be set.";
        }
    }
}

/// <summary>
/// The platform's settings as this process last read them (ADR 0043): each one's override, else
/// its catalogue default. Synchronous on purpose: the edge, identity's sign-in pages and
/// cookie events read these on the request path. Kept current by <c>PlatformSettingsRefresher</c>.
/// </summary>
public interface IPlatformSettings
{
    long Int(string key);
    bool Bool(string key);
    string Text(string key);
    IReadOnlyList<string> List(string key);
}

/// <summary>The snapshot behind <see cref="IPlatformSettings"/>: replaced whole, read without locks.</summary>
public sealed class PlatformSettingsSnapshot : IPlatformSettings
{
    private volatile IReadOnlyDictionary<string, JsonElement> _overrides = new Dictionary<string, JsonElement>();

    /// <summary>When the overrides were last read from the database; null until the first read.</summary>
    public DateTimeOffset? LoadedAt { get; private set; }

    /// <summary>Takes the stored rows; an invalid or unknown one is ignored, so a bad row falls back to the default.</summary>
    public void Replace(IEnumerable<(string Key, string Value)> rows)
    {
        var overrides = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, json) in rows)
        {
            try
            {
                var value = JsonSerializer.Deserialize<JsonElement>(json);
                if (PlatformSettings.Validate(key, value) is null) overrides[key] = value;
            }
            catch (JsonException)
            {
                // A malformed row reads as the default.
            }
        }
        _overrides = overrides;
        LoadedAt = DateTimeOffset.UtcNow;
    }

    private JsonElement Value(string key, SettingKind kind)
    {
        var setting = PlatformSettings.Get(key);
        if (setting.Kind != kind) throw new InvalidOperationException($"Platform setting '{key}' is {setting.Kind}, not {kind}.");
        return _overrides.TryGetValue(key, out var value) ? value : setting.DefaultJson;
    }

    public long Int(string key) => Value(key, SettingKind.Int).GetInt64();
    public bool Bool(string key) => Value(key, SettingKind.Bool).GetBoolean();

    public string Text(string key)
    {
        var kind = PlatformSettings.Get(key).Kind == SettingKind.Enum ? SettingKind.Enum : SettingKind.Text;
        return Value(key, kind).GetString() ?? "";
    }

    public IReadOnlyList<string> List(string key) =>
        [.. Value(key, SettingKind.List).EnumerateArray().Select(e => e.GetString()!)];
}
