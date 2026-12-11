using System.Text;
using System.Text.RegularExpressions;
using Dcms.PluginSdk.Abstractions;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// ADR 0044 GC4.1: a commit pushed to the configuration repository from outside is checked before
/// anything may deploy it -- every file decodes into a kind this platform has, no id twice, nothing
/// points at an item the commit lacks, and no secret written into a file -- and the outcome is posted on the commit as the
/// <see cref="ConfigRepository.CheckContext"/> status. A deployment refuses a commit the platform
/// did not make unless that status is green.
/// </summary>
public sealed partial class ConfigPushValidator(ConfigRepository repository, IEnumerable<IEnvironmentConfigKind> kinds)
{
    /// <summary>Checks <paramref name="sha"/> and posts the outcome on it; returns the problems found.</summary>
    public async Task<List<string>> ValidateAsync(string repoFullName, string sha, CancellationToken ct)
    {
        await repository.SetCheckAsync(repoFullName, sha, "pending", "Checking the configuration…", ct);
        List<string> problems;
        try
        {
            await using var git = repository.Open(repoFullName);
            problems = Problems(new ConfigTree(kinds), await git.ReadTreeAsync(sha, ct));
        }
        catch (InvalidOperationException e)
        {
            await repository.SetCheckAsync(repoFullName, sha, "error", "The commit could not be read: " + e.Message, ct);
            throw;
        }
        await repository.SetCheckAsync(repoFullName, sha, problems.Count == 0 ? "success" : "failure",
            problems.Count == 0 ? "The configuration is valid." : string.Join(" · ", problems.Take(3)) + (problems.Count > 3 ? $" (+{problems.Count - 3} more)" : ""), ct);
        return problems;
    }

    /// <summary>
    /// What is wrong with a tree: each file's decoding problems or, when it decodes, every item that
    /// points at one the tree does not hold (ADR 0045); then any secret written into a file.
    /// </summary>
    /// <remarks>A solution's tree (ADR 0045) may point at what its manifest declares it takes from elsewhere.</remarks>
    public static List<string> Problems(ConfigTree tree, IReadOnlyDictionary<string, byte[]> files)
    {
        var read = tree.Decode(files);
        var problems = read.Errors.ToList();
        if (problems.Count == 0) problems.AddRange(tree.MissingReferences(read.Items, SolutionManifest.Read(files)?.Declared));
        if (problems.Count == 0) problems.AddRange(tree.Invalid(read.Items));
        foreach (var (path, bytes) in files)
        {
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            if (Secret().Match(Encoding.UTF8.GetString(bytes)) is { Success: true } found)
            {
                // Named, never quoted: the status is public to who reads the repository.
                problems.Add($"{path}: holds what looks like a secret ({Kind(found.Value)}); use ${{{{ secrets.NAME }}}} instead");
            }
        }
        return problems;
    }

    /// <summary>
    /// What <paramref name="items"/> adds over <paramref name="parent"/> without the publisher's
    /// <paramref name="prefix"/> (ADR 0045 S5), as the key it should have been.
    /// </summary>
    public static IEnumerable<string> Unprefixed(IReadOnlyDictionary<string, Dictionary<string, EnvironmentConfigItem>> parent,
        IReadOnlyDictionary<string, Dictionary<string, EnvironmentConfigItem>> items, string prefix) =>
        items.SelectMany(k => k.Value.Keys
            .Where(key => !(parent.TryGetValue(k.Key, out var before) && before.ContainsKey(key)) && !SolutionPrefix.Carries(prefix, k.Key, key))
            .Select(key => $"{prefix}-{SolutionPrefix.Named(k.Key, key)}"));

    private static string Kind(string match) =>
        match.StartsWith("vault:", StringComparison.Ordinal) ? "an encrypted value"
        : match.StartsWith("-----", StringComparison.Ordinal) ? "a private key"
        : match.StartsWith("eyJ", StringComparison.Ordinal) ? "a token"
        : "an API key";

    // vault:v1: ciphertext, a PEM private key, a JWT, an sk-/ghp_/glpat- style key.
    [GeneratedRegex(@"vault:v\d+:|-----BEGIN [A-Z ]*PRIVATE KEY-----|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}|\b(?:sk|sk-ant|ghp|gho|glpat|xox[bpa])[-_][A-Za-z0-9_-]{16,}")]
    private static partial Regex Secret();
}
