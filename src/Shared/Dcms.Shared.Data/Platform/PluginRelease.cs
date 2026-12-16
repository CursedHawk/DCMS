namespace Dcms.Shared.Data.Platform;

/// <summary>
/// One released plugin version (ADR 0047): the package a service loads when an app is pinned to a
/// version it does not run itself. Written once, by the admin-api that first runs the version;
/// a later build of the same version never replaces it, so every service loads the same bytes.
/// </summary>
public sealed class PluginRelease
{
    public string PluginId { get; set; } = string.Empty;

    /// <summary>major.minor.patch.</summary>
    public string Version { get; set; } = string.Empty;

    public int Major { get; set; }

    public int Minor { get; set; }

    public int Patch { get; set; }

    /// <summary>builtin (compiled into the services) or installed (an operator's plugins folder).</summary>
    public string Source { get; set; } = "builtin";

    /// <summary>Hex SHA-256 of the package; checked on every load.</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>The package's key in the <c>dcms-plugins</c> bucket.</summary>
    public string ObjectKey { get; set; } = string.Empty;

    public long Size { get; set; }

    public DateTimeOffset PublishedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>A new major's promise: how many days the major before it stays supported.</summary>
    public int PreviousSupportDays { get; set; }

    /// <summary>When this version stops being supported: set once a newer major is released; null while it is the newest.</summary>
    public DateTimeOffset? SupportEndsAt { get; set; }

    /// <summary>An operator's end date, which wins over <see cref="SupportEndsAt"/>.</summary>
    public DateTimeOffset? SupportEndsOverride { get; set; }

    public string? OverriddenBy { get; set; }

    public DateTimeOffset? OverriddenAt { get; set; }

    /// <summary>The end that applies: the operator's, else the release's.</summary>
    public DateTimeOffset? SupportEnds => SupportEndsOverride ?? SupportEndsAt;
}
