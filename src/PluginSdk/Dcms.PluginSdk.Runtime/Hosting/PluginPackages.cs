using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Dcms.PluginSdk.Abstractions;

namespace Dcms.PluginSdk.Runtime.Hosting;

/// <summary>
/// A plugin version as one package (ADR 0047): what a service loads, beside the version it runs
/// itself, for apps pinned to an older major. A zip of the plugin's own assemblies plus
/// <c>dcms-plugin.json</c>, built so the same files always give the same bytes and hash.
///
/// <para><b>What is the plugin's own.</b> A built-in plugin's package holds its assembly and the
/// <c>Dcms.Plugins.*</c> helpers it references (not their <c>.Api</c>). Everything else -- the
/// SDK, the shared libraries, every <c>.Api</c>, third-party packages -- is the host's, so
/// contract types stay the same <see cref="Type"/> across versions. An installed plugin's package
/// is its whole folder: its own third-party dependencies are not the host's.</para>
/// </summary>
public static class PluginPackages
{
    public const string ManifestFile = "dcms-plugin.json";

    /// <summary>Beside the binaries: the built-in plugins' admin bundles, one folder per plugin assembly.</summary>
    public const string AdminBundles = "plugin-admin";

    /// <summary>The fields of <see cref="ManifestFile"/>.</summary>
    public sealed record PackageManifest(string Id, string Version, string Assembly, string Type, int SdkMajor);

    /// <summary>An assembly a built-in plugin version carries itself rather than taking the host's.</summary>
    public static bool IsPrivate(string assemblyName) =>
        assemblyName.StartsWith("Dcms.Plugins.", StringComparison.Ordinal) && !assemblyName.EndsWith(".Api", StringComparison.Ordinal);

    public static byte[] Build(IPlugin plugin, bool installed)
    {
        var assembly = plugin.GetType().Assembly;
        var folder = Path.GetDirectoryName(assembly.Location)
                     ?? throw new InvalidOperationException($"Plugin '{plugin.Manifest.Id}' has no assembly file to package.");
        // Entry name -> file. A built-in plugin's screens are its bundle from the plugin-admin-bundles
        // CI job (plugin-admin/{assembly}/ beside the binaries), packed as admin/ like an installed one's.
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (installed)
        {
            foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            {
                files[Path.GetRelativePath(folder, file).Replace('\\', '/')] = file;
            }
        }
        else
        {
            foreach (var own in OwnAssemblies(assembly))
            {
                files[Path.GetFileName(own.Location)] = own.Location;
            }
            var bundle = Path.Combine(folder, AdminBundles, assembly.GetName().Name!);
            if (Directory.Exists(bundle))
            {
                foreach (var file in Directory.GetFiles(bundle, "*", SearchOption.AllDirectories))
                {
                    files["admin/" + Path.GetRelativePath(bundle, file).Replace('\\', '/')] = file;
                }
            }
        }
        var manifest = new PackageManifest(plugin.Manifest.Id, plugin.Manifest.Version, Path.GetFileName(assembly.Location),
            plugin.GetType().FullName!, PluginLoader.SdkMajor);

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            // Fixed order and time: the hash depends on the files only.
            var stamp = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            foreach (var (name, path) in files.Where(f => f.Key != ManifestFile))
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = stamp;
                using var target = entry.Open();
                using var source = File.OpenRead(path);
                source.CopyTo(target);
            }
            var meta = zip.CreateEntry(ManifestFile, CompressionLevel.Optimal);
            meta.LastWriteTime = stamp;
            using var stream = meta.Open();
            JsonSerializer.Serialize(stream, manifest);
        }
        return buffer.ToArray();
    }

    public static string Sha256(byte[] package) => Convert.ToHexStringLower(SHA256.HashData(package));

    /// <summary>The plugin's assembly and, transitively, the private helpers it references.</summary>
    private static IEnumerable<Assembly> OwnAssemblies(Assembly root)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.GetName().Name! };
        var queue = new Queue<Assembly>([root]);
        while (queue.TryDequeue(out var assembly))
        {
            yield return assembly;
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name is { } name && IsPrivate(name) && seen.Add(name))
                {
                    queue.Enqueue(Assembly.Load(reference));
                }
            }
        }
    }
}
