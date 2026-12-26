using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime.Hosting;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Storage;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dcms.PluginSdk.Runtime.Versions;

/// <summary>
/// One plugin build an app runs (ADR 0047): the compiled-in current one, or an older major loaded
/// from its released package beside it, with a service container of its own.
/// </summary>
public sealed class PluginVersionRuntime
{
    internal PluginVersionRuntime(IPlugin plugin, string version, IServiceProvider? services, string? folder = null)
    {
        Plugin = plugin;
        Version = version;
        Services = services;
        Folder = folder;
    }

    /// <summary>Where an older build's package was unpacked (its <c>admin/</c> screens among it); null for the current build.</summary>
    public string? Folder { get; }

    public IPlugin Plugin { get; }

    public string Version { get; }

    /// <summary>The older build's own container; null for the current build, which is the host's.</summary>
    public IServiceProvider? Services { get; }

    public bool IsCurrent => Services is null;

    private readonly ConcurrentDictionary<bool, IReadOnlyList<RouteEndpoint>> _routes = new();

    /// <summary>The build's instance routes for one plane, built on first use (see <see cref="PluginVersionRouting"/>).</summary>
    internal IReadOnlyList<RouteEndpoint> Routes(bool admin, Func<IReadOnlyList<RouteEndpoint>> build) => _routes.GetOrAdd(admin, _ => build());
}

/// <summary>Thrown for an app whose version cannot be loaded: its requests answer 503, nothing else is affected.</summary>
public sealed class PluginVersionUnavailableException(string pluginId, string version, string reason)
    : Exception($"Plugin '{pluginId}' {version} is unavailable: {reason}")
{
    public string PluginId { get; } = pluginId;
    public string Version { get; } = version;
}

/// <summary>
/// Which build serves an app (ADR 0047). The current major runs the compiled-in build; an app
/// pinned to an older major gets the newest released build of that major, downloaded once,
/// checked against its recorded hash and loaded into its own load context. A build that cannot be
/// had fails only its own apps, and is tried again after a minute.
///
/// <para>Off (<c>Plugins:SideBySide</c> false, the default until upgrades exist) every app runs
/// the current build, as before versions.</para>
/// </summary>
public sealed class PluginVersionHost(
    PluginRegistry registry, PluginHost host, IServiceProvider root, PluginHostServices hostServices,
    IConfiguration configuration, ILogger<PluginVersionHost> logger)
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<(string Plugin, int Major), Lazy<Task<PluginVersionRuntime>>> _loaded = new();
    private readonly ConcurrentDictionary<(string Plugin, int Major), DateTimeOffset> _failedAt = new();

    public bool SideBySide => configuration.GetValue("Plugins:SideBySide", false);

    /// <summary>The older builds loaded so far.</summary>
    public IReadOnlyList<PluginVersionRuntime> Loaded =>
        _loaded.Values.Where(l => l.IsValueCreated && l.Value.IsCompletedSuccessfully).Select(l => l.Value.Result).ToList();

    private string CacheDirectory => configuration["Plugins:VersionCache"] is { Length: > 0 } dir
        ? dir
        : Path.Combine(Path.GetTempPath(), "dcms-plugin-versions");

    /// <summary>
    /// A directory only this process's user can use (0700): created so, or made so -- which fails,
    /// and so refuses the load, when another user owns it.
    /// </summary>
    private string PrivateDirectory(string path)
    {
        PrivateDirectoryOf(CacheDirectory);
        foreach (var dir in new[] { Path.GetDirectoryName(path)!, path }.Where(d => d.StartsWith(CacheDirectory, StringComparison.Ordinal)))
        {
            PrivateDirectoryOf(dir);
        }
        return path;
    }

    private static void PrivateDirectoryOf(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return;
        }
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(dir, owner);
        File.SetUnixFileMode(dir, owner);
    }

    /// <summary>The current build of <paramref name="pluginId"/>.</summary>
    public PluginVersionRuntime Current(string pluginId) =>
        _current.GetOrAdd(pluginId, id => new PluginVersionRuntime(
            registry.FindPlugin(id) ?? throw new InvalidOperationException($"Unknown plugin '{id}'."),
            registry.Find(id)!.Version, services: null));

    private readonly ConcurrentDictionary<string, PluginVersionRuntime> _current = new(StringComparer.Ordinal);

    /// <summary>True when the app runs the compiled-in build: no load needed.</summary>
    public bool RunsCurrent(PluginInstanceContext instance) => RunsCurrent(instance.PluginId, instance.PluginVersion);

    /// <inheritdoc cref="RunsCurrent(PluginInstanceContext)"/>
    public bool RunsCurrent(string pluginId, string? pinned) => !SideBySide || OlderMajor(pluginId, pinned) is null;

    /// <summary>The build serving <paramref name="instance"/>; throws <see cref="PluginVersionUnavailableException"/> when it cannot be had.</summary>
    public Task<PluginVersionRuntime> ForAsync(PluginInstanceContext instance, CancellationToken ct) =>
        ForAsync(instance.PluginId, instance.PluginVersion, ct);

    /// <inheritdoc cref="ForAsync(PluginInstanceContext, CancellationToken)"/>
    public async Task<PluginVersionRuntime> ForAsync(string pluginId, string? pinned, CancellationToken ct)
    {
        if (OlderMajor(pluginId, pinned) is not { } major || !SideBySide)
        {
            return Current(pluginId);
        }
        var key = (pluginId, major);
        if (_failedAt.TryGetValue(key, out var failed) && DateTimeOffset.UtcNow - failed < RetryAfter)
        {
            throw new PluginVersionUnavailableException(pluginId, pinned!, "it failed to load; retrying shortly");
        }
        var lazy = _loaded.GetOrAdd(key, k => new Lazy<Task<PluginVersionRuntime>>(() => LoadAsync(k.Plugin, k.Major)));
        try
        {
            return await lazy.Value.WaitAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _loaded.TryRemove(new KeyValuePair<(string, int), Lazy<Task<PluginVersionRuntime>>>(key, lazy));
            _failedAt[key] = DateTimeOffset.UtcNow;
            logger.LogError(ex, "Plugin {Plugin} major {Major} could not be loaded; its apps answer 503.", pluginId, major);
            throw ex as PluginVersionUnavailableException
                  ?? new PluginVersionUnavailableException(pluginId, pinned!, ex.Message);
        }
    }

    /// <summary>The build for synchronous callers (contract resolution); loads on first use.</summary>
    public PluginVersionRuntime For(PluginInstanceContext instance) =>
        RunsCurrent(instance) ? Current(instance.PluginId) : ForAsync(instance, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>The app's major when it is older than the one running here; null when the current build serves it.</summary>
    private int? OlderMajor(string pluginId, string? pinned)
    {
        if (pinned is null || !PluginVersions.TryParse(pinned, out var v)
            || registry.Find(pluginId) is not { } manifest)
        {
            return null;
        }
        // A newer pin than this build (a deploy rolled back) runs the current build: the newest there is.
        return v.Major < PluginVersions.Major(manifest.Version) ? v.Major : null;
    }

    private async Task<PluginVersionRuntime> LoadAsync(string pluginId, int major)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var release = (await db.PluginReleases.AsNoTracking()
                .Where(r => r.PluginId == pluginId && r.Major == major)
                .ToListAsync())
            .OrderByDescending(r => r.Minor).ThenByDescending(r => r.Patch)
            .FirstOrDefault()
            ?? throw new PluginVersionUnavailableException(pluginId, $"{major}.x", "no release of it was recorded on this platform");

        // Only the package is cached, and it is checked against its recorded hash on every load: the
        // code that runs is unpacked from those checked bytes into a folder of this process's own.
        var cache = PrivateDirectory(Path.Combine(CacheDirectory, pluginId));
        var zip = Path.Combine(cache, $"{release.Version}-{release.Sha256[..12]}.zip");
        var bytes = File.Exists(zip) ? await File.ReadAllBytesAsync(zip) : null;
        if (bytes is null || PluginPackages.Sha256(bytes) != release.Sha256)
        {
            var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
            var bucket = scope.ServiceProvider.GetRequiredService<IOptions<StorageOptions>>().Value.PluginsBucket;
            await using var download = await storage.GetAsync(bucket, release.ObjectKey);
            using var buffer = new MemoryStream();
            await download.CopyToAsync(buffer);
            bytes = buffer.ToArray();
            if (PluginPackages.Sha256(bytes) != release.Sha256)
            {
                throw new PluginVersionUnavailableException(pluginId, release.Version, "its package does not match the recorded hash");
            }
            var part = zip + ".part-" + Guid.NewGuid().ToString("N")[..8];
            await File.WriteAllBytesAsync(part, bytes);
            File.Move(part, zip, overwrite: true);
        }
        var folder = PrivateDirectory(Path.Combine(CacheDirectory, "run", $"{pluginId}-{release.Version}-{Guid.NewGuid():N}"));
        await ZipFile.ExtractToDirectoryAsync(new MemoryStream(bytes), folder);

        var package = JsonSerializer.Deserialize<PluginPackages.PackageManifest>(
            await File.ReadAllTextAsync(Path.Combine(folder, PluginPackages.ManifestFile)))!;
        if (package.Id != pluginId || package.SdkMajor != PluginLoader.SdkMajor)
        {
            throw new PluginVersionUnavailableException(pluginId, release.Version,
                $"its package is {package.Id} for SDK {package.SdkMajor}; this host runs SDK {PluginLoader.SdkMajor}");
        }
        var context = new PluginVersionLoadContext(folder, $"plugin:{pluginId}@{release.Version}");
        var assembly = context.LoadFromAssemblyPath(Path.Combine(folder, package.Assembly));
        var type = assembly.GetType(package.Type, throwOnError: true)!;
        var plugin = (IPlugin)Activator.CreateInstance(type)!;
        var services = PluginVersionServices.Build(hostServices.Services, root, plugin, host);
        logger.LogInformation("Plugin {Plugin} {Version} loaded beside {Current}.", pluginId, release.Version, registry.Find(pluginId)!.Version);
        return new PluginVersionRuntime(plugin, release.Version, services, folder);
    }
}

/// <summary>
/// Loads an older build's own assemblies from its package; everything the host has (the SDK,
/// every <c>.Api</c>, the shared libraries) stays the host's, so contract types are one type.
/// </summary>
internal sealed class PluginVersionLoadContext(string folder, string name) : AssemblyLoadContext(name)
{
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not { } simple) return null;
        var path = Path.Combine(folder, simple + ".dll");
        if (!File.Exists(path)) return null;
        return PluginPackages.IsPrivate(simple) || !PluginLoader.HostHas(simple) ? LoadFromAssemblyPath(path) : null;
    }
}

/// <summary>Older versions of operator-installed plugins found beside the newest (<c>{id}@{version}</c> folders): released, never run as current.</summary>
public sealed class InstalledPluginVersions(IReadOnlyList<IPlugin> older)
{
    public IReadOnlyList<IPlugin> Older { get; } = older;
}

/// <summary>The host's service registrations, kept so an older build's container can forward to them.</summary>
public sealed class PluginHostServices(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;
}

/// <summary>
/// The host scope an older build's scope forwards scoped services to: the request's or the job's,
/// so the tenant, the environment and the plugin context are the ones in force.
/// </summary>
public sealed class PluginVersionScope
{
    public IServiceProvider? Host { get; set; }
}

/// <summary>
/// The older builds' scopes opened within one host scope, one per build, disposed with it.
/// </summary>
public sealed class PluginVersionScopes(IServiceProvider hostScope) : IDisposable
{
    private readonly Dictionary<PluginVersionRuntime, IServiceScope> _scopes = [];

    /// <summary>The services <paramref name="runtime"/> resolves from in this scope: the host's own for the current build.</summary>
    public IServiceProvider For(PluginVersionRuntime runtime)
    {
        if (runtime.Services is null) return hostScope;
        lock (_scopes)
        {
            if (!_scopes.TryGetValue(runtime, out var scope))
            {
                scope = runtime.Services.CreateScope();
                scope.ServiceProvider.GetRequiredService<PluginVersionScope>().Host = hostScope;
                _scopes[runtime] = scope;
            }
            return scope.ServiceProvider;
        }
    }

    public void Dispose()
    {
        lock (_scopes)
        {
            foreach (var scope in _scopes.Values) scope.Dispose();
            _scopes.Clear();
        }
    }
}

/// <summary>
/// An older build's container: every host registration forwarded to the host (singletons to the
/// root, the rest to the host scope in force), then the build's own <c>ConfigureServices</c>,
/// whose registrations win. What it registers for the host itself -- hosted services, request
/// gates, configuration kinds -- stays in here and is never used: the current build provides them.
/// </summary>
internal static class PluginVersionServices
{
    public static IServiceProvider Build(IServiceCollection hostServices, IServiceProvider root, IPlugin plugin, PluginHost host)
    {
        IServiceCollection child = new ServiceCollection();
        foreach (var group in hostServices.ToList().GroupBy(d => (d.ServiceType, d.ServiceKey)))
        {
            var count = group.Count();
            var index = 0;
            foreach (var descriptor in group)
            {
                var i = index++;
                if (descriptor.ServiceType.IsGenericTypeDefinition)
                {
                    child.Add(descriptor); // open generics are closed in here, over forwarded services
                    continue;
                }
                var type = descriptor.ServiceType;
                var singleton = descriptor.Lifetime == ServiceLifetime.Singleton;
                if (descriptor.IsKeyedService)
                {
                    child.Add(new ServiceDescriptor(type, descriptor.ServiceKey, (sp, key) =>
                        Nth(singleton ? root : HostScope(sp, root), type, key, i, count)!, descriptor.Lifetime));
                }
                else
                {
                    child.Add(new ServiceDescriptor(type, sp =>
                        Nth(singleton ? root : HostScope(sp, root), type, null, i, count)!, descriptor.Lifetime));
                }
            }
        }
        child.AddScoped<PluginVersionScope>();
        plugin.ConfigureServices(child, host);
        return child.BuildServiceProvider();
    }

    private static IServiceProvider HostScope(IServiceProvider child, IServiceProvider root) =>
        child.GetService<PluginVersionScope>()?.Host ?? root;

    private static object? Nth(IServiceProvider provider, Type type, object? key, int index, int count)
    {
        if (key is not null)
        {
            return count == 1 ? provider.GetKeyedService(type, key) : provider.GetKeyedServices(type, key).ElementAt(index);
        }
        return count == 1 ? provider.GetService(type) : provider.GetServices(type).ElementAt(index);
    }
}
