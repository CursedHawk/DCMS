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
/// everywhere): the admin plane revokes their desktop agents' tokens too, which identity cannot see.
/// </summary>
public sealed record UserSessionsRevoked(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid UserId) : IDcmsEvent
{
    public int Version => 1;
}
