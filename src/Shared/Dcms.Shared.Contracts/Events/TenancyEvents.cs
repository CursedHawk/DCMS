namespace Dcms.Shared.Contracts.Events;

public sealed record TenantCreated(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid TenantId,
    string Slug,
    string Name) : ITenantEvent
{
    public int Version => 1;
}

public sealed record TenantDomainVerified(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid TenantId,
    Guid DomainId,
    string Hostname) : ITenantEvent
{
    public int Version => 1;
}

public sealed record PluginInstanceChanged(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid TenantId,
    Guid InstanceId,
    string PluginId,
    PluginInstanceChangeKind Kind) : ITenantEvent
{
    public int Version => 1;
}

public enum PluginInstanceChangeKind
{
    Created,
    Updated,
    Enabled,
    Disabled,
    Deleted,
}

/// <summary>
/// A tenant was suspended or resumed. Carries the slug as well as the id because site-host
/// keys its domain cache on neither — it needs the slug to log intelligibly, and an event a
/// consumer has to make a second call to understand is an event that will be misused.
/// </summary>
public sealed record TenantStatusChanged(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid TenantId,
    string Slug,
    bool Suspended) : ITenantEvent
{
    public int Version => 1;
}

/// <summary>Platform settings changed (ADR 0043); the keys are a hint, every reader reloads them all.</summary>
public sealed record PlatformSettingsChanged(
    Guid EventId,
    DateTimeOffset OccurredAt,
    string[] Keys) : IDcmsEvent
{
    public int Version => 1;
}

public sealed record MembershipChanged(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid TenantId,
    Guid UserId) : ITenantEvent
{
    public int Version => 1;
}

/// <summary>
/// Identity ended every session of a platform user (lock, password reset or change, sign-out
/// everywhere) at <paramref name="RevokedAt"/>: the admin plane revokes their desktop agents' tokens
/// too, which identity cannot see. Announced twice (at once, and once every access token issued
/// before it has expired), so handling must be idempotent.
/// </summary>
public sealed record UserSessionsRevoked(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid UserId,
    DateTimeOffset RevokedAt = default) : IDcmsEvent
{
    public int Version => 1;

    /// <summary>
    /// When every access token issued before a revocation is surely refused: the platform's longest
    /// lifetime (auth.accessTokenMinutes, 60), plus JwtBearer's default clock skew (5), plus slack.
    /// Identity announces again after it; an agent token with no recorded issue time counts as old until then.
    /// </summary>
    public static readonly TimeSpan OldTokensOutlive = TimeSpan.FromMinutes(70);
}
