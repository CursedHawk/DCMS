using System.Text.Json.Nodes;
using Semver;

namespace Dcms.Shared.Storage.Packages;

/// <summary>
/// What npm would install, from the registry's metadata alone: no sandbox, no download. Each range
/// takes its highest matching version (the latest tag first, as npm does); a package goes at the top
/// of node_modules unless a different version is there already, then under the package that needs it.
/// Peer and optional dependencies are left out.
/// </summary>
public static class NpmTree
{
    private const int MaxDependenciesEach = 200;

    /// <summary>The lockfile entries (version, resolved, integrity, dependencies) by install path.</summary>
    public static async Task<SortedDictionary<string, JsonObject>> TreeAsync(this NpmRegistry npm, IReadOnlyDictionary<string, string> dependencies, CancellationToken ct)
    {
        var packages = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        var queue = new Queue<(string Parent, string Name, string Range)>(dependencies.Select(d => ("", d.Key, d.Value)));
        var metadata = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        while (queue.TryDequeue(out var want))
        {
            if (!metadata.TryGetValue(want.Name, out var meta))
            {
                meta = metadata[want.Name] = await npm.MetadataAsync(want.Name, ct);
            }
            // Already reachable from where it is needed, at a version that fits: nothing to add.
            if (Visible(packages, want.Parent, want.Name) is { } seen && Satisfies(want.Range, seen["version"]!.GetValue<string>())) continue;

            var version = Pick(meta, want.Range)
                          ?? throw new PackageException($"No published version of {want.Name} matches {want.Range}.");
            var top = $"node_modules/{want.Name}";
            var path = !packages.ContainsKey(top) ? top : $"{(want.Parent.Length == 0 ? "" : want.Parent + "/")}node_modules/{want.Name}";
            if (packages.ContainsKey(path)) continue;
            var info = meta["versions"]![version]!.AsObject();
            var entry = new JsonObject
            {
                ["version"] = version,
                ["resolved"] = info["dist"]?["tarball"]?.GetValue<string>(),
                ["integrity"] = info["dist"]?["integrity"]?.GetValue<string>(),
            };
            if (info["dependencies"] is JsonObject deps && deps.Count > 0)
            {
                if (deps.Count > MaxDependenciesEach) throw new PackageException($"{want.Name} {version} lists more than {MaxDependenciesEach} dependencies.");
                entry["dependencies"] = deps.DeepClone();
                foreach (var (dep, depRange) in deps)
                {
                    queue.Enqueue((path, dep, depRange?.GetValue<string>() ?? "*"));
                }
            }
            packages[path] = entry;
            if (packages.Count > NpmLock.MaxPackages)
            {
                throw new PackageException($"These packages need more than {NpmLock.MaxPackages} packages in all.");
            }
        }
        return packages;
    }

    /// <summary>
    /// <see cref="NpmLock.Browser"/> for a site without a lockfile of npm's: what its package.json
    /// would install, the declared packages first. Those npm could not take from the registry are left out.
    /// </summary>
    public static async Task<List<LockedPackage>> BrowserAsync(this NpmRegistry npm, IReadOnlyDictionary<string, string> files, IReadOnlySet<string> except, CancellationToken ct)
    {
        if (NpmLock.Parse(files.GetValueOrDefault(NpmLock.Manifest) ?? "") is not JsonObject manifest) return [];
        var declared = NpmLock.Dependencies(manifest["dependencies"])
            .Concat(NpmLock.Dependencies(manifest["devDependencies"]).Where(d => d.Key.StartsWith("@types/", StringComparison.Ordinal)))
            .Where(d => !except.Contains(d.Key) && NpmRegistry.IsName(d.Key) && NpmRegistry.IsSpec(d.Value))
            .DistinctBy(d => d.Key)
            .ToDictionary(StringComparer.Ordinal);
        return (await npm.TreeAsync(declared, ct))
            .Select(e => NpmLock.Package(e.Key, e.Value))
            .Where(NpmLock.IsFromRegistry)
            .OrderByDescending(p => p.Path == $"node_modules/{p.Name}" && declared.ContainsKey(p.Name))
            .ToList();
    }

    /// <summary>What a package at <paramref name="from"/> would get for <paramref name="name"/>: the nearest node_modules up the tree.</summary>
    private static JsonObject? Visible(SortedDictionary<string, JsonObject> packages, string from, string name)
    {
        for (var at = from; ; )
        {
            if (packages.TryGetValue($"{(at.Length == 0 ? "" : at + "/")}node_modules/{name}", out var found)) return found;
            if (at.Length == 0) return null;
            var cut = at.LastIndexOf("/node_modules/", StringComparison.Ordinal);
            at = cut < 0 ? "" : at[..cut];
        }
    }

    private static bool Satisfies(string range, string version) =>
        SemVersion.TryParse(version, SemVersionStyles.Strict, out var v) && Range(range).Contains(v);

    private static SemVersionRange Range(string range)
    {
        try
        {
            return SemVersionRange.ParseNpm(range);
        }
        catch (FormatException)
        {
            throw new PackageException($"'{range}' is not a version range npm understands (and git, file and URL dependencies cannot be installed).");
        }
    }

    private static string? Pick(JsonObject meta, string range)
    {
        if (meta["dist-tags"]?[range]?.GetValue<string>() is { } tagged) return tagged;
        var allowed = Range(range);
        if (meta["dist-tags"]?["latest"]?.GetValue<string>() is { } latest && Satisfies(range, latest)) return latest;
        return (meta["versions"] as JsonObject ?? [])
            .Select(v => SemVersion.TryParse(v.Key, SemVersionStyles.Strict, out var parsed) ? parsed : null)
            .Where(v => v is not null && allowed.Contains(v))
            .OrderByDescending(v => v!, SemVersion.PrecedenceComparer)
            .FirstOrDefault()?.ToString();
    }
}
