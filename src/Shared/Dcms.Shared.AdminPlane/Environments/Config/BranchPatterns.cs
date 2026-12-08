using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// ADR 0044 GC4.3–4.5: which configuration branches a setting names. Comma-separated globs, where
/// <c>*</c> stands for any run of characters (slashes included): <c>feature/*</c>, <c>release-*</c>.
/// </summary>
public static class BranchPatterns
{
    public static bool Matches(string? patterns, string name) =>
        patterns is not null && patterns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(p => Regex.IsMatch(name, "^" + Regex.Escape(p).Replace("\\*", ".*") + "$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));

    /// <summary>
    /// A plain branch name, never git revision syntax: no <c>..</c>, <c>~ ^ : ? * [ \</c>, <c>@{</c>,
    /// spaces or control characters, no leading <c>-</c> or <c>/</c>, no trailing <c>/ .</c> or <c>.lock</c>.
    /// </summary>
    public static bool IsBranchName(string name) =>
        name.Length is > 0 and <= 200 && !name.StartsWith('-') && !name.StartsWith('/') && !name.EndsWith('/') && !name.EndsWith('.')
        && !name.EndsWith(".lock", StringComparison.Ordinal) && !name.Contains("..", StringComparison.Ordinal)
        && !name.Contains("@{", StringComparison.Ordinal) && !name.Contains("//", StringComparison.Ordinal)
        && name.All(c => c > ' ' && c != 127 && "~^:?*[\\".IndexOf(c) < 0);

    /// <summary>A branch's stable id where a deployment records where it came from (a branch is no environment row).</summary>
    public static Guid IdOf(string branch) => new(SHA256.HashData(Encoding.UTF8.GetBytes("config-branch:" + branch))[..16]);
}
