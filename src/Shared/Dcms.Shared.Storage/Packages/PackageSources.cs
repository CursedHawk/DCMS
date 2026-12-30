using System.Text;
using System.Text.Json.Nodes;

namespace Dcms.Shared.Storage.Packages;

/// <param name="Entry">The file an import of the package runs; null when it has no code.</param>
/// <param name="Files">Its readable files, by path in the package.</param>
/// <param name="Text">The asked file's; null when none was asked for.</param>
public sealed record PackageSource(string Name, string Version, string? Entry, IReadOnlyList<string> Files, string? Text);

/// <summary>A published npm package's own files, for reading in an editor (ADR 0051). Nothing is extracted or run.</summary>
public sealed class PackageSources(NpmRegistry npm, PackageStore store)
{
    public const int MaxTextBytes = 2 * 1024 * 1024;
    private const int MaxListed = 50_000;

    private static readonly HashSet<string> Readable = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".js", ".mjs", ".cjs", ".jsx", ".ts", ".mts", ".cts", ".tsx", ".json", ".css", ".scss", ".less", ".md", ".html", ".txt", ".vue", ".svelte",
    };

    // `types` is a declaration, and `require` what an import only gets when there is nothing else.
    private static readonly string[] Conditions = ["import", "module", "browser", "default", "require"];

    public async Task<PackageSource> ReadAsync(string name, string version, string? file, CancellationToken ct)
    {
        if (!NpmRegistry.IsSpec(version)) throw new PackageException($"'{version}' is not a version or tag.");
        var manifest = await npm.ManifestAsync(name, version, ct) ?? throw new PackageException($"There is no npm package {name}@{version}.");
        var package = new LockedPackage("", name, Text(manifest["version"]) ?? version, Text(manifest["dist"]?["tarball"]) ?? "", Text(manifest["dist"]?["integrity"]) ?? "");
        if (!NpmLock.IsFromRegistry(package)) throw new PackageException($"npm has no checkable archive of {name}@{version}.");

        var files = new List<string>();
        string? text = null;
        await foreach (var (path, entry) in PackageStore.EntriesAsync(await store.GetAsync(package.Resolved, package.Integrity, ct), ct))
        {
            if (!Readable.Contains(Path.GetExtension(path))) continue;
            files.Add(path);
            if (path != file) continue;
            if (entry.Length > MaxTextBytes) throw new PackageException($"{file} is larger than {MaxTextBytes / (1024 * 1024)} MB, too long to show here.");
            using var reader = new StreamReader(entry.DataStream ?? Stream.Null, Encoding.UTF8, leaveOpen: true);
            text = await reader.ReadToEndAsync(ct);
        }
        if (file is not null && (text is null || text.Contains('\0', StringComparison.Ordinal)))
        {
            throw new PackageException($"{name}@{package.Version} has no readable file {file}.");
        }
        files.Sort(StringComparer.Ordinal);
        return new PackageSource(name, package.Version, EntryOf(manifest, files.ToHashSet(StringComparer.Ordinal)), files.Take(MaxListed).ToList(), text);
    }

    private static string? EntryOf(JsonObject manifest, HashSet<string> files)
    {
        var exports = manifest["exports"];
        foreach (var named in new[] { InExports(exports is JsonObject o && o.ContainsKey(".") ? o["."] : exports, 0), Text(manifest["module"]), Text(manifest["main"]), "index.js" })
        {
            if (named is null) continue;
            var path = named.StartsWith("./", StringComparison.Ordinal) ? named[2..] : named;
            if (new[] { path, $"{path}.js", $"{path.TrimEnd('/')}/index.js" }.FirstOrDefault(files.Contains) is { } found) return found;
        }
        return null;
    }

    private static string? InExports(JsonNode? node, int depth) => node switch
    {
        JsonObject conditions when depth <= 5 => Conditions.Select(c => InExports(conditions[c], depth + 1)).FirstOrDefault(p => p is not null),
        JsonArray { Count: > 0 } choices when depth <= 5 => InExports(choices[0], depth + 1),
        _ => Text(node),
    };

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
}
