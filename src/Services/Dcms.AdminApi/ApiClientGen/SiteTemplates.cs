using System.Text;

namespace Dcms.AdminApi.ApiClientGen;

/// <summary>
/// The starter templates a new Mode B site can begin from, embedded from
/// <c>packages/site-template-react</c> and <c>packages/site-template-angular</c>.
///
/// <para>A materialised site is three layers, later winning: <c>shared/</c> (index.html, Vite and
/// TypeScript config, the API client instance), the template's own files (its pages, styles,
/// <c>package.json</c> and <c>AGENTS.md</c>), and the <see cref="GeneratedLayer"/> for this tenant.
/// Every template is a complete project the site builder can install and build, and every one
/// carries the generated client, so there is no longer a starter choice that produces a site which
/// cannot build or cannot reach its own content.</para>
///
/// <para><c>shared/src/api/</c> in the package is a <i>fixture</i>: real emitter output for a
/// sample tenant, committed so the package's typecheck proves the templates compile against what the
/// generator really writes. It is never shipped — the tenant's own layer replaces it — which is why
/// it is not embedded.</para>
/// </summary>
public static class SiteTemplates
{
    /// <summary>What the Angular starter has in common with React's content template: nothing in them is React's.</summary>
    private static readonly string[] AngularShares =
    [
        "shared/src/lib/api.ts", "shared/src/styles/base.css", "shared/src/styles/tokens.css",
        "templates/content/src/lib/content.ts", "templates/content/src/site.ts", "templates/content/src/styles.css",
    ];

    /// <summary>The framework-free part of <c>src/dcms/</c>.</summary>
    private static readonly string[] SharedRuntime = ["src/dcms/analytics.ts", "src/dcms/access-core.ts"];

    private const string Prefix = "Dcms.AdminApi.SiteTemplates/";

    /// <summary>In the order the editor offers them. <c>visual</c> is the Mode D scaffold (ADR 0020).</summary>
    public static readonly IReadOnlyList<string> Ids = ["blank", "content", "landing", AngularId, VisualId];

    /// <summary>The Angular starter: the content site, as an Angular CLI project (ADR 0052).</summary>
    public const string AngularId = "angular";

    /// <summary>The Mode D site: a Vite app that renders <c>dcms/**.json</c> with the component runtime.</summary>
    public const string VisualId = "visual";

    public static bool Exists(string? id) => id is not null && Ids.Contains(id, StringComparer.Ordinal);

    /// <summary>Which generated layer a template is written against.</summary>
    public static SiteFramework FrameworkOf(string id) => id == AngularId ? SiteFramework.Angular : SiteFramework.React;

    /// <summary>A whole new site: shared files, then the template, then the tenant's generated layer (for the template's framework).</summary>
    public static IReadOnlyDictionary<string, string> Materialize(string id, GeneratedFiles generated)
    {
        if (!Exists(id))
        {
            throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown site template.");
        }

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var angular = id == AngularId;
        foreach (var (path, content) in angular ? AngularShares.Select(ReadShared) : Read("shared/"))
        {
            files[path] = content;
        }
        foreach (var (path, content) in Read(angular ? "angular/" : $"templates/{id}/"))
        {
            files[path] = content;
        }
        foreach (var (path, content) in generated.Files)
        {
            files[path] = content;
        }
        if (id == VisualId)
        {
            foreach (var (path, content) in SiteRuntimeLayer.Files.Files)
            {
                files[path] = content;
            }
        }
        return files;
    }

    /// <summary>
    /// A downloadable copy for local development: the content template, plus a <c>.env</c> that
    /// points at the tenant's domain.
    ///
    /// <para>Only the download gets one. A site built by DCMS is served from that same domain and
    /// reaches its API same-origin; writing the absolute URL into its repository would make the
    /// published bundle call itself cross-origin, and break the day the domain changes.</para>
    /// </summary>
    public static byte[] BuildDownload(TenantApiSnapshot api, GeneratedFiles generated)
    {
        var files = new Dictionary<string, string>(Materialize("content", generated), StringComparer.Ordinal)
        {
            [".env"] = new StringBuilder()
                .Append("VITE_API_BASE_URL=").Append((api.Servers.Count > 0 ? api.Servers[0] : string.Empty)).Append('\n')
                .ToString(),
        };
        return PackageIo.Zip(files);
    }

    /// <summary>The analytics and consent runtime every site ships under <c>src/dcms/</c>.</summary>
    internal static IEnumerable<(string Path, string Content)> DcmsRuntime(SiteFramework framework)
    {
        var react = Read("shared/").Where(f => f.Path.StartsWith("src/dcms/", StringComparison.Ordinal));
        return framework == SiteFramework.React
            ? react
            : react.Where(f => SharedRuntime.Contains(f.Path)).Concat(Read("angular/").Where(f => f.Path.StartsWith("src/dcms/", StringComparison.Ordinal)));
    }

    /// <summary>A file of the React package, at the path it has in a site.</summary>
    private static (string Path, string Content) ReadShared(string name) =>
        (name[name.IndexOf("src/", StringComparison.Ordinal)..], PackageIo.ReadEmbedded(Prefix + name));

    private static IEnumerable<(string Path, string Content)> Read(string folder)
    {
        var prefix = Prefix + folder;
        foreach (var name in PackageIo.EmbeddedNames(prefix).Order(StringComparer.Ordinal))
        {
            yield return (name[prefix.Length..].Replace('\\', '/'), PackageIo.ReadEmbedded(name));
        }
    }
}
