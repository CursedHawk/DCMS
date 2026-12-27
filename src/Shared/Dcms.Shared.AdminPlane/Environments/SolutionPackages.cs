using System.IO.Compression;
using System.Text.Json;
using Dcms.AdminApi.Environments.Config;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Solution packages (ADR 0045 S4): a solution exported from an environment at a version, and
/// imported, upgraded or uninstalled elsewhere. A package is a zip of the manifest
/// (<c>solution.json</c>), the solution's history up to the exported commit (<c>config.bundle</c>)
/// and the code each site and Functions app runs (<c>code/{n}.bundle</c>, listed in the manifest's
/// <c>code</c>), and the media files its content names (<c>media/{sha256}</c>, the manifest's <c>media</c>).
///
/// <para>An import is a deployment. The package's configuration becomes one commit on a
/// <c>package/{version}</c> branch of the solution's repository, on top of what the environment
/// holds of it, and the ordinary deployment job applies that branch: review, all or nothing,
/// ownership and the merge commit work as for any other. An upgrade is the same with a higher
/// version, and its diff removes what the new version dropped. An uninstall deploys a commit holding
/// nothing. The code goes on <c>code/{kind}/{key}</c> branches of the solution's repository, where
/// a deployment looks for the commits it names.</para>
/// </summary>
public sealed partial class SolutionPackages(
    EnvironmentMigrator migrator, ConfigRepository repository, TenancyDbContext db, SitesDbContext sites, CmsDbContext cms,
    IEnumerable<IEnvironmentConfigKind> kinds, IPluginCatalog catalog, EnvironmentStore environments, SolutionFiles store,
    Dcms.Shared.Data.Media.MediaDbContext media, Dcms.Shared.Storage.IObjectStorage storage,
    Microsoft.Extensions.Options.IOptions<Dcms.Shared.Storage.StorageOptions> storageOptions, Dcms.AdminApi.Media.MediaIngestService ingest,
    Dcms.PluginSdk.Runtime.PluginConfigValidator pluginSettings, ITenantFeatures features, ITenantLimits limits)
{
    /// <summary>The largest package read, packed and unpacked.</summary>
    public const long MaxBytes = 256L << 20;

    public const string BranchPrefix = "package/";

    private const string ManifestEntry = "solution.json";
    private const string ConfigEntry = "config.bundle";

    /// <summary>What a deployment does to one item.</summary>
    public sealed record PlanItem(string Kind, string Key, string? Label, string Action)
    {
        /// <summary>What the environment holds under this key now (an update, a take-over, a clash): reviewed against <see cref="Value"/>.</summary>
        public JsonElement? Current { get; init; }

        /// <summary>What the package brings, beside <see cref="Current"/>.</summary>
        public JsonElement? Value { get; init; }

        /// <summary>It can go in under another key (<see cref="ImportChoices.Renames"/>): its kind keeps identity across a rename, and nothing in the package points at it.</summary>
        public bool Renamable { get; init; }

        /// <summary>The key it was renamed from, by the import's choices.</summary>
        public string? RenamedFrom { get; init; }

        /// <summary>
        /// ADR 0048: what a person must pick before the import goes ahead (<see cref="ImportChoices.Decisions"/>):
        /// <c>take</c> (the package's) or <c>keep</c> (what is here) where both changed it; <c>rename</c>
        /// (<see cref="ImportChoices.Renames"/>) or <c>skip</c> where it clashes with what another owns.
        /// Null: nothing to decide.
        /// </summary>
        public IReadOnlyList<string>? Choices { get; init; }

        /// <summary>Changed here since it was last committed: an update would overwrite that edit.</summary>
        public bool LocalEdit { get; init; }

        /// <summary>
        /// An app's settings that do not fit the plugin this platform runs: a value for each is given
        /// in <see cref="ImportChoices.Settings"/> before the import goes ahead. Null: they all fit.
        /// </summary>
        public IReadOnlyList<SettingNeeded>? Settings { get; init; }
    }

    /// <summary>One of an app's settings to give a value: where it is (a JSON pointer into its settings) and what is wrong.</summary>
    public sealed record SettingNeeded(string Pointer, string Message);

    /// <summary>A solution the package needs that the platform catalogue has: installed first, it lifts the blocker.</summary>
    public sealed record RequiredOffer(string UniqueName, string Version);

    /// <summary>Something that stops the import here, as an <c>environments.errors.*</c> key; none: it can go ahead.</summary>
    public sealed record Blocker(string Key, string? Detail);

    /// <param name="SolutionId">The solution it upgrades, when the workspace has it already.</param>
    /// <param name="Installed">The version installed in the environment, when it is.</param>
    /// <param name="Removed">What the environment holds of the solution that this version drops: removed by the import.</param>
    /// <param name="Variables">The variables it uses that the environment has no value for.</param>
    /// <param name="LinkReferences">The link references it names that the environment binds to nothing.</param>
    public sealed record ImportPlan(
        SolutionManifest Manifest, Guid? SolutionId, string? Installed, List<PlanItem> Items, List<PlanItem> Removed,
        List<Blocker> Blockers, List<SolutionManifest.Variable> Variables, List<string> LinkReferences)
    {
        /// <summary>The catalogue's version of each required solution the workspace lacks.</summary>
        public List<RequiredOffer> Offers { get; init; } = [];

        /// <summary>The media files its content names that the workspace's library lacks: added by the import.</summary>
        public int MediaFiles { get; init; }

        /// <summary>Their size, counted against the workspace's storage.</summary>
        public long MediaBytes { get; init; }

        /// <summary>What does not stop it but should be known first, as <c>environments.warnings.*</c> keys.</summary>
        public List<Blocker> Warnings { get; init; } = [];
    }

    /// <param name="Managed">Its items are locked where it lands: changed only by upgrades.</param>
    /// <param name="Variables">Values for its variables (and secrets) the environment lacks.</param>
    /// <param name="LinkReferences">Environments for the link references the environment does not bind.</param>
    /// <param name="ConfirmRemovals">The person saw <see cref="ImportPlan.Removed"/> and agrees.</param>
    /// <param name="Renames">Items (<c>kind/key</c>) that go in under another key, to clear a clash (part 2).</param>
    /// <param name="Decisions">ADR 0048: for each item the plan asks about (<c>kind/key</c>), one of its <see cref="PlanItem.Choices"/>.</param>
    /// <param name="Settings">For an app (<c>plugins/key</c>), values for the settings the plan names (<see cref="PlanItem.Settings"/>), by JSON pointer.</param>
    public sealed record ImportChoices(
        bool Managed = true, Dictionary<string, string>? Variables = null, Dictionary<string, Guid>? LinkReferences = null,
        bool ConfirmRemovals = false, Dictionary<string, string>? Renames = null, Dictionary<string, string>? Decisions = null,
        Dictionary<string, Dictionary<string, string>>? Settings = null);

    /// <summary>The deployment an import or an uninstall leaves to the apply job; <see cref="UpTo"/> null: nothing to apply.</summary>
    /// <param name="Resolutions">The decisions, as the deployment's review takes them (<c>{migration}/{kind}/{key}</c>).</param>
    /// <param name="Created">The import made the solution: a deployment that fails takes it away again.</param>
    public sealed record Deployment(TenantEnvironment Target, string Branch, Guid? UpTo, string? Version, bool Managed,
        Dictionary<string, string>? Resolutions = null, bool Created = false);

    // ---------------------------------------------------------------- export

    /// <summary>A package built from a commit, as a temporary file: delete it after use.</summary>
    public sealed record Export(string Path, string Commit, string Version);

    /// <summary>
    /// Makes version <paramref name="version"/> of <paramref name="view"/>'s solution from what its
    /// environment holds (ADR 0045 part 2): the package goes to the solutions bucket first, then the
    /// commit is tagged <c>v{version}</c>, then the version is recorded. A version number is used
    /// up only once its file is kept.
    /// </summary>
    public async Task<SolutionVersion> MakeVersionAsync(TenantEnvironment view, string version, string? notes, Guid? by, CancellationToken ct)
    {
        var export = await ExportAsync(view, version, ct, notes);
        var solution = view.Solution!;
        var key = SolutionFiles.VersionKey(view.TenantId, solution.Id, export.Version);
        try
        {
            var (size, sha) = await store.PutFileAsync(key, export.Path, ct);
            try
            {
                await using var git = repository.Open(solution.RepoFullName!);
                await git.TagAsync("v" + export.Version, export.Commit, ct);
            }
            catch
            {
                await store.DeleteAsync(key, CancellationToken.None);
                throw;
            }
            using (view.Scope())
            {
                var state = await db.SolutionEnvironments.IgnoreTenantFilter().FirstAsync(s => s.EnvironmentId == view.Id && s.SolutionId == solution.Id, ct);
                state.Version = export.Version;
                await db.SaveChangesAsync(ct);
            }
            return await RecordVersionAsync(view.TenantId, solution.Id, export.Version, export.Commit, SolutionVersion.Made, by, ct,
                notes, view.Id, (key, size, sha));
        }
        finally
        {
            File.Delete(export.Path);
        }
    }

    /// <summary>Records a version of a solution, made here or installed from a package; one row per version, the first kept.</summary>
    public async Task<SolutionVersion> RecordVersionAsync(Guid tenantId, Guid solutionId, string version, string commit, string source, Guid? by,
        CancellationToken ct, string? notes = null, Guid? madeIn = null, (string Key, long Size, string Sha256)? package = null)
    {
        using var rls = Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId);
        var row = await db.SolutionVersions.IgnoreTenantFilter().FirstOrDefaultAsync(v => v.TenantId == tenantId && v.SolutionId == solutionId && v.Version == version, ct);
        if (row is null)
        {
            row = new SolutionVersion
            {
                Id = Guid.CreateVersion7(), TenantId = tenantId, SolutionId = solutionId, Version = version, CommitSha = commit, Source = source,
                Notes = notes is { Length: > 0 } n ? n[..Math.Min(n.Length, 10000)] : null, MadeIn = madeIn, CreatedBy = by,
            };
            db.SolutionVersions.Add(row);
        }
        if (row.PackageKey is null && package is { } p) (row.PackageKey, row.Size, row.Sha256) = p;
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>
    /// Packages <paramref name="view"/>'s solution as its environment holds it, at
    /// <paramref name="version"/>, which must be higher than every version it was packaged at.
    /// Nothing is tagged or recorded: <see cref="MakeVersionAsync"/> does that once the file is kept.
    /// </summary>
    public async Task<Export> ExportAsync(TenantEnvironment view, string version, CancellationToken ct, string? notes = null)
    {
        if (view.Solution is not { IsMain: false } solution) throw new EnvironmentMigrationException("environments.errors.mainNotPackaged");
        var wanted = ParseVersion(version) ?? throw new EnvironmentMigrationException("environments.errors.badVersion", version);
        version = wanted.ToString();
        await using var git = repository.Open(solution.RepoFullName!);
        var tags = await git.TagsAsync(ct);
        if (tags.Keys.Select(t => ParseVersion(t[1..])).OfType<Version>().FirstOrDefault(v => v >= wanted) is { } higher)
        {
            throw new EnvironmentMigrationException("environments.errors.versionNotHigher", higher.ToString());
        }
        var tip = await git.ResolveAsync("refs/heads/" + view.Branch, ct)
                  ?? throw new EnvironmentMigrationException("environments.errors.noSuchBranch", view.Branch);
        var files = await git.ReadTreeAsync(tip, ct);
        var read = new ConfigTree(kinds).Decode(files);
        if (read.Errors is [var error, ..]) throw new EnvironmentMigrationException("environments.errors.notChecked", error);
        var manifest = (SolutionManifest.Read(files) ?? throw new EnvironmentMigrationException("environments.errors.notChecked", EnvironmentMigrator.ManifestPath))
            with { Version = version };
        // What its variables mean, as the solution says now: written since its last commit, it still goes.
        string? explained;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(view.TenantId))
        {
            explained = await db.Solutions.IgnoreTenantFilter().AsNoTracking().Where(s => s.TenantId == view.TenantId && s.Id == solution.Id)
                .Select(s => s.VariablesJson).FirstOrDefaultAsync(ct);
        }
        manifest = manifest with { Variables = SolutionManifest.Describe(manifest.Variables, explained) };

        var path = Path.Combine(Path.GetTempPath(), $"dcms-package-{Guid.NewGuid():N}.zip");
        var work = Git.GitCli.TempDir("dcms-package");
        try
        {
            await using (var zip = await ZipFile.OpenAsync(path, ZipArchiveMode.Create, ct))
            {
                var code = new List<SolutionManifest.CodeCommit>();
                var checksums = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kind in kinds.Where(k => k.SelfMergedProperties.Count > 0))
                {
                    foreach (var (key, item) in read.Items.GetValueOrDefault(kind.Kind) ?? [])
                    {
                        foreach (var property in kind.SelfMergedProperties)
                        {
                            if (!item.Value.TryGetProperty(property, out var value) || value.GetString() is not { Length: > 0 } sha) continue;
                            var repo = await CodeRepoAsync(view, kind.Kind, key, ct)
                                       ?? throw new EnvironmentMigrationException("environments.errors.codeNotFound", $"{kind.Kind}/{key}");
                            var bundle = Path.Combine(work, $"code-{code.Count}.bundle");
                            await using (var codeGit = repository.Open(repo)) await codeGit.BundleAsync(sha, bundle, ct);
                            await zip.CreateEntryFromFileAsync(bundle, $"code/{code.Count}.bundle", ct);
                            checksums[$"code/{code.Count}.bundle"] = await Sha256Async(bundle, ct);
                            code.Add(new(kind.Kind, key, sha));
                        }
                    }
                }
                var carried = await PackMediaAsync(view, read, zip, work, checksums, ct);
                var config = Path.Combine(work, ConfigEntry);
                await git.BundleAsync(tip, config, ct);
                await zip.CreateEntryFromFileAsync(config, ConfigEntry, ct);
                checksums[ConfigEntry] = await Sha256Async(config, ct);
                manifest = manifest with { Code = code, Media = carried, Notes = notes, Checksums = checksums };
                await using (var entry = await zip.CreateEntry(ManifestEntry).OpenAsync(ct)) await entry.WriteAsync(manifest.Encode(), ct);
            }
            return new Export(path, tip, version);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
        finally
        {
            Git.GitCli.TryDeleteDir(work);
        }
    }

    /// <summary>The media files <paramref name="read"/>'s content names, packed as <c>media/{sha256}</c>.</summary>
    private async Task<List<SolutionManifest.MediaFile>> PackMediaAsync(
        TenantEnvironment view, ConfigTreeRead read, ZipArchive zip, string work, Dictionary<string, string> checksums, CancellationToken ct)
    {
        var hashes = MediaNamed(read);
        if (hashes.Count == 0) return [];
        Dictionary<string, Dcms.Shared.Data.Media.MediaAsset> files;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(view.TenantId)) files = await ContentMedia.FilesAsync(media, view.TenantId, hashes, ct);
        var carried = new List<SolutionManifest.MediaFile>();
        long total = 0;
        foreach (var hash in hashes.Order(StringComparer.Ordinal))
        {
            if (!files.TryGetValue(hash, out var asset)) throw new EnvironmentMigrationException("environments.errors.mediaNotFound", hash[..12]);
            // The original, or the largest copy kept when the workspace deleted its originals.
            var (key, type) = asset.OriginalDeletedAt is null ? (asset.OriginalKey, asset.ContentType)
                : asset.Variants.OrderByDescending(v => v.SizeBytes).Select(v => (v.ObjectKey, v.ContentType)).FirstOrDefault();
            if (string.IsNullOrEmpty(key)) throw new EnvironmentMigrationException("environments.errors.mediaNotFound", hash[..12]);
            var local = Path.Combine(work, $"media-{hash}");
            await using (var source = await storage.GetAsync(storageOptions.Value.MediaBucket, key, ct))
            await using (var target = File.Create(local)) await source.CopyToAsync(target, ct);
            var size = new FileInfo(local).Length;
            if ((total += size) > MaxBytes) throw new EnvironmentMigrationException("environments.errors.packageTooLarge");
            await zip.CreateEntryFromFileAsync(local, $"media/{hash}", ct);
            checksums[$"media/{hash}"] = await Sha256Async(local, ct);
            carried.Add(new(hash, asset.FileName, type, size));
            File.Delete(local);
        }
        return carried;
    }

    /// <summary>Every media file the content in <paramref name="read"/> names.</summary>
    private static HashSet<string> MediaNamed(ConfigTreeRead read) =>
        (read.Items.GetValueOrDefault("content") ?? []).Values.SelectMany(i => ContentMedia.HashesIn(i.Value)).ToHashSet(StringComparer.Ordinal);

    /// <summary>The name a package entry is unpacked under; null for an entry that is not one.</summary>
    private static string? LocalName(string entry) => entry switch
    {
        ManifestEntry or ConfigEntry => entry,
        _ when entry.StartsWith("code/", StringComparison.Ordinal) && entry.EndsWith(".bundle", StringComparison.Ordinal)
               && int.TryParse(entry[5..^7], out var i) && i >= 0 => $"code-{i}.bundle",
        _ when entry.StartsWith("media/", StringComparison.Ordinal) && entry.Length == 6 + 64 && entry[6..].All(char.IsAsciiHexDigitLower)
            => $"media-{entry[6..]}",
        _ => null,
    };

    private static string? Clamp(string? text, int max) => text is { Length: > 0 } t ? t[..Math.Min(t.Length, max)] : null;

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(file, ct));
    }

    /// <summary><c>major.minor[.build[.revision]]</c>; null for anything else.</summary>
    public static Version? ParseVersion(string? text) =>
        Version.TryParse(text, out var v) && text!.Contains('.') && v.Major >= 0 ? v : null;

    /// <summary>The repository holding the code of a site or a Functions app in <paramref name="view"/>'s environment.</summary>
    private async Task<string?> CodeRepoAsync(TenantEnvironment view, string kind, string key, CancellationToken ct)
    {
        using var rls = view.Scope();
        switch (kind)
        {
            case "sites":
                var id = Guid.TryParse(key, out var g) ? g : Guid.Empty;
                return await sites.Sites.IgnoreTenantFilter().AsNoTracking()
                    .Where(s => s.TenantId == view.TenantId && (s.EnvironmentKey == key || (s.EnvironmentKey == null && s.Id == id)))
                    .Select(s => s.GitRepoFullName).FirstOrDefaultAsync(ct);
            default:
                // A plugin's app (Functions): the repository bound to its instance.
                var instance = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
                    .Where(p => p.TenantId == view.TenantId && p.Slug == key).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ct);
                return instance is null
                    ? null
                    : await sites.RepoBindings.IgnoreTenantFilter().AsNoTracking()
                        .Where(b => b.TenantId == view.TenantId && b.InstanceId == instance).Select(b => b.RepoFullName).FirstOrDefaultAsync(ct);
        }
    }

    // ---------------------------------------------------------------- reading a package

    /// <summary>A package unpacked into a temporary folder; disposing it removes the folder.</summary>
    public sealed class Package : IAsyncDisposable
    {
        public required string Dir { get; init; }
        public required SolutionManifest Manifest { get; init; }
        public required ConfigRepoGit Config { get; init; }
        public required string Tip { get; init; }
        public required SortedDictionary<string, byte[]> Files { get; init; }
        public required ConfigTreeRead Read { get; set; }

        public async ValueTask DisposeAsync()
        {
            await Config.DisposeAsync();
            Git.GitCli.TryDeleteDir(Dir);
        }
    }

    /// <summary>Unpacks a package; refused when it is not one, or is larger than <see cref="MaxBytes"/> unpacked.</summary>
    public async Task<Package> OpenAsync(Stream upload, CancellationToken ct)
    {
        var dir = Git.GitCli.TempDir("dcms-import");
        try
        {
            SolutionManifest? manifest = null;
            ZipArchive zip;
            try
            {
                zip = new ZipArchive(upload, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (InvalidDataException)
            {
                throw new EnvironmentMigrationException("environments.errors.notAPackage");
            }
            using (zip)
            {
                long total = 0;
                foreach (var entry in zip.Entries)
                {
                    // Written under names of its own, never the entry's: a package names no paths here.
                    var name = LocalName(entry.FullName);
                    if (name is null) continue;
                    // Counted as it unpacks, not as the entry says: a zip can lie about its sizes.
                    await using var source = await entry.OpenAsync(ct);
                    await using var target = File.Create(Path.Combine(dir, name));
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        if ((total += read) > MaxBytes) throw new EnvironmentMigrationException("environments.errors.packageTooLarge");
                        await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                }
            }
            var manifestPath = Path.Combine(dir, ManifestEntry);
            if (File.Exists(manifestPath))
            {
                try
                {
                    manifest = JsonSerializer.Deserialize<SolutionManifest>(await File.ReadAllBytesAsync(manifestPath, ct), SolutionManifest.JsonOptions);
                }
                catch (JsonException)
                {
                }
            }
            if (manifest is null || ParseVersion(manifest.Version) is null || !File.Exists(Path.Combine(dir, ConfigEntry)))
            {
                throw new EnvironmentMigrationException("environments.errors.notAPackage");
            }
            // Every bundle the manifest vouches for, as it vouches: a package changed on the way is refused.
            foreach (var (entryName, sum) in manifest.Checksums ?? [])
            {
                var local = entryName == ManifestEntry ? null : LocalName(entryName);
                var file = local is null ? null : Path.Combine(dir, local);
                if (file is null || !File.Exists(file) || !string.Equals(await Sha256Async(file, ct), sum, StringComparison.Ordinal))
                {
                    throw new EnvironmentMigrationException("environments.errors.packageChanged", entryName);
                }
            }
            if (manifest.Checksums is { } listed && (!listed.ContainsKey(ConfigEntry)
                || Directory.EnumerateFiles(dir, "code-*.bundle").Any(f => !listed.ContainsKey($"code/{Path.GetFileName(f)[5..^7]}.bundle"))
                || Directory.EnumerateFiles(dir, "media-*").Any(f => !listed.ContainsKey($"media/{Path.GetFileName(f)[6..]}"))))
            {
                throw new EnvironmentMigrationException("environments.errors.packageChanged", ConfigEntry);
            }
            // A media file is named by its hash: one whose bytes are not that hash would stand in for another file.
            foreach (var media in Directory.EnumerateFiles(dir, "media-*"))
            {
                if (!string.Equals(await Sha256Async(media, ct), Path.GetFileName(media)[6..], StringComparison.Ordinal))
                {
                    throw new EnvironmentMigrationException("environments.errors.packageChanged", $"media/{Path.GetFileName(media)[6..]}");
                }
            }
            var config = repository.OpenBundle(Path.Combine(dir, ConfigEntry));
            var tip = await config.ResolveAsync("refs/heads/" + ConfigRepoGit.BundleBranch, ct);
            if (tip is null)
            {
                await config.DisposeAsync();
                throw new EnvironmentMigrationException("environments.errors.notAPackage");
            }
            var files = await config.ReadTreeAsync(tip, ct);
            return new Package { Dir = dir, Manifest = manifest, Config = config, Tip = tip, Files = files, Read = new ConfigTree(kinds).Decode(files) };
        }
        catch
        {
            Git.GitCli.TryDeleteDir(dir);
            throw;
        }
    }

    // ---------------------------------------------------------------- import

    /// <summary>The solution a package is, in <paramref name="tenantId"/>'s workspace: the same id, or the one it was imported as.</summary>
    private async Task<Solution?> SolutionOfAsync(Guid tenantId, Guid packageId, CancellationToken ct)
    {
        using var rls = Dcms.Shared.Data.Rls.RlsScope.Tenant(tenantId);
        return await db.Solutions.IgnoreTenantFilter().AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && (s.Id == packageId || s.OriginId == packageId), ct);
    }

    /// <summary>What importing <paramref name="package"/> into <paramref name="target"/> would do, and what stops it. Changes nothing.</summary>
    /// <summary>
    /// Puts items of the package under other keys (<c>kind/key</c> to the new key), in its files: a
    /// clash with an item another solution owns is cleared this way. Only for a kind whose items
    /// keep their identity across a key change, and only an item nothing in the package points at.
    /// </summary>
    public void Rename(Package package, IReadOnlyDictionary<string, string>? renames)
    {
        if (renames is not { Count: > 0 }) return;
        var referenced = ReferencedIn(package.Read.Items);
        foreach (var (item, wanted) in renames)
        {
            var slash = item.IndexOf('/');
            var kind = slash > 0 ? item[..slash] : "";
            var key = item[(slash + 1)..];
            var to = wanted.Trim();
            if (!CanRename(package.Read.Items, referenced, kind, key)
                || !package.Read.Layout.Ids.TryGetValue((kind, key), out var id))
            {
                throw new EnvironmentMigrationException("environments.errors.cannotRename", item);
            }
            if (to.Length is 0 or > 200 || to.Contains('/') || to == key || package.Read.Items[kind].ContainsKey(to))
            {
                throw new EnvironmentMigrationException("environments.errors.badRename", $"{item} → {to}");
            }
            var path = package.Files.Keys.First(f => f.EndsWith(".json", StringComparison.Ordinal) && IsFileOf(package.Files[f], kind, id));
            var node = System.Text.Json.Nodes.JsonNode.Parse(package.Files[path])!.AsObject();
            node["key"] = to;
            if (node["label"]?.GetValue<string>() == key) node["label"] = to;
            package.Files[path] = System.Text.Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        package.Read = new ConfigTree(kinds).Decode(package.Files);
    }

    /// <summary>
    /// Writes the values given for apps' settings (<see cref="ImportChoices.Settings"/>) into the
    /// package's items: a value is taken as text where the plugin's settings say text, else as JSON
    /// when it reads as JSON. What is written is checked by the plan like any other value.
    /// </summary>
    public void Settle(Package package, IReadOnlyDictionary<string, Dictionary<string, string>>? settings)
    {
        if (settings is not { Count: > 0 }) return;
        foreach (var (item, values) in settings.Where(s => s.Value.Count > 0))
        {
            var slash = item.IndexOf('/');
            var (kind, key) = (slash > 0 ? item[..slash] : "", item[(slash + 1)..]);
            if (kind != "plugins" || !package.Read.Layout.Ids.TryGetValue((kind, key), out var id)
                || package.Files.Keys.FirstOrDefault(f => f.EndsWith(".json", StringComparison.Ordinal) && IsFileOf(package.Files[f], kind, id)) is not { } path)
            {
                throw new EnvironmentMigrationException("environments.errors.cannotSet", item);
            }
            var node = System.Text.Json.Nodes.JsonNode.Parse(package.Files[path])!.AsObject();
            if (node["spec"] is not System.Text.Json.Nodes.JsonObject spec) throw new EnvironmentMigrationException("environments.errors.cannotSet", item);
            var schema = spec["PluginId"]?.GetValue<string>() is { } pluginId && catalog.Find(pluginId) is { } plugin
                ? System.Text.Json.Nodes.JsonNode.Parse(plugin.ConfigJsonSchema) : null;
            if (spec["Config"] is not System.Text.Json.Nodes.JsonObject config) spec["Config"] = config = new System.Text.Json.Nodes.JsonObject();
            foreach (var (pointer, text) in values)
            {
                var segments = pointer.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Replace("~1", "/").Replace("~0", "~")).ToList();
                if (segments.Count is 0 or > 8 || text.Length > 4000) throw new EnvironmentMigrationException("environments.errors.cannotSet", $"{item}#{pointer}");
                var parent = config;
                foreach (var segment in segments[..^1])
                {
                    if (parent[segment] is not System.Text.Json.Nodes.JsonObject next) parent[segment] = next = new System.Text.Json.Nodes.JsonObject();
                    parent = next;
                }
                var type = segments.Aggregate(schema, (at, segment) => at?["properties"]?[segment])?["type"];
                var textual = type is System.Text.Json.Nodes.JsonValue t && t.GetValue<string>() == "string";
                System.Text.Json.Nodes.JsonNode? value = text;
                if (!textual)
                {
                    try
                    {
                        value = System.Text.Json.Nodes.JsonNode.Parse(text);
                    }
                    catch (JsonException)
                    {
                        value = text;
                    }
                }
                parent[segments[^1]] = value;
            }
            package.Files[path] = System.Text.Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        package.Read = new ConfigTree(kinds).Decode(package.Files);
    }

    /// <summary>
    /// The settings a plugin's validation errors name (<c>/pointer: message</c>); null when one names
    /// none a value could fix, which stays a blocker.
    /// </summary>
    private static List<SettingNeeded>? SettingsNamed(IEnumerable<string> errors)
    {
        var needed = new List<SettingNeeded>();
        foreach (var error in errors)
        {
            var colon = error.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0) return null;
            var (at, message) = (error[..colon], error[(colon + 2)..]);
            if (at.Length > 0 && !at.StartsWith('/')) return null;
            // A required setting missing is reported at its parent, naming it.
            if (message.Contains("equired", StringComparison.Ordinal) && Quoted().Matches(message) is { Count: > 0 } names)
            {
                needed.AddRange(names.Select(n => new SettingNeeded($"{at}/{n.Groups[1].Value}", message)));
            }
            else if (at.Length > 0) needed.Add(new(at, message));
            else return null;
        }
        return needed.Count > 0 ? [.. needed.DistinctBy(n => n.Pointer)] : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex("\"([^\"]+)\"")]
    private static partial System.Text.RegularExpressions.Regex Quoted();

    private static bool IsFileOf(byte[] bytes, string kind, Guid id)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && !root.TryGetProperty("of", out _)
                && root.TryGetProperty("kind", out var k) && k.GetString() == kind
                && root.TryGetProperty("id", out var i) && Guid.TryParse(i.GetString(), out var g) && g == id;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Every <c>kind\nkey</c> an item of <paramref name="items"/> points at, required or not.</summary>
    private HashSet<string> ReferencedIn(Dictionary<string, Dictionary<string, EnvironmentConfigItem>> items)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (kindName, entries) in items)
        {
            if (kinds.FirstOrDefault(k => k.Kind == kindName) is not { } kind) continue;
            foreach (var (key, item) in entries)
            {
                foreach (var r in ConfigTree.ReferencesOf(kind, key, item.Value)) referenced.Add(r.Kind + "\n" + r.Key);
            }
        }
        return referenced;
    }

    private static string? PluginOf(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("PluginId", out var id) ? id.GetString() : null;

    /// <summary>
    /// Leaves out of <paramref name="package"/> the items decided <c>skip</c> (ADR 0048): they stay
    /// as the environment has them, or out of it. One that something else in the package needs
    /// cannot be left out.
    /// </summary>
    public void Skip(Package package, IReadOnlyDictionary<string, string>? decisions)
    {
        var skipped = decisions?.Where(d => d.Value == "skip").Select(d => d.Key).ToList() ?? [];
        if (skipped.Count == 0) return;
        var referenced = ReferencedIn(package.Read.Items);
        foreach (var item in skipped)
        {
            var slash = item.IndexOf('/');
            var (kind, key) = (slash > 0 ? item[..slash] : "", item[(slash + 1)..]);
            if (package.Read.Items.GetValueOrDefault(kind)?.ContainsKey(key) != true) continue;
            if (referenced.Contains(kind + "\n" + key) || !package.Read.Layout.Ids.TryGetValue((kind, key), out var id))
            {
                throw new EnvironmentMigrationException("environments.errors.cannotSkip", item);
            }
            foreach (var path in package.Files.Keys.Where(f => f.EndsWith(".json", StringComparison.Ordinal) && IsFileOf(package.Files[f], kind, id)).ToList())
            {
                package.Files.Remove(path);
            }
        }
        package.Read = new ConfigTree(kinds).Decode(package.Files);
    }

    private bool CanRename(Dictionary<string, Dictionary<string, EnvironmentConfigItem>> items, HashSet<string> referenced, string kind, string key) =>
        kinds.FirstOrDefault(k => k.Kind == kind) is { SupportsRename: true }
        && items.GetValueOrDefault(kind)?.ContainsKey(key) == true
        && !referenced.Contains(kind + "\n" + key);

    /// <summary>The plan with <paramref name="choices"/>' renames and settings applied first: what the wizard shows once a clash has a new key or a setting a value.</summary>
    public async Task<ImportPlan> PlanAsync(TenantEnvironment target, Package package, ImportChoices? choices, CancellationToken ct)
    {
        var renames = choices?.Renames;
        var originals = renames?.ToDictionary(r => r.Key[..(r.Key.IndexOf('/') + 1)] + r.Value.Trim(), r => r.Key[(r.Key.IndexOf('/') + 1)..], StringComparer.Ordinal);
        Rename(package, renames);
        Settle(package, choices?.Settings);
        var plan = await PlanAsync(target, package, ct);
        if (originals is not { Count: > 0 }) return plan;
        return plan with
        {
            Items = [.. plan.Items.Select(i => originals.TryGetValue($"{i.Kind}/{i.Key}", out var from) ? i with { RenamedFrom = from } : i)],
        };
    }

    public async Task<ImportPlan> PlanAsync(TenantEnvironment target, Package package, CancellationToken ct)
    {
        var m = package.Manifest;
        var blockers = package.Read.Errors.Select(e => new Blocker("environments.errors.notChecked", e)).ToList();
        // Its code names only its own sites' and apps' commits: they become branch names here.
        var coded = kinds.Where(k => k.SelfMergedProperties.Count > 0).Select(k => k.Kind).ToHashSet(StringComparer.Ordinal);
        if (m.Code.Any(c => !coded.Contains(c.Kind) || package.Read.Items.GetValueOrDefault(c.Kind)?.ContainsKey(c.Key) != true
                            || c.Commit.Length != 40 || !c.Commit.All(char.IsAsciiHexDigitLower)))
        {
            blockers.Add(new("environments.errors.notAPackage", null));
        }
        var solution = await SolutionOfAsync(target.TenantId, m.Id, ct);
        if (solution is null)
        {
            using var rls = Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId);
            if (await db.Solutions.IgnoreTenantFilter().AnyAsync(s => s.TenantId == target.TenantId && s.UniqueName == m.UniqueName, ct))
            {
                blockers.Add(new("environments.errors.solutionNameTaken", m.UniqueName));
            }
        }
        var views = await migrator.SolutionViewsAsync(target, ct);
        var view = solution is null ? null : views.FirstOrDefault(v => v.Solution!.Id == solution.Id);
        string? installed = null;
        if (view is not null)
        {
            using var rls = target.Scope();
            installed = await db.SolutionEnvironments.IgnoreTenantFilter().AsNoTracking()
                .Where(s => s.EnvironmentId == target.Id && s.SolutionId == solution!.Id).Select(s => s.Version).FirstOrDefaultAsync(ct);
            if (ParseVersion(installed) is { } was && was >= ParseVersion(m.Version)!)
            {
                blockers.Add(new("environments.errors.versionNotHigher", installed));
            }
        }
        // A deployment into a gated environment waits for approvals: a package goes in before the gate and is deployed through it.
        if (Math.Max(target.RequiredApprovals, view?.RequiredApprovals ?? 0) > 0) blockers.Add(new("environments.errors.importGated", target.Name));

        foreach (var (plugin, min) in m.Requires.Plugins.Select(SolutionManifest.ParsePlugin))
        {
            if (catalog.Find(plugin) is not { } manifest) blockers.Add(new("environments.errors.unknownPlugin", plugin));
            else if (min is not null && (!PluginVersions.TryParse(min, out _) || PluginVersions.Compare(manifest.Version, min) < 0))
            {
                blockers.Add(new("environments.errors.pluginTooOld", $"{manifest.Name} {min}, this platform runs {manifest.Version}"));
            }
        }
        foreach (var required in m.Requires.Solutions)
        {
            var have = await SolutionOfAsync(target.TenantId, required.Id, ct);
            if (have is null || views.All(v => v.Solution!.Id != have.Id)) blockers.Add(new("environments.errors.solutionRequired", required.UniqueName));
        }

        var held = await migrator.ExportAsync(target, ct, whole: true);
        var owners = await migrator.OwnersAsync(target, ct);
        foreach (var need in m.Requires.Items.Where(i => i.Solution is null && held.GetValueOrDefault(i.Kind)?.ContainsKey(i.Key) != true))
        {
            blockers.Add(new("environments.errors.requiredItemMissing", $"{need.Kind}/{need.Key}"));
        }

        // Content the workspace keeps out of git would be dropped on the way in: it is opted in first.
        var holds = await migrator.GitScopeAsync(target.TenantId, ct);
        foreach (var type in EnvironmentPolicies.KindsFor("content-order").SelectMany(kind => package.Read.Items.GetValueOrDefault(kind)?.Keys.Where(k => !holds(kind, k)) ?? [])
                     .Select(k => string.Join('/', k.Split('/', 3).Take(2))).Distinct(StringComparer.Ordinal))
        {
            blockers.Add(new("environments.errors.contentNotInGit", type));
        }

        // ADR 0048: everything the deployment would refuse is found here, before anything is written.
        foreach (var problem in new ConfigTree(kinds).Invalid(package.Read.Items)) blockers.Add(new("environments.errors.invalidItem", problem));
        // A system role is each workspace's own: a package must not change who may do what here.
        foreach (var (kind, ofKind) in package.Read.Items)
        {
            foreach (var (key, item) in ofKind)
            {
                if (EnvironmentMigrator.IsSystemItem(kind, item.Value)) blockers.Add(new("environments.errors.systemItem", $"{kind}/{key}"));
            }
        }
        var allowed = await features.GetAsync(target.TenantId, ct);
        // Settings that do not fit this platform's plugin: each one a value the wizard asks for.
        var settingsNeeded = new Dictionary<string, List<SettingNeeded>>(StringComparer.Ordinal);
        foreach (var (key, item) in package.Read.Items.GetValueOrDefault("plugins") ?? [])
        {
            if (item.Value.ValueKind != JsonValueKind.Object || !item.Value.TryGetProperty("PluginId", out var id) || id.GetString() is not { } pluginId) continue;
            if (!allowed.PluginAllowed(pluginId)) blockers.Add(new("environments.errors.pluginDenied", $"{key} ({pluginId})"));
            else if (catalog.Find(pluginId) is { } plugin
                     && pluginSettings.Validate(plugin.ConfigJsonSchema,
                         ConfigVariables.StandIn(item.Value.TryGetProperty("Config", out var config) && config.ValueKind == JsonValueKind.Object
                             ? config : JsonDocument.Parse("{}").RootElement).GetRawText()) is { Valid: false } invalid)
            {
                if (SettingsNamed(invalid.Errors) is { } named) settingsNeeded[key] = named;
                else blockers.Add(new("environments.errors.pluginSettingsInvalid", $"{key}: {string.Join("; ", invalid.Errors.Take(3))}"));
            }
        }
        // What was changed here since it was last committed: an upgrade asks before overwriting it.
        var edited = view is null ? [] : (await migrator.UnpublishedAsync(view, ct)).ToDictionary(c => c.Id, c => c.Before, StringComparer.Ordinal);

        var items = new List<PlanItem>();
        var referenced = ReferencedIn(package.Read.Items);
        foreach (var (kind, entries) in package.Read.Items)
        {
            foreach (var (key, item) in entries)
            {
                var current = held.GetValueOrDefault(kind)?.GetValueOrDefault(key);
                var action = current is null ? "add"
                    // An app's address held by another plugin's app here: never taken over.
                    : kind == "plugins" && PluginOf(current.Value) != PluginOf(item.Value) ? "blocked"
                    : owners.Of(kind, key, null) is not { } owner
                        ? await migrator.SameItemAsync(target, kind, key, current.Value, item.Value, ct) ? "unchanged" : "takeOver"
                    : owner != solution?.Id ? "blocked"
                    // An upgrade lists what it really changes: the rest of its own items stay as they are,
                    // an edit made here included (the package's item is the one installed before it).
                    : await migrator.SameItemAsync(target, kind, key, current.Value, item.Value, ct)
                      || edited.GetValueOrDefault($"{kind}/{key}") is { } committed && await migrator.SameItemAsync(target, kind, key, committed, item.Value, ct) ? "unchanged"
                    : "update";
                if (action == "add" && kind == "plugins")
                {
                    using var rls = Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId);
                    if (await Tenancy.EnvironmentLinkRules.AppLinkedAsync(db, target.TenantId, key, ct)) blockers.Add(new("environments.errors.addressLinked", key));
                }
                var renamable = action == "blocked" && CanRename(package.Read.Items, referenced, kind, key);
                var localEdit = action == "update" && edited.ContainsKey($"{kind}/{key}");
                items.Add(new(kind, key, item.Label, action)
                {
                    // Only where there is something to weigh it against: an add is all new.
                    Current = action == "unchanged" ? null : current?.Value,
                    Value = current is null || action == "unchanged" ? null : item.Value,
                    Renamable = renamable,
                    LocalEdit = localEdit,
                    Choices = action == "blocked" ? renamable ? ["rename", "skip"] : ["skip"]
                        : action == "takeOver" || localEdit ? ["take", "keep"]
                        : null,
                    // Asked only where the package's settings land: kept or skipped, they do not.
                    Settings = kind == "plugins" && action is "add" or "update" or "takeOver" ? settingsNeeded.GetValueOrDefault(key) : null,
                });
            }
        }
        var removed = new List<PlanItem>();
        if (view is not null)
        {
            foreach (var (kind, entries) in await migrator.OwnedItemsAsync(view, ct))
            {
                removed.AddRange(entries.Where(e => package.Read.Items.GetValueOrDefault(kind)?.ContainsKey(e.Key) != true)
                    .Select(e => new PlanItem(kind, e.Key, e.Value.Label, "remove")));
            }
        }

        // Media its content names: what the library lacks comes in the package, or nothing can name it here.
        var (adding, mediaBytes) = await MediaToAddAsync(target, package, ct);
        foreach (var hash in adding.Where(h => !File.Exists(Path.Combine(package.Dir, $"media-{h}")))) blockers.Add(new("environments.errors.mediaMissing", hash[..12]));
        if (mediaBytes > 0)
        {
            using var rls = Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId);
            if (await ingest.UsedBytesAsync(target.TenantId, ct) + mediaBytes > await ingest.QuotaBytesAsync(target.TenantId, ct))
            {
                blockers.Add(new("environments.errors.mediaOverQuota", mediaBytes.ToString()));
            }
        }

        // The workspace's own limits (ADR 0042), as creating them by hand would meet them.
        var newSites = items.Count(i => i.Kind == "sites" && i.Action == "add");
        if (newSites > 0 && await limits.GetAsync(target.TenantId, TenantLimits.Sites, ct) is { } maxSites)
        {
            int siteCount;
            using (target.Scope()) siteCount = await sites.Sites.IgnoreTenantFilter().CountAsync(s => s.TenantId == target.TenantId && s.EnvironmentId == target.Id, ct);
            if (siteCount + newSites > maxSites) blockers.Add(new("environments.errors.overLimit", TenantLimits.Refusal(TenantLimits.Sites, maxSites)));
        }

        // Its publisher's prefix keeps its new items apart from others': known before it arrives when that is not so.
        var warnings = new List<Blocker>();
        if (m.Publisher is { } publisher && SolutionPrefix.IsPrefix(publisher.Prefix))
        {
            using var rls = Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId);
            var here = await db.Publishers.IgnoreTenantFilter().AsNoTracking().Where(p => p.TenantId == target.TenantId
                    && (p.UniqueName == publisher.UniqueName || p.Prefix == publisher.Prefix))
                .Select(p => new { p.UniqueName, p.DisplayName, p.Prefix }).ToListAsync(ct);
            if (here.FirstOrDefault(p => p.UniqueName == publisher.UniqueName && p.Prefix != publisher.Prefix) is { } same)
            {
                warnings.Add(new("environments.warnings.publisherPrefixDiffers", $"{same.DisplayName}: {same.Prefix} / {publisher.Prefix}"));
            }
            if (here.FirstOrDefault(p => p.UniqueName != publisher.UniqueName && p.Prefix == publisher.Prefix) is { } other)
            {
                warnings.Add(new("environments.warnings.prefixShared", $"{publisher.Prefix}: {other.DisplayName}"));
            }
        }

        var values = (await migrator.VariablesAsync(target, ct)).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        var names = (await environments.ListAsync(target.TenantId, ct)).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var bound = target.LinkReferences();
        return new ImportPlan(m, solution?.Id, installed, items, removed, blockers,
            // What a package says about its variables is its makers' word, from outside: a secret never comes with a value, and nothing runs long.
            [.. m.Variables.Where(v => !values.Contains(v.Name)).Select(v => v with
            {
                Description = Clamp(v.Description, 1000),
                Default = v.Secret ? null : Clamp(v.Default, 4000),
            })],
            [.. m.Links.Select(l => l.Name).Distinct().Where(n => !bound.ContainsKey(n) && !names.Contains(n))])
        {
            MediaFiles = adding.Count,
            MediaBytes = mediaBytes,
            Warnings = warnings,
        };
    }

    /// <summary>The media files <paramref name="package"/>'s content names that <paramref name="target"/>'s library lacks, and their size as carried.</summary>
    private async Task<(List<string> Hashes, long Bytes)> MediaToAddAsync(TenantEnvironment target, Package package, CancellationToken ct)
    {
        var named = MediaNamed(package.Read);
        if (named.Count == 0) return ([], 0);
        Dictionary<string, Dcms.Shared.Data.Media.MediaAsset> have;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId)) have = await ContentMedia.FilesAsync(media, target.TenantId, named, ct);
        var adding = named.Where(h => !have.ContainsKey(h)).Order(StringComparer.Ordinal).ToList();
        var bytes = adding.Select(h => new FileInfo(Path.Combine(package.Dir, $"media-{h}"))).Where(f => f.Exists).Sum(f => f.Length);
        return (adding, bytes);
    }

    /// <summary>
    /// Adds the media files the plan found missing to <paramref name="target"/>'s library, through the
    /// ordinary ingest (its checks, sanitising and quota), each known by the hash its content names.
    /// </summary>
    private async Task AddMediaAsync(TenantEnvironment target, Package package, Guid? by, CancellationToken ct)
    {
        var (adding, _) = await MediaToAddAsync(target, package, ct);
        foreach (var hash in adding)
        {
            var info = package.Manifest.Media.FirstOrDefault(f => f.Sha256 == hash);
            var name = Path.GetFileName(Clamp(info?.FileName, 200) ?? hash[..12]);
            await using var file = File.OpenRead(Path.Combine(package.Dir, $"media-{hash}"));
            Dcms.AdminApi.Media.MediaIngestService.Result result;
            using (Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId))
            {
                result = await ingest.IngestAsync(file, file.Length, string.IsNullOrWhiteSpace(name) ? hash[..12] : name, null, by, ct,
                    tenantId: target.TenantId, originSha256: hash);
            }
            if (!result.Ok) throw new EnvironmentMigrationException("environments.errors.mediaRefused", $"{name}: {result.Error}");
        }
    }

    /// <summary>
    /// Readies <paramref name="package"/>'s import into <paramref name="target"/>: the solution made
    /// and installed where it is not, its configuration committed on its package branch, its code
    /// pushed, the values it needs set. What it returns is applied by the deployment job.
    /// </summary>
    public async Task<Deployment> ImportAsync(TenantEnvironment target, Package package, ImportChoices choices, EnvironmentApplier applier, CancellationToken ct)
    {
        var decisions = choices.Decisions ?? [];
        Skip(package, decisions);
        Rename(package, choices.Renames);
        Settle(package, choices.Settings);
        var plan = await PlanAsync(target, package, ct);
        if (plan.Blockers is [var blocker, ..]) throw new EnvironmentMigrationException(blocker.Key, blocker.Detail);
        // An app's settings land only where its value is taken: kept here, they are not asked.
        if (plan.Items.FirstOrDefault(i => i.Settings is { Count: > 0 } && decisions.GetValueOrDefault($"{i.Kind}/{i.Key}") != "keep") is { } unsettled)
        {
            throw new EnvironmentMigrationException("environments.errors.settingNeeded", $"{unsettled.Kind}/{unsettled.Key}#{unsettled.Settings![0].Pointer}");
        }
        // ADR 0048: every question answered before anything is written.
        if (plan.Items.FirstOrDefault(i => i.Choices is { } c && !(decisions.GetValueOrDefault($"{i.Kind}/{i.Key}") is { } d && d != "rename" && c.Contains(d)))
            is { } open)
        {
            throw new EnvironmentMigrationException("environments.errors.decisionNeeded", $"{open.Kind}/{open.Key}");
        }
        var values = choices.Variables ?? [];
        if (plan.Variables.FirstOrDefault(v => !values.ContainsKey(v.Name)) is { } unset) throw new EnvironmentMigrationException("environments.errors.variableMissing", unset.Name);
        var links = choices.LinkReferences ?? [];
        if (plan.LinkReferences.FirstOrDefault(r => !links.ContainsKey(r)) is { } unbound) throw new EnvironmentMigrationException("environments.errors.linkReferenceMissing", unbound);
        if (plan.Removed.Count > 0 && !choices.ConfirmRemovals) throw new EnvironmentMigrationException("environments.errors.removalsUnconfirmed", plan.Removed.Count.ToString());

        var m = package.Manifest;
        var solution = await SolutionOfAsync(target.TenantId, m.Id, ct);
        var created = solution is null;
        if (solution is null)
        {
            Tenant tenant;
            using (Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId))
            {
                tenant = await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == target.TenantId.ToString(), ct);
            }
            var repo = await repository.CreateSolutionRepoAsync(tenant, m.UniqueName, ct)
                       ?? throw new EnvironmentMigrationException("environments.errors.solutionNameTaken", m.UniqueName);
            solution = new Solution
            {
                Id = Guid.CreateVersion7(), TenantId = target.TenantId, OriginId = m.Id, UniqueName = m.UniqueName, DisplayName = m.DisplayName,
                RepoFullName = repo.FullName, RepoId = repo.Id, Imported = true,
            };
            using (Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId))
            {
                // Its publisher, recognised by name; made here the first time one of its solutions arrives.
                if (m.Publisher is { } p && SolutionPrefix.IsPrefix(p.Prefix) && p.UniqueName.Length is > 0 and <= 64)
                {
                    var publisher = await db.Publishers.IgnoreTenantFilter().FirstOrDefaultAsync(x => x.TenantId == target.TenantId && x.UniqueName == p.UniqueName, ct);
                    if (publisher is null)
                    {
                        publisher = new Publisher
                        {
                            Id = Guid.CreateVersion7(), TenantId = target.TenantId, UniqueName = p.UniqueName,
                            DisplayName = p.DisplayName[..Math.Min(p.DisplayName.Length, 200)], Prefix = p.Prefix,
                        };
                        db.Publishers.Add(publisher);
                    }
                    solution.PublisherId = publisher.Id;
                }
                db.Solutions.Add(solution);
                await db.SaveChangesAsync(ct);
            }
        }
        try
        {
            var view = plan.Installed is not null || (await migrator.SolutionViewsAsync(target, ct)).Any(v => v.Solution!.Id == solution.Id)
                ? await migrator.SolutionViewAsync(target, solution.Id, ct)
                : await migrator.InstallAsync(solution, target, ct);

            await using var git = repository.Open(solution.RepoFullName!);
            // Its history, kept as the version's tag; and its code, where deployments look for the commits sites and apps name.
            await git.FetchAsync(Path.Combine(package.Dir, ConfigEntry), "package", ct);
            if (!(await git.TagsAsync(ct)).ContainsKey("v" + m.Version)) await git.TagAsync("v" + m.Version, package.Tip, ct);
            for (var i = 0; i < m.Code.Count; i++)
            {
                var bundle = Path.Combine(package.Dir, $"code-{i}.bundle");
                if (!File.Exists(bundle)) throw new EnvironmentMigrationException("environments.errors.notAPackage");
                await git.FetchAsync(bundle, $"code{i}", ct);
                var branch = $"code/{m.Code[i].Kind}/{m.Code[i].Key}";
                await git.PushAsync(branch, m.Code[i].Commit, await git.ResolveAsync("refs/heads/" + branch, ct), ct);
            }

            // Its configuration as one change on top of what the environment holds of it: its diff is the upgrade.
            var head = await git.ResolveAsync("refs/heads/" + view.Branch, ct) ?? view.HeadCommit!;
            var files = new Dictionary<string, byte[]>(package.Files, StringComparer.Ordinal);
            var sha = await git.CommitAsync(files, [head], $"{m.DisplayName} {m.Version}", repository.Bot, repository.Bot, ct);
            var packageBranch = BranchPrefix + m.Version;
            await git.PushAsync(packageBranch, sha, await git.ResolveAsync("refs/heads/" + packageBranch, ct), ct);

            // Its media before its configuration is applied: content resolves each file by its hash.
            await AddMediaAsync(target, package, applier.UserId, ct);
            foreach (var variable in plan.Variables) await migrator.SetVariableAsync(target, variable.Name, values[variable.Name], variable.Secret, applier, ct);
            if (links.Count > 0) await BindAsync(target, links, ct);

            var deployment = await DeploymentAsync(view, packageBranch, m.Version, choices.Managed, ct);
            return deployment with { Resolutions = await ResolutionsAsync(view, packageBranch, decisions, ct), Created = created };
        }
        catch when (created)
        {
            // Nothing of a first install that could not be readied stays behind.
            await AbandonAsync(target, solution.Id, CancellationToken.None);
            throw;
        }
    }

    /// <summary>The decisions as the review of the package's deployment takes them: take overwrites, keep leaves what is here.</summary>
    private async Task<Dictionary<string, string>> ResolutionsAsync(TenantEnvironment view, string branch, Dictionary<string, string> decisions, CancellationToken ct)
    {
        var resolutions = new Dictionary<string, string>(StringComparer.Ordinal);
        if (decisions.Count == 0) return resolutions;
        var source = await migrator.BranchSourceAsync(view, branch, ct, package: true);
        foreach (var pending in await migrator.PendingAsync(view, source, ct))
        {
            foreach (var change in pending.Changes)
            {
                if (decisions.GetValueOrDefault(change.Change.Id) is { } d && d is "take" or "keep")
                {
                    resolutions[$"{pending.Migration.MigrationId}/{change.Change.Id}"] = d == "take" ? "overwrite" : "skip";
                }
            }
        }
        return resolutions;
    }

    /// <summary>
    /// A first install whose deployment failed, taken away again (ADR 0048): the install, the
    /// solution and its repository. Media it added and values it set stay; they harm nothing.
    /// </summary>
    public async Task AbandonAsync(TenantEnvironment target, Guid solutionId, CancellationToken ct)
    {
        Solution? solution;
        using (target.Scope())
        {
            db.SolutionEnvironments.RemoveRange(await db.SolutionEnvironments.IgnoreTenantFilter()
                .Where(s => s.EnvironmentId == target.Id && s.SolutionId == solutionId).ToListAsync(ct));
            db.SolutionComponents.RemoveRange(await db.SolutionComponents.IgnoreTenantFilter()
                .Where(s => s.EnvironmentId == target.Id && s.SolutionId == solutionId).ToListAsync(ct));
            await db.SaveChangesAsync(ct);
        }
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId))
        {
            solution = await db.Solutions.IgnoreTenantFilter().FirstOrDefaultAsync(s => s.TenantId == target.TenantId && s.Id == solutionId, ct);
            if (solution is null) return;
            db.Solutions.Remove(solution);
            await db.SaveChangesAsync(ct);
        }
        environments.Evict(target.TenantId);
        if (solution.RepoFullName is { } repo) await repository.DeleteRepoAsync(repo, ct);
    }

    private async Task BindAsync(TenantEnvironment target, Dictionary<string, Guid> links, CancellationToken ct)
    {
        var ids = (await environments.ListAsync(target.TenantId, ct)).Select(e => e.Id).ToHashSet();
        if (links.Any(l => !ids.Contains(l.Value) || l.Value == target.Id)) throw new EnvironmentMigrationException("environments.errors.linkReferenceMissing", links.Keys.First());
        var merged = new SortedDictionary<string, Guid>(target.LinkReferences(), StringComparer.Ordinal);
        foreach (var (name, id) in links) merged[name] = id;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(target.TenantId))
        {
            var row = await db.Environments.IgnoreTenantFilter().FirstAsync(e => e.TenantId == target.TenantId && e.Id == target.Id, ct);
            row.LinkReferencesJson = JsonSerializer.Serialize(merged);
            await db.SaveChangesAsync(ct);
        }
        environments.Evict(target.TenantId);
    }

    private async Task<Deployment> DeploymentAsync(TenantEnvironment view, string branch, string? version, bool managed, CancellationToken ct)
    {
        var source = await migrator.BranchSourceAsync(view, branch, ct, package: true);
        var pending = await migrator.PendingAsync(view, source, ct);
        return new Deployment(view, branch, pending.Count == 0 ? null : pending[^1].Migration.MigrationId, version, managed);
    }

    // ---------------------------------------------------------------- after the deployment

    /// <summary>
    /// After a package's deployment: the version recorded, and with <paramref name="managed"/> its
    /// items locked to deployments; after an uninstall's (<paramref name="version"/> null), the
    /// solution gone from the environment.
    /// </summary>
    public async Task FinishAsync(TenantEnvironment view, string? version, bool managed, CancellationToken ct)
    {
        var solutionId = view.Solution!.Id;
        var owned = (await migrator.OwnersAsync(view, ct)).Rows.Where(r => r.SolutionId == solutionId).ToList();
        using var rls = view.Scope();
        var keys = owned.Select(o => o.Kind + "\n" + o.Key).ToHashSet(StringComparer.Ordinal);
        var policies = (await db.EnvironmentPolicies.IgnoreTenantFilter().Where(p => p.EnvironmentId == view.Id && p.ItemKey != null).ToListAsync(ct))
            .Where(p => keys.Contains(p.Kind + "\n" + p.ItemKey)).ToList();
        if (version is null)
        {
            db.EnvironmentPolicies.RemoveRange(policies.Where(p => p.Mode == EnvironmentOwnership.Managed));
            db.SolutionComponents.RemoveRange(await db.SolutionComponents.IgnoreTenantFilter()
                .Where(c => c.EnvironmentId == view.Id && c.SolutionId == solutionId).ToListAsync(ct));
            db.SolutionEnvironments.RemoveRange(await db.SolutionEnvironments.IgnoreTenantFilter()
                .Where(s => s.EnvironmentId == view.Id && s.SolutionId == solutionId).ToListAsync(ct));
            db.EnvironmentBaselines.RemoveRange(await db.EnvironmentBaselines.IgnoreTenantFilter()
                .Where(b => b.EnvironmentId == view.Id && b.SolutionId == solutionId).ToListAsync(ct));
            db.EnvironmentMigrations.RemoveRange(await db.EnvironmentMigrations.IgnoreTenantFilter()
                .Where(b => b.EnvironmentId == view.Id && b.SolutionId == solutionId).ToListAsync(ct));
            var environment = await db.Environments.IgnoreTenantFilter().FirstAsync(e => e.Id == view.Id, ct);
            if (environment.PreferredSolutionId == solutionId) environment.PreferredSolutionId = null;
        }
        else
        {
            var state = await db.SolutionEnvironments.IgnoreTenantFilter().FirstAsync(s => s.EnvironmentId == view.Id && s.SolutionId == solutionId, ct);
            (state.Version, state.Managed) = (version, managed);
            if (managed)
            {
                var locked = policies.Select(p => p.Kind + "\n" + p.ItemKey).ToHashSet(StringComparer.Ordinal);
                db.EnvironmentPolicies.AddRange(owned.Where(o => !locked.Contains(o.Kind + "\n" + o.Key)).Select(o => new EnvironmentPolicy
                {
                    Id = Guid.NewGuid(), TenantId = view.TenantId, EnvironmentId = view.Id, Kind = o.Kind, ItemKey = o.Key, Mode = EnvironmentOwnership.Managed,
                }));
            }
        }
        await db.SaveChangesAsync(ct);
        environments.Evict(view.TenantId);
    }

    // ---------------------------------------------------------------- uninstall

    /// <summary>What uninstalling would remove, and the solutions in the environment that need it (which stop it).</summary>
    public async Task<(List<PlanItem> Removed, List<Blocker> Blockers)> UninstallPlanAsync(TenantEnvironment view, CancellationToken ct)
    {
        var owned = await migrator.OwnedItemsAsync(view, ct);
        var removed = owned.SelectMany(k => k.Value.Select(e => new PlanItem(k.Key, e.Key, e.Value.Label, "remove"))).ToList();
        var mine = removed.Select(r => r.Kind + "\n" + r.Key).ToHashSet(StringComparer.Ordinal);
        var blockers = new List<Blocker>();
        var whole = await migrator.ExportAsync(view, ct, whole: true);
        var owners = await migrator.OwnersAsync(view, ct);
        foreach (var kind in kinds)
        {
            foreach (var (key, item) in whole.GetValueOrDefault(kind.Kind) ?? [])
            {
                if (mine.Contains(kind.Kind + "\n" + key) || owners.Of(kind.Kind, key, null) is null) continue;
                // Another solution's item pointing at one of this one's: that solution needs it.
                if (ConfigTree.ReferencesOf(kind, key, item.Value).FirstOrDefault(r => !r.Optional && mine.Contains(r.Kind + "\n" + r.Key)) is { } need)
                {
                    blockers.Add(new("environments.errors.solutionNeeded", $"{kind.Kind}/{key} → {need.Kind}/{need.Key}"));
                }
            }
        }
        return (removed, blockers);
    }

    /// <summary>Readies the deployment that removes <paramref name="view"/>'s solution from its environment: a commit holding none of its items.</summary>
    public async Task<Deployment> UninstallAsync(TenantEnvironment view, bool confirmRemovals, CancellationToken ct)
    {
        if (view.Solution is not { IsMain: false } solution) throw new EnvironmentMigrationException("environments.errors.mainNotPackaged");
        var (removed, blockers) = await UninstallPlanAsync(view, ct);
        if (blockers is [var blocker, ..]) throw new EnvironmentMigrationException(blocker.Key, blocker.Detail);
        if (removed.Count > 0 && !confirmRemovals) throw new EnvironmentMigrationException("environments.errors.removalsUnconfirmed", removed.Count.ToString());
        await using var git = repository.Open(solution.RepoFullName!);
        var head = await git.ResolveAsync("refs/heads/" + view.Branch, ct) ?? view.HeadCommit!;
        var files = (await git.ReadTreeAsync(head, ct)).Where(f => f.Key.StartsWith(".dcms/", StringComparison.Ordinal))
            .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        var sha = await git.CommitAsync(files, [head], $"Uninstall {solution.DisplayName} from {view.Name}", repository.Bot, repository.Bot, ct);
        var branch = BranchPrefix + "uninstall-" + view.Name;
        await git.PushAsync(branch, sha, await git.ResolveAsync("refs/heads/" + branch, ct), ct);
        return await DeploymentAsync(view, branch, null, false, ct);
    }
}
