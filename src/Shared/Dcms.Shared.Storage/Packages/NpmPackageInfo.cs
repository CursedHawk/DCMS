using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dcms.Shared.Storage.Packages;

/// <param name="Files">Declaration files in <paramref name="Package"/>; ask for another with <c>file</c>.</param>
public sealed record Declarations(string Package, string? File, string? Text, IReadOnlyList<string> Files);

/// <param name="Published">Known for the latest version only.</param>
public sealed record PackageInfo(
    string Name, string Version, string? Description, string? License, string? Deprecated, long? Weekly, DateTimeOffset? Published,
    long? UnpackedBytes, IReadOnlyDictionary<string, string> Peers, IReadOnlyList<PackageAdvisory>? Advisories, Declarations? Types, DeclaredBy? DeclaredBy);

/// <summary>The archive a package's declarations are in, its own or its <c>@types</c>, and where they start.</summary>
public sealed record DeclaredBy(LockedPackage Package, string? Entry);

/// <summary>What a person or an agent weighs before adding an npm package, for a site or a Functions app.</summary>
public static class NpmPackageInfo
{
    private const int MaxDeclarationChars = 40_000;

    public static async Task<PackageInfo> InfoAsync(
        this NpmRegistry npm, string name, string? version, string? file, bool read, NpmAdvisories advisories, PackageStore store, CancellationToken ct)
    {
        if (version is not null && !NpmRegistry.IsSpec(version)) throw new PackageException($"'{version}' is not a version or tag.");
        var manifest = await npm.ManifestAsync(name, version ?? "latest", ct)
                       ?? throw new PackageException($"There is no npm package {name}{(version is null ? "" : $"@{version}")}.");
        var exact = Text(manifest, "version") ?? "";
        var listed = (await npm.SearchAsync(name, ct)).FirstOrDefault(p => p.Name == name);
        var typed = EntryOf(manifest) is not null ? manifest : await npm.ManifestAsync(TypesPackage(name), "latest", ct);
        var declaredBy = typed is null ? null : DeclaredIn(typed);
        return new PackageInfo(
            name, exact, Text(manifest, "description"), Text(manifest, "license"), Text(manifest, "deprecated"),
            listed?.Weekly, listed?.Version == exact ? listed.Published : null,
            manifest["dist"]?["unpackedSize"] is JsonValue size && size.TryGetValue<long>(out var bytes) ? bytes : null,
            (manifest["peerDependencies"] as JsonObject ?? []).Where(p => p.Value?.GetValueKind() == JsonValueKind.String)
                .ToDictionary(p => p.Key, p => (string)p.Value!, StringComparer.Ordinal),
            await advisories.CheckAsync([new LockedVersion(name, exact)], ct),
            declaredBy is null || !read ? null : await DeclarationsAsync(declaredBy, file, store, ct), declaredBy);
    }

    private static DeclaredBy? DeclaredIn(JsonObject manifest)
    {
        var name = Text(manifest, "name") ?? "";
        var dist = manifest["dist"] as JsonObject ?? [];
        var package = new LockedPackage($"node_modules/{name}", name, Text(manifest, "version") ?? "", Text(dist, "tarball") ?? "", Text(dist, "integrity") ?? "");
        return NpmLock.IsFromRegistry(package) ? new DeclaredBy(package, EntryOf(manifest)) : null;
    }

    private static async Task<Declarations?> DeclarationsAsync(DeclaredBy declared, string? file, PackageStore store, CancellationToken ct)
    {
        var name = declared.Package.Name;
        var files = await store.DeclarationsAsync(declared.Package, ct) ?? [];
        var chosen = (file ?? declared.Entry ?? "index.d.ts").TrimStart('.', '/');
        var path = new[] { chosen, $"{chosen}.d.ts", $"{chosen}/index.d.ts" }.FirstOrDefault(files.ContainsKey);
        if (path is null && file is not null) throw new PackageException($"{name} has no declaration file {file}.");
        var text = path is null ? null : files[path];
        return new Declarations(name, path,
            text?.Length > MaxDeclarationChars ? text[..MaxDeclarationChars] + "\n// … cut here: it is longer." : text,
            files.Keys.Order(StringComparer.Ordinal).Take(200).ToList());
    }

    /// <summary>Where a package's own declarations start; null when it ships none.</summary>
    public static string? EntryOf(JsonObject manifest) =>
        Text(manifest, "types") ?? Text(manifest, "typings")
        ?? InExports(manifest["exports"] is JsonObject exports && exports.ContainsKey(".") ? exports["."] : manifest["exports"], 0)
        ?? (Text(manifest, "name")?.StartsWith("@types/", StringComparison.Ordinal) == true ? "index.d.ts" : null);

    private static string? InExports(JsonNode? node, int depth)
    {
        if (node is not JsonObject conditions || depth > 5) return null;
        if (conditions["types"] is { } types) return types is JsonValue value && value.TryGetValue<string>(out var path) ? path : InExports(types, depth + 1) ?? FirstPath(types);
        return conditions.Select(c => InExports(c.Value, depth + 1)).FirstOrDefault(p => p is not null);
    }

    private static string? FirstPath(JsonNode node) =>
        (node as JsonObject)?.Select(c => c.Value is JsonValue v && v.TryGetValue<string>(out var path) ? path : null).FirstOrDefault(p => p is not null);

    /// <summary>Where DefinitelyTyped publishes a package's types: <c>@scope/name</c> is <c>@types/scope__name</c>.</summary>
    public static string TypesPackage(string name) =>
        "@types/" + (name.StartsWith('@') ? name[1..].Replace("/", "__", StringComparison.Ordinal) : name);

    public static string? Text(JsonObject node, string property) =>
        node[property] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
}
