using System.Reflection;

namespace Dcms.SiteHost.Runtime;

/// <summary>
/// The Mode A client hydration script, embedded at build time and loaded once.
/// Served to every Mode A site at /_dcms/hydrate.js, whatever its build was made with: a fix in it
/// reaches a site nobody publishes again. The prerendered pages reference it to populate
/// data-bound placeholders.
/// </summary>
public static class HydrateRuntime
{
    public static byte[] Bytes { get; } = Load();

    private static byte[] Load()
    {
        var assembly = typeof(HydrateRuntime).Assembly;
        const string name = "Dcms.SiteHost.Runtime.hydrate.js";
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(
                $"Embedded hydration runtime '{name}' not found. Available: {string.Join(", ", assembly.GetManifestResourceNames())}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
