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
    public const string InvitationLifetimeDays = "invitations.lifetimeDays";
    public const string AuditRetentionDays = "retention.auditDays";
    public const string JobsRetentionDays = "retention.jobsDays";
    public const string NotificationsRetentionDays = "retention.notificationsDays";
    public const string AiConversationRetentionDays = "retention.aiConversationDays";
    public const string IdeRunRetentionDays = "retention.ideRunDays";
    public const string SignupMode = "signup.mode";
    public const string SignupAllowedDomains = "signup.allowedDomains";
    public const string SignupRequireEmailConfirmation = "signup.requireEmailConfirmation";
    public const string PasswordMinLength = "auth.passwordMinLength";
    public const string LockoutAttempts = "auth.lockoutAttempts";
    public const string LockoutMinutes = "auth.lockoutMinutes";
    public const string SessionDays = "auth.sessionDays";
    public const string AccessTokenMinutes = "auth.accessTokenMinutes";
    public const string RefreshTokenDays = "auth.refreshTokenDays";
    public const string GoogleEnabled = "auth.googleEnabled";
    public const string DefaultPluginsDenied = "features.default.pluginsDenied";
    public const string DefaultRenderModes = "features.default.renderModes";
    public const string DefaultCustomDomains = "features.default.customDomains";
    public const string DefaultAiPlatformKey = "features.default.aiPlatformKey";
    public const string AiDefaultModel = "ai.defaultModel";
    public const string AiProviderKinds = "ai.providerKinds";
    public const string NoticeMessage = "notice.message";
    public const string NoticeLevel = "notice.level";
    public const string NoticeTenants = "notice.tenants";
    public const string MaintenanceEnabled = "maintenance.enabled";
    public const string MaintenanceMessage = "maintenance.message";

    /// <summary>The AI provider kinds a workspace may use (Inherit is not one: it means "the platform's").</summary>
    public static readonly string[] AiKinds = ["Anthropic", "OpenAi", "Ollama", "LmStudio"];

    /// <summary>Who may create a platform account (<see cref="SignupMode"/>).</summary>
    public static class SignupModes
    {
        public const string Open = "open";
        public const string Invite = "invite";
        public const string Closed = "closed";
    }

    public static readonly IReadOnlyList<SettingDefinition> All =
    [
        new(DeletionGraceDays, "Workspaces", "Deletion grace period",
            "Days a deleted workspace stays suspended, and can be restored, before it is purged.",
            SettingKind.Int, 30L, Min: 1, Max: 365),
        new(InvitationLifetimeDays, "Workspaces", "Invitation lifetime",
            "Days an invitation link works; resending starts it again.",
            SettingKind.Int, 7L, Min: 1, Max: 90),

        new(AuditRetentionDays, "Retention", "Audit log",
            "Days audit records are kept. Removed a whole month at a time, once every record of it is past this.",
            SettingKind.Int, 400L, Min: 90, Max: 3650),
        new(JobsRetentionDays, "Retention", "Finished jobs",
            "Days a finished background job stays in the jobs list.",
            SettingKind.Int, 30L, Min: 1, Max: 365),
        new(NotificationsRetentionDays, "Retention", "Read notifications",
            "Days a read or dismissed notification is kept.",
            SettingKind.Int, 90L, Min: 1, Max: 3650),
        new(AiConversationRetentionDays, "Retention", "AI conversations",
            "Days an assistant conversation is kept after its last message.",
            SettingKind.Int, 180L, Min: 1, Max: 3650),
        new(IdeRunRetentionDays, "Retention", "IDE agent runs",
            "Days an IDE agent run is kept after its last message.",
            SettingKind.Int, 45L, Min: 1, Max: 3650),

        new(SignupMode, "Who may join", "Sign-up",
            "Who may create a platform account: anyone (open), only an address a workspace has invited (invite), or no one (closed). Existing accounts are not affected.",
            SettingKind.Enum, SignupModes.Open, Options: [SignupModes.Open, SignupModes.Invite, SignupModes.Closed]),
        new(SignupAllowedDomains, "Who may join", "Allowed email domains",
            "With open sign-up, only addresses at these domains may sign up (an invited address always may). Empty: any domain.",
            SettingKind.List, Array.Empty<string>(), Max: 200),
        new(SignupRequireEmailConfirmation, "Who may join", "Confirm email address",
            "New accounts must confirm their address before they can sign in. Always so with invite-only sign-up. Accounts made before this was switched on are not asked.",
            SettingKind.Bool, false),

        // Platform accounts only: a workspace's site users (realms) keep their own rules.
        new(PasswordMinLength, "Security", "Shortest password",
            "Characters a new platform password needs at least. Existing passwords keep working.",
            SettingKind.Int, 10L, Min: 8, Max: 128),
        new(LockoutAttempts, "Security", "Failed sign-ins before lockout",
            "Wrong passwords in a row that lock an account for the lockout period.",
            SettingKind.Int, 5L, Min: 1, Max: 100),
        new(LockoutMinutes, "Security", "Lockout period",
            "Minutes a locked account must wait before trying again.",
            SettingKind.Int, 5L, Min: 1, Max: 1440),
        new(SessionDays, "Security", "Sign-in lasts",
            "Days a browser sign-in lasts before the password is asked again, however active it is.",
            SettingKind.Int, 14L, Min: 1, Max: 14),
        new(AccessTokenMinutes, "Security", "Access token lifetime",
            "Minutes a console or CLI access token is valid; it is renewed silently while the sign-in lasts.",
            SettingKind.Int, 10L, Min: 1, Max: 60),
        new(RefreshTokenDays, "Security", "Renewal lifetime",
            "Days a console or CLI can keep renewing its access without signing in again.",
            SettingKind.Int, 14L, Min: 1, Max: 14),
        new(GoogleEnabled, "Security", "Sign in with Google",
            "Offer Google sign-in, where the platform has Google credentials.",
            SettingKind.Bool, true),

        // What every workspace has unless the console sets otherwise for it (TenantFeatures).
        new(DefaultPluginsDenied, "Workspace features", "Plugins not offered",
            "Plugin ids workspaces may not use. Their existing apps stop working, with their data kept, and work again once allowed.",
            SettingKind.List, Array.Empty<string>(), Max: 200),
        new(DefaultRenderModes, "Workspace features", "Site kinds offered",
            "The kinds of site a workspace may create. Existing sites keep serving.",
            SettingKind.List, Enum.GetNames<Sites.SiteRenderMode>().Where(m => m != nameof(Sites.SiteRenderMode.NodeApp)).ToArray(), Options: Enum.GetNames<Sites.SiteRenderMode>()),
        new(DefaultCustomDomains, "Workspace features", "Own domains",
            "Workspaces may add domains of their own; the addresses the platform provides are always allowed.",
            SettingKind.Bool, true),
        new(DefaultAiPlatformKey, "Workspace features", "Platform AI key",
            "Workspaces without an AI key of their own may use the platform's.",
            SettingKind.Bool, true),

        new(AiDefaultModel, "AI", "Default model",
            "The model used where neither a person nor a workspace chose one. Empty: the deployment's default.",
            SettingKind.Text, "", Max: 200),
        new(AiProviderKinds, "AI", "Provider kinds",
            "The kinds of AI provider a workspace may configure and use.",
            SettingKind.List, AiKinds, Options: AiKinds),

        new(NoticeMessage, "Announcements", "Announcement",
            "A line shown across the top of the admin and the platform console. Empty: none.",
            SettingKind.Text, "", Max: 500),
        new(NoticeLevel, "Announcements", "How loud",
            "How the announcement is shown.",
            SettingKind.Enum, "info", Options: ["info", "warning", "critical"]),
        new(NoticeTenants, "Announcements", "Only for workspaces",
            "Workspace slugs that see the announcement in the admin. Empty: every workspace. The console always shows it.",
            SettingKind.List, Array.Empty<string>(), Max: 500),
        new(MaintenanceEnabled, "Maintenance", "Maintenance mode",
            "Refuses every change made through the platform, except to the platform console and to signing in; everything still reads, and background work goes on.",
            SettingKind.Bool, false),
        new(MaintenanceMessage, "Maintenance", "Maintenance message",
            "What a refused change, and the banner, say.",
            SettingKind.Text, "The platform is under maintenance: changes cannot be saved for now.", Max: 500),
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
    /// <summary>
    /// When the platform's own values were last read; null while only the catalogue defaults are
    /// known. Destructive work (retention, purges) waits for it: a default shorter than what the
    /// operator set would delete what they chose to keep.
    /// </summary>
    DateTimeOffset? LoadedAt { get; }
    long Int(string key);
    bool Bool(string key);
    string Text(string key);
    IReadOnlyList<string> List(string key);
}

/// <summary>The snapshot behind <see cref="IPlatformSettings"/>: replaced whole, read without locks.</summary>
public sealed class PlatformSettingsSnapshot : IPlatformSettings
{
    private volatile Dictionary<string, JsonElement> _overrides = [];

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

/// <summary>What a banner shows (ADR 0043): the announcement where it applies, and maintenance mode.</summary>
public sealed record PlatformNotice(string? Message, string Level, bool Maintenance, string MaintenanceMessage)
{
    /// <param name="tenantSlug">The workspace being looked at; null in the platform console, which sees every announcement.</param>
    public static PlatformNotice? For(IPlatformSettings settings, string? tenantSlug, bool console = false)
    {
        var message = settings.Text(PlatformSettings.NoticeMessage);
        var tenants = settings.List(PlatformSettings.NoticeTenants);
        var shown = message.Length > 0
                    && (console || tenants.Count == 0 || (tenantSlug is not null && tenants.Contains(tenantSlug, StringComparer.OrdinalIgnoreCase)));
        var maintenance = settings.Bool(PlatformSettings.MaintenanceEnabled);
        return shown || maintenance
            ? new PlatformNotice(shown ? message : null, settings.Text(PlatformSettings.NoticeLevel), maintenance,
                settings.Text(PlatformSettings.MaintenanceMessage))
            : null;
    }
}
