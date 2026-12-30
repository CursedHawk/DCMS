using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Contracts.Sites;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Security;
using Dcms.Shared.Storage.Packages;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Sites;

/// <summary>
/// npm packages for the sites that are code (ADR 0051). Nothing here writes to a site: a change
/// answers the manifest and lockfile for the caller's own draft, as the Functions IDE does it.
/// </summary>
public static class SitePackageEndpoints
{
    public const string BuilderClient = "site-builder";
    private const int MaxDeclarationChars = 40_000;
    private static readonly TimeSpan MaxTypesTime = TimeSpan.FromSeconds(60);

    // What the page itself is mounted with, and what Mode D's vendored runtime imports.
    private static readonly string[] React = ["react", "react-dom"];
    private static readonly string[] Runtime = [.. React, "react-router", "zod", "dompurify"];

    // The editor has these already, or they describe Node, where a site's code never runs.
    private static readonly HashSet<string> NotDeclared = new(StringComparer.Ordinal)
    {
        "react", "react-dom", "scheduler", "csstype", "@types/react", "@types/react-dom", "@types/node",
    };

    /// <param name="Files">The draft's package.json, and whichever lockfile it has.</param>
    public sealed record ChangeRequest(Dictionary<string, string> Files, IReadOnlyList<PackageChange> Changes);

    public sealed record DraftFiles(Dictionary<string, string> Files);

    /// <param name="Advisories">Null when npm's advisories could not be read.</param>
    public sealed record ChangeResult(Dictionary<string, string> Files, IReadOnlyList<PackageAdvisory>? Advisories);

    /// <param name="Files">Declaration files in <paramref name="Package"/>; ask for another with <c>file</c>.</param>
    public sealed record Declarations(string Package, string? File, string? Text, IReadOnlyList<string> Files);

    /// <param name="Published">Known for the latest version only.</param>
    public sealed record PackageInfo(
        string Name, string Version, string? Description, string? License, string? Deprecated, long? Weekly, DateTimeOffset? Published,
        long? UnpackedBytes, IReadOnlyDictionary<string, string> Peers, IReadOnlyList<PackageAdvisory>? Advisories, Declarations? Types);

    public static IEndpointRouteBuilder MapSitePackageEndpoints(this IEndpointRouteBuilder app)
    {
        var packages = app.MapGroup("/api/admin/sites/{id:guid}/packages");

        packages.MapGet("/search", (Guid id, string q, SitesDbContext db, NpmRegistry npm, CancellationToken ct) =>
                RunAsync(id, db, async _ => Results.Ok(await npm.SearchAsync(q, ct)), ct))
            .RequirePermission(PlatformPermissions.SiteEdit)
            .Cli("sites.search-packages", "Searches npm for packages a React site could use: version, weekly downloads, publish date.", CliRisk.Read, externalText: true);

        packages.MapGet("/info", (Guid id, string name, string? version, string? file, SitesDbContext db,
                    NpmRegistry npm, NpmAdvisories advisories, PackageStore store, CancellationToken ct) =>
                RunAsync(id, db, async _ => Results.Ok(await InfoAsync(name, version, file, npm, advisories, store, ct)), ct))
            .RequirePermission(PlatformPermissions.SiteEdit)
            .Cli("sites.package-info", "One npm package: licence, peers, deprecation, security advisories and its type declarations (file= reads another of them).", CliRisk.Read, externalText: true);

        packages.MapGet("/source", (Guid id, string name, string version, string? file, SitesDbContext db, PackageSources sources, CancellationToken ct) =>
                RunAsync(id, db, async _ => Results.Ok(await sources.ReadAsync(name, version, file, ct)), ct))
            .RequirePermission(PlatformPermissions.SiteEdit)
            .Cli("sites.package-source", "A published npm package's own files: their names, the one an import runs, and with file= that file's text.", CliRisk.Read, externalText: true);

        packages.MapPost("/types", (Guid id, DraftFiles body, SitesDbContext db, NpmRegistry npm, PackageStore store, CancellationToken ct) =>
                RunAsync(id, db, async _ =>
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(MaxTypesTime);
                    // A new site has no lockfile until somebody changes its packages.
                    var installed = body.Files.ContainsKey(NpmLock.Lockfile)
                        ? NpmLock.Browser(body.Files)
                        : await npm.BrowserAsync(body.Files, NotDeclared, deadline.Token);
                    var wanted = installed.Where(p => !NotDeclared.Contains(p.Name)).Take(NpmLock.MaxPackages).ToList();
                    var (files, missing) = await store.TypesAsync(wanted, deadline.Token);
                    return Results.Ok(new { files, missing });
                }, ct))
            .RequirePermission(PlatformPermissions.SiteEdit)
            .AuditExempt("Reads the declarations of packages the caller's own draft names; changes nothing.")
            .Cli("sites.package-types", "The npm packages' type declarations, for an editor: the locked versions, or without package-lock.json those npm would pick.", CliRisk.Read, externalText: true);

        packages.MapPost("/advisories", (Guid id, DraftFiles body, SitesDbContext db, NpmAdvisories advisories, CancellationToken ct) =>
                RunAsync(id, db, async _ => Results.Ok(new { advisories = await advisories.CheckAsync(LockedVersions.Read(body.Files.GetValueOrDefault), ct) }), ct))
            .RequirePermission(PlatformPermissions.SiteEdit)
            .AuditExempt("Reads what is published about packages the caller's own lock names; changes nothing.")
            .Cli("sites.package-advisories", "npm's security advisories for the packages a draft's lockfile installs; null when npm did not answer.", CliRisk.Read, externalText: true);

        packages.MapPost("/", (Guid id, ChangeRequest body, SitesDbContext db, NpmRegistry npm, NpmAdvisories advisories,
                    IHttpClientFactory http, CancellationToken ct) =>
                RunAsync(id, db, async mode => Results.Ok(await ChangeAsync(mode, body, npm, advisories, http, ct)), ct))
            .RequirePermission(PlatformPermissions.SiteEdit)
            .WithAudit(AuditActions.SitePackagesChanged, "site")
            .Cli("sites.change-packages", "Adds, updates or removes npm packages: answers the package.json and package-lock.json to write into your draft.", CliRisk.Read);

        return app;
    }

    private static async Task<IResult> RunAsync(Guid id, SitesDbContext db, Func<SiteRenderMode, Task<IResult>> handler, CancellationToken ct)
    {
        var mode = await db.Sites.AsNoTracking().Where(s => s.Id == id).Select(s => (SiteRenderMode?)s.RenderMode).FirstOrDefaultAsync(ct);
        if (mode is null) return Results.NotFound();
        if (mode is not (SiteRenderMode.ReactApp or SiteRenderMode.ReactBuilder))
        {
            return Results.BadRequest(new { error = "Only React sites use npm packages." });
        }
        try
        {
            return await handler(mode.Value);
        }
        catch (PackageException e)
        {
            return Results.BadRequest(new { error = e.Message });
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Results.Json(new { error = "The npm registry or the package service did not answer. Try again in a minute." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<ChangeResult> ChangeAsync(
        SiteRenderMode mode, ChangeRequest body, NpmRegistry npm, NpmAdvisories advisories, IHttpClientFactory http, CancellationToken ct)
    {
        foreach (var other in (string[])[LockedVersions.Pnpm, LockedVersions.Yarn])
        {
            if (body.Files.ContainsKey(other))
            {
                throw new PackageException($"This site is locked by {other}, which the editor cannot write. Change its packages where that file is maintained, and push both files.");
            }
        }
        if (!body.Files.TryGetValue(NpmLock.Manifest, out var manifest)) throw new PackageException("The site has no package.json.");
        if (body.Changes is not { Count: > 0 and <= 20 }) throw new PackageException("Name between 1 and 20 packages to change.");

        var kept = mode == SiteRenderMode.ReactBuilder ? Runtime : React;
        if (body.Changes.FirstOrDefault(c => c.Remove && kept.Contains(c.Name)) is { } needed)
        {
            throw new PackageException($"{needed.Name} cannot be removed: the site does not run without it.");
        }

        var changes = new List<PackageChange>();
        foreach (var change in body.Changes)
        {
            if (!NpmRegistry.IsName(change.Name)) throw new PackageException($"'{change.Name}' is not an npm package name.");
            if (change.Version is not null && !NpmRegistry.IsSpec(change.Version))
            {
                throw new PackageException($"'{change.Version}' is not a version, range or tag: only published npm packages can be installed.");
            }
            changes.Add(change);
            var types = TypesPackage(change.Name);
            if (change.Remove)
            {
                if (Declares(manifest, types)) changes.Add(new PackageChange(types, Remove: true));
                continue;
            }
            // A range is npm's to resolve; the latest says well enough whether types ship with it.
            var published = (change.Version is null ? null : await npm.ManifestAsync(change.Name, change.Version.Trim(), ct))
                            ?? await npm.ManifestAsync(change.Name, "latest", ct)
                            ?? throw new PackageException($"There is no npm package {change.Name}.");
            if (!change.Name.StartsWith("@types/", StringComparison.Ordinal) && EntryOf(published) is null && !Declares(manifest, types)
                && body.Changes.All(c => c.Name != types)
                && await npm.ManifestAsync(types, "latest", ct) is { } found && Text(found, "deprecated") is null)
            {
                changes.Add(new PackageChange(types, Dev: true));
            }
        }

        using var response = await http.CreateClient(BuilderClient).PostAsJsonAsync(
            "packages/lock", new PackageLockRequest(manifest, body.Files.GetValueOrDefault(NpmLock.Lockfile), changes), ct);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            throw new PackageException((string?)(await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["error"] ?? "npm could not resolve these packages.");
        }
        response.EnsureSuccessStatusCode();
        var locked = await response.Content.ReadFromJsonAsync<PackageLockResult>(ct) ?? throw new PackageException("npm resolved nothing.");

        var files = new Dictionary<string, string>(StringComparer.Ordinal) { [NpmLock.Manifest] = locked.Manifest, [NpmLock.Lockfile] = locked.Lockfile };
        var known = await advisories.CheckAsync(LockedVersions.Read(files.GetValueOrDefault), ct);
        // Removing is always allowed: it is how a site gets rid of one.
        if (known?.Where(a => a.Malware).ToList() is { Count: > 0 } malware && body.Changes.Any(c => !c.Remove))
        {
            throw new PackageException(NpmAdvisories.Refusal(malware));
        }
        return new ChangeResult(files, known);
    }

    private static async Task<PackageInfo> InfoAsync(
        string name, string? version, string? file, NpmRegistry npm, NpmAdvisories advisories, PackageStore store, CancellationToken ct)
    {
        if (version is not null && !NpmRegistry.IsSpec(version)) throw new PackageException($"'{version}' is not a version or tag.");
        var manifest = await npm.ManifestAsync(name, version ?? "latest", ct)
                       ?? throw new PackageException($"There is no npm package {name}{(version is null ? "" : $"@{version}")}.");
        var exact = Text(manifest, "version") ?? "";
        var listed = (await npm.SearchAsync(name, ct)).FirstOrDefault(p => p.Name == name);
        var typed = EntryOf(manifest) is not null ? manifest : await npm.ManifestAsync(TypesPackage(name), "latest", ct);
        return new PackageInfo(
            name, exact, Text(manifest, "description"), Text(manifest, "license"), Text(manifest, "deprecated"),
            listed?.Weekly, listed?.Version == exact ? listed.Published : null,
            manifest["dist"]?["unpackedSize"] is JsonValue size && size.TryGetValue<long>(out var bytes) ? bytes : null,
            (manifest["peerDependencies"] as JsonObject ?? []).Where(p => p.Value?.GetValueKind() == JsonValueKind.String)
                .ToDictionary(p => p.Key, p => (string)p.Value!, StringComparer.Ordinal),
            await advisories.CheckAsync([new LockedVersion(name, exact)], ct),
            typed is null ? null : await DeclarationsAsync(typed, file, store, ct));
    }

    private static async Task<Declarations?> DeclarationsAsync(JsonObject manifest, string? file, PackageStore store, CancellationToken ct)
    {
        var name = Text(manifest, "name") ?? "";
        if (manifest["dist"] is not JsonObject dist || Text(dist, "tarball") is not { } tarball || Text(dist, "integrity") is not { } integrity
            || !tarball.StartsWith(NpmLock.Registry, StringComparison.Ordinal) || !Integrity.IsStrong(integrity))
        {
            return null;
        }
        const string Root = "p";
        var (all, _) = await store.TypesAsync([new LockedPackage(Root, name, Text(manifest, "version") ?? "", tarball, integrity)], ct);
        var files = all.Where(f => !f.Key.EndsWith("/package.json", StringComparison.Ordinal))
            .ToDictionary(f => f.Key[(Root.Length + 1)..], f => f.Value, StringComparer.Ordinal);
        var chosen = (file ?? EntryOf(manifest) ?? "index.d.ts").TrimStart('.', '/');
        var path = new[] { chosen, $"{chosen}.d.ts", $"{chosen}/index.d.ts" }.FirstOrDefault(files.ContainsKey);
        if (path is null && file is not null) throw new PackageException($"{name} has no declaration file {file}.");
        var text = path is null ? null : files[path];
        return new Declarations(name, path,
            text?.Length > MaxDeclarationChars ? text[..MaxDeclarationChars] + "\n// … cut here: it is longer." : text,
            files.Keys.Order(StringComparer.Ordinal).Take(200).ToList());
    }

    /// <summary>Where a package's own declarations start; null when it ships none.</summary>
    private static string? EntryOf(JsonObject manifest) =>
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

    private static bool Declares(string manifest, string name)
    {
        try
        {
            return JsonNode.Parse(manifest) is JsonObject m
                   && (m["dependencies"] is JsonObject d && d.ContainsKey(name) || m["devDependencies"] is JsonObject dev && dev.ContainsKey(name));
        }
        catch (JsonException)
        {
            throw new PackageException("package.json is not valid JSON.");
        }
    }

    private static string? Text(JsonObject node, string property) =>
        node[property] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
}
