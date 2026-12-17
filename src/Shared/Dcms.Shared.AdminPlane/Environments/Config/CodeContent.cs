namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// What a code commit holds, by its git tree: one environment's copy of another's code is a new
/// commit with the same files, and a review must not tell the two apart (ADR 0044/0045).
/// </summary>
public static class CodeContent
{
    /// <summary>The tree of <paramref name="commit"/> in the first of <paramref name="repos"/> that has it; null when none does.</summary>
    public static async Task<string?> TreeAsync(ConfigRepository repository, IEnumerable<string> repos, string commit, CancellationToken ct)
    {
        if (!repository.Enabled || commit.Length is < 7 or > 64 || !commit.All(Uri.IsHexDigit)) return null;
        foreach (var repo in repos.Distinct(StringComparer.Ordinal))
        {
            await using var clone = repository.Open(repo);
            try
            {
                if (await clone.TreeAsync(commit, ct) is { } tree) return tree;
            }
            catch (InvalidOperationException)
            {
                // A repository that is gone (or unreadable) holds nothing to compare: the caller compares ids.
            }
        }
        return null;
    }
}
