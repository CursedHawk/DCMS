using Dcms.Shared.Storage;
using Microsoft.Extensions.Options;
using Dcms.Shared.Sites;

namespace Dcms.SiteHost;

/// <summary>
/// Serves a tenant site's static build artifacts from MinIO, resolving the
/// active build from the request Host. Unknown paths fall back to index.html
/// (SPA-style). /api and /hub are handled separately by the YARP proxy.
/// </summary>
public static class SiteHostEndpoints
{
    public static IEndpointRouteBuilder MapSiteHost(this IEndpointRouteBuilder app)
    {
        app.MapGet("/{**path}", async (
            string? path, HttpContext http, DomainResolver resolver, SiteArtifactCache cache,
            IObjectStorage storage, IOptions<StorageOptions> storageOptions, CancellationToken ct) =>
        {
            var route = await resolver.ResolveAsync(http.Request.Host.Value ?? string.Empty, ct);
            if (route is null)
            {
                return Results.NotFound("No site is published for this domain.");
            }
            // The sitemap's source names every page, gated ones too; only sitemap.xml is public (#343).
            if (string.Equals(path, Dcms.Shared.Data.Sites.SitemapPages.Key, StringComparison.OrdinalIgnoreCase))
            {
                return Results.NotFound();
            }
            // The build log lies beside the files and is for the site's authors. By its ending, however the path before it is spelled.
            if (path?.EndsWith(Dcms.Shared.Data.Sites.SiteBuild.LogFile, StringComparison.OrdinalIgnoreCase) == true)
            {
                return Results.NotFound();
            }
            // A branch's domain is a working copy of the site, not the site (#277).
            if (!route.Indexable)
            {
                http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            }
            // A page its people keep out of search engines (#648): what an engine finds by a link stays out too.
            else if (route.Search.Excludes("/" + path))
            {
                http.Response.Headers["X-Robots-Tag"] = "noindex";
            }
            var prerendered = route.RenderMode == Dcms.Shared.Data.Sites.SiteRenderMode.StaticPrerender;
            if (prerendered && path == "_dcms/hydrate.js")
            {
                http.Response.Headers.CacheControl = "public, max-age=60";
                return Results.Bytes(Runtime.HydrateRuntime.Bytes, "text/javascript; charset=utf-8");
            }
            return await ServeAsync(http, path, route.ArtifactPrefix, cache, storage, storageOptions.Value.SitesBucket, ct,
                everyPageIsAFile: prerendered);
        });

        return app;
    }

    /// <summary>
    /// The artifacts that could answer this request, most specific first.
    ///
    /// The second candidate is what makes a detail page work. A Mode A site can
    /// publish one page for a whole collection — <c>/events/:slug</c>, built to
    /// <c>events_@.html</c> — whose components read the last URL segment to know
    /// which item to show. So <c>/events/summer-party</c> asks for its own page
    /// first (an author may well have published a real one), then for the
    /// wildcard page that serves every event. Only if neither exists does the
    /// SPA-style index.html fallback apply, as before.
    ///
    /// Mirrors StaticSiteAssembler.FileNameFor — a change to one belongs in both,
    /// or the host asks for a file name the build never wrote. And the edge's site
    /// gates (SiteGateRules.PageOf) map a flat <c>a_b.html</c> back to <c>/a/b</c> so a
    /// page's rule cannot be dodged by asking for its file: change that too.
    /// </summary>
    /// <summary>
    /// Serves one path of a resolved build. Small files come from <see cref="SiteArtifactCache"/>;
    /// large ones, and any Range request, stream from storage as before -- still skipping the
    /// candidate lookups, since the cache already knows which object the path is.
    /// </summary>
    internal static async Task<IResult> ServeAsync(
        HttpContext http, string? path, string artifactPrefix, SiteArtifactCache cache,
        IObjectStorage storage, string bucket, CancellationToken ct, bool everyPageIsAFile = false)
    {
        var candidates = CandidatesFor(path);
        var isAsset = !string.IsNullOrWhiteSpace(path) && Path.HasExtension(path);
        var entry = await cache.GetAsync(storage, bucket, artifactPrefix, path ?? string.Empty, candidates, indexFallback: !isAsset, ct);
        if (entry.Key is null)
        {
            return Results.NotFound();
        }
        // A single-page app routes the path itself. A prerendered site has a file for every page it has, so
        // the home page standing in for a missing one says so: search engines would list it as a copy.
        if (everyPageIsAFile && !candidates.Contains(entry.Key[(artifactPrefix.Length + 1)..]))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
        }

        var contentType = StaticSiteFiles.ContentTypeFor(candidates[0]);
        http.Response.Headers.CacheControl = "public, max-age=60";
        if (entry.Body is not { } body || !string.IsNullOrEmpty(http.Request.Headers.Range))
        {
            return await ObjectStreaming.WriteObjectAsync(http, storage, bucket, entry.Key, contentType, ct);
        }

        http.Response.Headers.AcceptRanges = "bytes";
        http.Response.ContentType = contentType;
        http.Response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(http.Request.Method))
        {
            await http.Response.Body.WriteAsync(body, ct);
        }
        return Results.Empty;
    }

    internal static IReadOnlyList<string> CandidatesFor(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return ["index.html"];
        }
        // Static asset with an extension → serve as-is; otherwise treat as a page route.
        if (Path.HasExtension(path))
        {
            return [path];
        }

        var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return ["index.html"];
        }

        var exact = $"{string.Join('_', segments)}.html";
        // Only the last segment is wildcarded: a detail route names one item, and
        // matching further up would let /a/b/c quietly render /a's item page.
        var wildcard = $"{string.Join('_', segments[..^1].Append("@"))}.html";
        return exact == wildcard ? [exact] : [exact, wildcard];
    }

}
