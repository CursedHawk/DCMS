namespace Dcms.PluginSdk.Abstractions;

/// <summary>
/// Plugin versions (ADR 0047): plain <c>major.minor.patch</c>, compared numerically. Only a major
/// runs side by side with another; minor and patch releases replace the one before.
/// </summary>
public static class PluginVersions
{
    /// <summary>What every plugin was before it declared a version, and still is until it does.</summary>
    public const string Initial = "1.0.0";

    public static bool IsInitial(string? version) => string.IsNullOrEmpty(version) || Compare(version, Initial) == 0;

    /// <summary>The version as numbers; false for anything but <c>major.minor.patch</c> of non-negative integers.</summary>
    public static bool TryParse(string? version, out (int Major, int Minor, int Patch) parsed)
    {
        parsed = default;
        var parts = (version ?? string.Empty).Split('.');
        if (parts.Length != 3) return false;
        var numbers = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out numbers[i])) return false;
        }
        parsed = (numbers[0], numbers[1], numbers[2]);
        return true;
    }

    public static int Major(string version) => Parse(version).Major;

    /// <summary>Negative, zero or positive as <paramref name="a"/> is older than, the same as or newer than <paramref name="b"/>.</summary>
    public static int Compare(string a, string b) => Parse(a).CompareTo(Parse(b));

    private static (int Major, int Minor, int Patch) Parse(string version) =>
        TryParse(version, out var parsed) ? parsed : throw new FormatException($"'{version}' is not a plugin version (major.minor.patch).");
}
