using System.Text.RegularExpressions;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// A publisher's prefix (ADR 0045 S5): the start of every key a solution of its adds, for the kinds
/// whose keys are addresses or names others see. Two publishers' solutions then never claim the
/// same one. Dynamic Apps tables and fields are named inside their app, so they carry none.
/// </summary>
public static partial class SolutionPrefix
{
    [GeneratedRegex("^[a-z][a-z0-9]{1,7}$")]
    private static partial Regex Rule();

    public static bool IsPrefix(string prefix) => Rule().IsMatch(prefix);

    /// <summary>The part of a key the prefix starts; null for a kind it does not apply to.</summary>
    public static string? Named(string kind, string key) => kind switch
    {
        "plugins" or "roles" or "api-connections" => key,
        "user-auth" when key.StartsWith("role:", StringComparison.Ordinal) => key["role:".Length..],
        _ => null,
    };

    /// <summary>Whether a key starts <c>{prefix}-</c> or <c>{prefix}_</c>, or needs no prefix.</summary>
    public static bool Carries(string prefix, string kind, string key) =>
        prefix.Length == 0 || Named(kind, key) is not { } name
        || name.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) || name.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name a key would carry the prefix as: a site users' role key takes no dash, so <c>_</c> there.</summary>
    public static string Suggest(string prefix, string kind, string key) =>
        $"{prefix}{(kind == "user-auth" ? "_" : "-")}{Named(kind, key) ?? key}";
}
