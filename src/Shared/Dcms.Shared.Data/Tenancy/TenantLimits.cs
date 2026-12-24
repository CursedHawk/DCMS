using System.Text.Json;

namespace Dcms.Shared.Data.Tenancy;

/// <param name="Key">Stable: what the overrides JSON and every enforcement point name.</param>
/// <param name="Default">The platform's value for every tenant without an override; null is unlimited.</param>
/// <param name="Min">The lowest override the console accepts.</param>
/// <param name="Max">The highest: what the platform itself can give (a hard cap elsewhere clamps above it).</param>
public sealed record LimitDefinition(
    string Key, string Group, string Title, string Description, string Unit, long? Default, long Min, long Max);

/// <summary>
/// Every per-tenant limit (ADR 0042): the platform's defaults, which hold for a tenant until the
/// platform console overrides one (<c>tenancy.tenants."Limits"</c>, only the overrides). The
/// defaults here are the single source: nothing else carries the number.
/// </summary>
public static class TenantLimits
{
    public const string AiTokensPerDay = "ai.tokensPerDay";
    public const string AiCallsPerMinute = "ai.callsPerMinute";

    public const string FunctionsQueuedRuns = "functions.queuedRuns";
    public const string FunctionsHttpRuns = "functions.httpRuns";
    public const string FunctionsTimeoutSeconds = "functions.maxTimeoutSeconds";
    public const string FunctionsMemoryMb = "functions.maxMemoryMb";
    public const string FunctionsKeepWarmMinutes = "functions.keepWarmMaxMinutes";
    public const string FunctionsFetchesPerRun = "functions.fetchesPerRun";
    public const string FunctionsEmailsPerRun = "functions.emailsPerRun";
    public const string FunctionsPublicCallsPerMinute = "functions.publicCallsPerMinute";
    public const string FunctionsSandboxMemoryMb = "functions.sandboxMemoryMb";
    public const string FunctionsSandboxCpus = "functions.sandboxCpus";

    public const string Environments = "workspace.environments";
    public const string Sites = "workspace.sites";
    public const string Members = "workspace.members";
    public const string DataTables = "data.tablesPerApp";
    public const string DataIndexes = "data.indexes";
    public const string DataSystemTableRows = "data.systemTableRows";
    public const string UploadMb = "media.maxUploadMb";

    public const string EmailsPerHour = "messaging.emailsPerHour";
    public const string WebSocketConnections = "messaging.webSocketConnections";
    public const string DataPublicWritesPerHour = "data.publicWritesPerHour";
    public const string WebSocketConnectionsPerAddress = "messaging.webSocketConnectionsPerAddress";
    public const string FormSubmissionsPerHour = "messaging.formSubmissionsPerHour";
    public const string LiveChatMessagesPerMinute = "messaging.liveChatMessagesPerMinute";
    public const string SiteSignInsPerMinute = "auth.siteSignInsPerMinute";

    public const string AiProviders = "ai.providers";
    public const string FunctionsPerApp = "functions.perApp";
    public const string FunctionsHttpQueuedRuns = "functions.httpQueuedRuns";
    public const string FunctionApiKeys = "functions.apiKeysPerApp";
    public const string CustomDomains = "workspace.customDomains";

    public const string AnalyticsRetentionDays = "retention.analyticsDays";
    public const string FunctionRunRetentionDays = "retention.functionRunDays";
    public const string FunctionHttpRunsKept = "retention.functionHttpRunsKept";

    public static readonly IReadOnlyList<LimitDefinition> All =
    [
        new(AiTokensPerDay, "AI usage", "Tokens per day", "AI tokens the whole workspace may use in a day, every person and agent together.", "tokens", 5_000_000, 0, 1_000_000_000),
        new(AiProviders, "AI usage", "AI providers", "Providers (keys and endpoints) the workspace may set up.", "providers", 20, 1, 200),
        new(AiCallsPerMinute, "AI usage", "Requests per person per minute", "How fast one person (or their agents) may call the AI.", "per minute", 60, 1, 10_000),

        new(FunctionsQueuedRuns, "Functions", "Queued runs at once", "Background runs (events, schedules, queues) running at the same time.", "runs", 2, 1, 16),
        new(FunctionsHttpRuns, "Functions", "HTTP runs at once", "Function calls over HTTP running at the same time, per server.", "runs", 4, 1, 32),
        new(FunctionsHttpQueuedRuns, "Functions", "Queued HTTP runs", "Runs asked for over HTTP with ?async=1 that may wait at once; more are refused until some have run.", "runs", 200, 1, 10_000),
        new(FunctionsTimeoutSeconds, "Functions", "Longest run", "The most any one run may take; a function asking for more gets this.", "seconds", 300, 1, 300),
        new(FunctionsMemoryMb, "Functions", "Memory per run", "The most memory any one run may ask for.", "MB", 256, 32, 256),
        new(FunctionsKeepWarmMinutes, "Functions", "Keep warm, at most", "The longest an app may keep its functions loaded after the last call.", "minutes", 1440, 5, 1440),
        new(FunctionsFetchesPerRun, "Functions", "Web requests per run", "Outgoing HTTP requests one run may make.", "requests", 50, 0, 1_000),
        new(FunctionsEmailsPerRun, "Functions", "Emails per run", "Emails one run may send.", "emails", 20, 0, 1_000),
        new(FunctionsPublicCallsPerMinute, "Functions", "Public calls per app per minute", "Calls from sites and the public to one app's functions.", "per minute", 3_000, 1, 100_000),
        new(FunctionsSandboxMemoryMb, "Functions", "Sandbox memory", "Memory for all of an environment's running functions together.", "MB", 768, 256, 4_096),
        new(FunctionsPerApp, "Functions", "Functions per app", "Functions one app's repository may hold.", "functions", 200, 1, 1_000),
        new(FunctionApiKeys, "Functions", "API keys per app", "Live API keys one app may have in an environment.", "keys", 100, 1, 1_000),
        new(FunctionsSandboxCpus, "Functions", "Sandbox CPUs", "CPUs for all of an environment's running functions together.", "CPUs", 2, 1, 4),

        new(Environments, "Workspace size", "Environments", "Production included.", "environments", 10, 1, 50),
        new(Sites, "Workspace size", "Sites", "Sites in each environment.", "sites", null, 0, 10_000),
        new(CustomDomains, "Workspace size", "Own domains", "Domains of its own in each environment; the addresses the platform provides do not count.", "domains", null, 0, 10_000),
        new(Members, "Workspace size", "Members", "People in the workspace.", "people", null, 1, 100_000),
        new(DataTables, "Workspace size", "Tables per app", "Dynamic Apps tables one app may define.", "tables", 100, 1, 1_000),
        new(DataIndexes, "Workspace size", "Record indexes", "Dynamic Apps indexes across the whole workspace.", "indexes", 128, 0, 1_024),
        new(DataSystemTableRows, "Workspace size", "Rows per system table", "Rows a Dynamic Apps system table may hold: each one deploys with the app.", "rows", 1_000, 1, 10_000),
        new(UploadMb, "Workspace size", "Largest upload", "The biggest single file the media library takes.", "MB", 1_024, 1, 1_024),

        new(EmailsPerHour, "Messaging", "Emails per hour", "Emails each app may send in an hour.", "per hour", 1_000, 0, 100_000),
        new(WebSocketConnections, "Messaging", "Live connections", "Open WebSocket connections, per server.", "connections", 2_000, 0, 100_000),
        new(DataPublicWritesPerHour, "Messaging", "Public form writes per hour", "Records the public may write to a Dynamic Apps table, per address per hour.", "per hour", 120, 1, 100_000),
        new(WebSocketConnectionsPerAddress, "Messaging", "Live connections per address", "Open WebSocket connections from one address, per server.", "connections", 50, 1, 100_000),
        new(FormSubmissionsPerHour, "Messaging", "Form submissions per hour", "Submissions one address may send to a form in an hour.", "per hour", 30, 1, 100_000),
        new(LiveChatMessagesPerMinute, "Messaging", "Live chat messages per minute", "Visitor messages one address may send in a minute, across all its conversations.", "per minute", 30, 1, 10_000),
        new(SiteSignInsPerMinute, "Site sign-in", "Sign-in attempts per minute", "Visitor sign-in and sign-up attempts from one address in a minute; wrong passwords for one email get ten times it from everywhere together.", "per minute", 10, 1, 1_000),

        new(AnalyticsRetentionDays, "Retention", "Analytics events kept", "Raw page-view events are deleted after this; daily totals are kept.", "days", 90, 1, 3_650),
        new(FunctionRunRetentionDays, "Retention", "Function runs kept", "Finished function runs are deleted after this.", "days", 30, 1, 365),
        new(FunctionHttpRunsKept, "Retention", "Successful HTTP runs kept", "Per function, the newest successful HTTP runs kept; older ones are deleted.", "runs", 1_000, 10, 100_000),
    ];

    private static readonly Dictionary<string, LimitDefinition> ByKey = All.ToDictionary(l => l.Key, StringComparer.Ordinal);

    public static LimitDefinition Get(string key) =>
        ByKey.TryGetValue(key, out var limit) ? limit : throw new ArgumentException($"No limit '{key}'.", nameof(key));

    /// <summary>A tenant's overrides as stored; unknown or malformed entries are dropped.</summary>
    public static Dictionary<string, long> Parse(string? json)
    {
        var overrides = new Dictionary<string, long>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json)) return overrides;
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return overrides;
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            if (ByKey.ContainsKey(entry.Name) && entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt64(out var value))
            {
                overrides[entry.Name] = value;
            }
        }
        return overrides;
    }

    /// <summary>What is wrong with a set of overrides (null values reset to the default), or null.</summary>
    public static string? Validate(IReadOnlyDictionary<string, long?> overrides)
    {
        foreach (var (key, value) in overrides)
        {
            if (!ByKey.TryGetValue(key, out var limit)) return $"There is no limit '{key}'.";
            if (value is { } v && (v < limit.Min || v > limit.Max))
            {
                return $"{limit.Title} must be between {limit.Min:N0} and {limit.Max:N0} {limit.Unit}.";
            }
        }
        return null;
    }

    /// <summary>The overrides to store: nulls (reset to default) left out; null when none remain.</summary>
    public static string? Serialize(IReadOnlyDictionary<string, long?> overrides)
    {
        var kept = overrides.Where(o => o.Value is not null).OrderBy(o => o.Key, StringComparer.Ordinal)
            .ToDictionary(o => o.Key, o => o.Value!.Value);
        return kept.Count == 0 ? null : JsonSerializer.Serialize(kept);
    }

    /// <summary>The refusal every enforcement point gives: which limit, and who can change it.</summary>
    public static string Refusal(string key, long limit) =>
        $"This workspace allows {limit:N0} {Get(key).Unit} ({Get(key).Title.ToLowerInvariant()}). Ask the platform to raise it.";
}

/// <summary>A tenant's effective limits: its override, else the platform default (null is unlimited).</summary>
public interface ITenantLimits
{
    Task<long?> GetAsync(Guid tenantId, string key, CancellationToken ct);
}
