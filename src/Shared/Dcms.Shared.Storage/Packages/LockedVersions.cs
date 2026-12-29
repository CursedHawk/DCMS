using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dcms.Shared.Storage.Packages;

/// <param name="Dev">Only the build uses it: no visitor receives it. Known from npm's lockfile only.</param>
public readonly record struct LockedVersion(string Name, string Version, bool Dev = false);

/// <summary>
/// The names and versions a site's lockfile installs, whichever package manager wrote it, for the
/// advisory check. It reads no more of a format than that, and nothing it misses is trusted for it:
/// where installs may reach is the network's to decide (ADR 0051).
/// </summary>
public static partial class LockedVersions
{
    public const string Pnpm = "pnpm-lock.yaml";
    public const string Yarn = "yarn.lock";

    // `  '@scope/name@1.2.3':`, `  name@1.2.3(peer@1):`, and v6's leading slash.
    [GeneratedRegex(@"^  '?/?((?:@[^/@\s]+/)?[^/@\s'(:]+)@(\d[^:'()\s]*)", RegexOptions.Multiline)]
    private static partial Regex PnpmEntry();

    [GeneratedRegex(@"^""?((?:@[^/@\s""]+/)?[^/@\s"",:]+)@[^\n]*:\s*$")]
    private static partial Regex YarnHeader();

    [GeneratedRegex(@"^  version:? ""?([^""\s]+)""?\s*$")]
    private static partial Regex YarnVersion();

    // The archive itself says what is installed, whatever name an alias gives it.
    [GeneratedRegex(@"/((?:@[^/\s""]+?(?:/|%2f))?[^/@\s""]+)/-/[^/\s""]+\.tgz", RegexOptions.IgnoreCase)]
    private static partial Regex Archive();

    // Yarn 2 and later: `resolution: "real@npm:1.2.3"`.
    [GeneratedRegex(@"^  resolution: ""?((?:@[^/@\s""]+/)?[^/@\s""]+)@")]
    private static partial Regex YarnResolution();

    /// <summary>In the order the build picks its package manager. <paramref name="read"/> gives a file's text, or null.</summary>
    public static IReadOnlyList<LockedVersion> Read(Func<string, string?> read)
    {
        if (read(Pnpm) is { } pnpm) return PnpmEntry().Matches(pnpm).Select(m => new LockedVersion(m.Groups[1].Value, m.Groups[2].Value)).Distinct().ToList();
        if (read(Yarn) is { } yarn) return FromYarn(yarn);
        return read(NpmLock.Lockfile) is { } npm ? FromNpm(npm) : [];
    }

    private static List<LockedVersion> FromYarn(string text)
    {
        var found = new List<LockedVersion>();
        string? name = null, version = null;
        foreach (var line in text.Split('\n').Append("end:"))
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                if (name is not null && version is not null) found.Add(new LockedVersion(name, version));
                (name, version) = (YarnHeader().Match(line) is { Success: true } header ? header.Groups[1].Value : null, null);
            }
            else if (YarnVersion().Match(line) is { Success: true } v) version = v.Groups[1].Value;
            else if (YarnResolution().Match(line) is { Success: true } real) name = real.Groups[1].Value;
            else if (line.StartsWith("  resolved ", StringComparison.Ordinal) && Archive().Match(line) is { Success: true } archive) name = Unescaped(archive);
        }
        return found;
    }

    private static List<LockedVersion> FromNpm(string text)
    {
        JsonObject? entries;
        try
        {
            entries = JsonNode.Parse(text)?["packages"] as JsonObject;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return [];
        }
        return (entries ?? []).Where(e => e.Key.Contains("node_modules/", StringComparison.Ordinal))
            .Select(e => (
                Name: (Archive().Match(Text(e.Value, "resolved") ?? "") is { Success: true } archive ? Unescaped(archive) : null) ?? Text(e.Value, "name") ?? e.Key[(e.Key.LastIndexOf("node_modules/", StringComparison.Ordinal) + "node_modules/".Length)..],
                Version: Text(e.Value, "version"),
                Dev: (e.Value as JsonObject)?.ContainsKey("dev") == true))
            .Where(p => p.Version is not null).Select(p => new LockedVersion(p.Name, p.Version!, p.Dev)).Distinct().ToList();
    }

    private static string Unescaped(Match archive) => Uri.UnescapeDataString(archive.Groups[1].Value);

    private static string? Text(JsonNode? entry, string property) =>
        entry is JsonObject o && o[property] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
}
