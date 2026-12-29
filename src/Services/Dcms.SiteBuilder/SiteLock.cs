using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dcms.Shared.Contracts.Sites;
using Dcms.Shared.Storage.Packages;

namespace Dcms.SiteBuilder;

/// <summary>
/// The manifest and lockfile around npm's own resolving (ADR 0051): what to hand it so that one
/// <c>npm install --package-lock-only</c> makes every change at once, and the exact versions it
/// chose written back.
/// </summary>
public static partial class SiteLock
{
    private static readonly string[] Sections = ["dependencies", "devDependencies"];
    private static readonly JsonSerializerOptions Written = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The two files with each change asked for: npm resolves what the lock no longer answers.</summary>
    public static PackageLockResult Prepare(PackageLockRequest request)
    {
        var manifest = Parse(request.Manifest) ?? throw new PackageException("package.json is not a JSON object.");
        var lockfile = request.Lockfile is null ? null : Parse(request.Lockfile);
        foreach (var change in request.Changes)
        {
            if (!NpmRegistry.IsName(change.Name)) throw new PackageException($"'{change.Name}' is not an npm package name.");
            if (change.Version is not null && !NpmRegistry.IsSpec(change.Version))
            {
                throw new PackageException($"'{change.Version}' is not a version, range or tag: only published npm packages can be installed.");
            }
            var section = Sections.FirstOrDefault(s => (manifest[s] as JsonObject)?.ContainsKey(change.Name) == true)
                          ?? (change.Dev ? "devDependencies" : "dependencies");
            if (change.Remove)
            {
                foreach (var s in Sections) (manifest[s] as JsonObject)?.Remove(change.Name);
                continue;
            }
            if (manifest[section] is not JsonObject dependencies) manifest[section] = dependencies = [];
            dependencies[change.Name] = change.Version?.Trim() ?? "latest";
            // npm keeps a locked version that fits, and any version fits a tag: forget it to choose anew.
            (lockfile?["packages"] as JsonObject)?.Remove($"node_modules/{change.Name}");
        }
        foreach (var s in Sections)
        {
            if (manifest[s] is JsonObject dependencies)
            {
                manifest[s] = new JsonObject(dependencies.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => KeyValuePair.Create(d.Key, d.Value?.DeepClone())));
            }
        }
        return new PackageLockResult(request.Changes.Count == 0 ? request.Manifest : Text(manifest), lockfile is null ? "" : Text(lockfile));
    }

    /// <summary>Whether a lockfile lists its packages the way that is checked; version 1 and unreadable ones do not.</summary>
    public static bool IsCurrent(string lockfile) => Parse(lockfile)?["packages"] is JsonObject;

    /// <summary>npm's answer with each added or updated package pinned to the version it chose, in both files.</summary>
    public static PackageLockResult Pin(PackageLockResult resolved, IReadOnlyList<PackageChange> changes)
    {
        var added = changes.Where(c => !c.Remove).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        if (added.Count == 0) return resolved;
        var manifest = Parse(resolved.Manifest)!;
        var lockfile = Parse(resolved.Lockfile) ?? throw new PackageException("npm wrote no readable lockfile.");
        var packages = lockfile["packages"] as JsonObject ?? throw new PackageException("npm wrote a lockfile without packages.");
        foreach (var section in Sections)
        {
            foreach (var name in added)
            {
                if ((manifest[section] as JsonObject)?.ContainsKey(name) != true) continue;
                var version = (string?)packages[$"node_modules/{name}"]?["version"] ?? throw new PackageException($"npm did not lock {name}.");
                manifest[section]![name] = version;
                if (packages[""]?[section] is JsonObject root) root[name] = version;
            }
        }
        return new PackageLockResult(Text(manifest), Text(lockfile));
    }

    /// <summary>What npm said was wrong, without its codes, log paths and advice about flags nobody here can pass.</summary>
    public static string Problem(string output)
    {
        var lines = NpmError().Matches(output).Select(m => m.Groups[1].Value.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("code ", StringComparison.Ordinal) && !l.Contains("/_logs/", StringComparison.Ordinal)
                        && !l.StartsWith("A complete log", StringComparison.Ordinal) && !l.StartsWith("For a full report", StringComparison.Ordinal)
                        && !l.StartsWith("Fix the upstream", StringComparison.Ordinal) && !l.StartsWith("Note that you can also", StringComparison.Ordinal))
            .Distinct().ToList();
        var text = lines.Count > 0 ? string.Join("\n", lines) : output.Trim();
        if (output.Contains("ETARGET", StringComparison.Ordinal)) text += "\nA version must have been published for three days before it can be chosen.";
        return text.Length <= 1200 ? text : text[..1200] + "…";
    }

    [GeneratedRegex(@"^npm (?:error|ERR!)[ \t]*(.*)$", RegexOptions.Multiline)]
    private static partial Regex NpmError();

    private static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Text(JsonObject json) => json.ToJsonString(Written) + "\n";
}
