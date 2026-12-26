using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Caching;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Dcms.ContentApi.Delivery;

/// <summary>
/// Serves the per-tenant OpenAPI document (JSON/YAML) assembled from enabled
/// plugin instances, cached in Redis keyed by a config hash that doubles as the
/// ETag. A change to any instance's slug/config/version yields a new hash, so
/// the cache self-invalidates without explicit eviction.
/// </summary>
public static class OpenApiEndpoints
{
    public static IEndpointRouteBuilder MapOpenApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/openapi.json", async (HttpContext http, ITenantContext tenant, CmsDbContext db,
            PluginInstanceCache instances, OpenApiAssembler assembler, ICacheService cache, CancellationToken ct) =>
        {
            // The ETag is known before the document is: a client that already has it gets its 304
            // without the document (hundreds of KB) ever leaving Redis.
            var built = await BuildAsync(tenant, db, instances, assembler, cache, http.RequestServices,
                etag => NotModified(http, etag), ct);
            if (built is null)
            {
                return Results.NotFound();
            }
            if (built.Value.Gzip is null)
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }
            http.Response.Headers.ETag = built.Value.Etag;
            http.Response.Headers.Vary = "Accept-Encoding";
            if (AcceptsGzip(http))
            {
                http.Response.Headers.ContentEncoding = "gzip";
                return Results.Bytes(built.Value.Gzip, "application/json");
            }
            return Results.Stream(new GZipStream(new MemoryStream(built.Value.Gzip), CompressionMode.Decompress), "application/json");
        });

        // Off unless OpenApi:Yaml asks for it: nothing in DCMS reads the YAML form, and each request for
        // it converts the whole document (up to 10 MB) again, for anyone on a tenant's domain.
        if (app.ServiceProvider.GetRequiredService<IConfiguration>().GetValue("OpenApi:Yaml", false))
        {
            app.MapGet("/api/openapi.yaml", async (HttpContext http, ITenantContext tenant, CmsDbContext db,
                PluginInstanceCache instances, OpenApiAssembler assembler, ICacheService cache, CancellationToken ct) =>
            {
                var built = await BuildAsync(tenant, db, instances, assembler, cache, http.RequestServices, _ => false, ct);
                if (built?.Gzip is null)
                {
                    return Results.NotFound();
                }
                http.Response.Headers.ETag = built.Value.Etag;
                using var json = new StreamReader(new GZipStream(new MemoryStream(built.Value.Gzip), CompressionMode.Decompress), Encoding.UTF8);
                return Results.Text(YamlConverter.JsonToYaml(await json.ReadToEndAsync(ct)), "application/yaml");
            });
        }

        // Lightweight Scalar viewer pointing at the per-tenant JSON spec.
        app.MapGet("/api/openapi", () => Results.Text(ScalarPage, "text/html"));

        return app;
    }

    /// <summary>
    /// The document, gzipped, and its ETag. Kept and served compressed: a tenant at the Dynamic Apps
    /// limits (100 public tables of 200 fields) has a 10 MB document, and caching it as a JSON string
    /// turned every request into tens of megabytes of string copies — content-api ran out of memory
    /// at 640 MB on vps1 (2026-10-12). Compressed it is a few hundred kilobytes.
    /// </summary>
    /// <para><paramref name="fresh"/> is asked with the ETag first; when it says the caller already has
    /// that document, the result carries no bytes.</para>
    private static async Task<(byte[]? Gzip, string Etag)?> BuildAsync(
        ITenantContext tenant, CmsDbContext db, PluginInstanceCache cachedInstances, OpenApiAssembler assembler,
        ICacheService cache, IServiceProvider services, Func<string, bool> fresh, CancellationToken ct)
    {
        if (tenant.TenantId is not { } tenantId)
        {
            return null;
        }

        var enabled = await cachedInstances.EnabledAsync(tenantId, db, ct);
        var instances = enabled.Rows;

        // Part of the key, not just the document: the tag index appears in the spec
        // the moment a tenant publishes its first tag, and a key that ignored it
        // would serve the pre-tag document for another 24 hours.
        var tagging = await TagDeliveryEndpoints.HasTagsAsync(
            tenantId, db, cache, services.GetRequiredService<IPluginCatalog>().TagFields(), ct);
        var contexts = enabled.Contexts.OrderBy(c => c.Slug, StringComparer.Ordinal).ToList();

        // A plugin whose API is runtime data (a published Dynamic Apps model) says so through
        // its API version; without it a publish would keep serving the old document for a day.
        var versions = await assembler.ApiVersionsAsync(contexts, services, ct);
        var hash = PluginInstanceFingerprint.Of(instances) + (tagging ? "t" : "")
                   + (versions.Length > 0 ? PluginInstanceFingerprint.Hash(versions)[..12] : "");
        if (fresh(Quote(hash)))
        {
            return (null, Quote(hash));
        }
        var cacheKey = $"t:{tenantId}:openapi.gz:{hash}";
        var cached = await cache.GetAsync<byte[]>(cacheKey, ct);
        if (cached is not null)
        {
            return (cached, Quote(hash));
        }

        var doc = await assembler.BuildAsync(tenant.TenantSlug ?? tenantId.ToString(), contexts, services, tagging: tagging, ct: ct);
        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        await using (var writer = new Utf8JsonWriter(gzip))
        {
            doc.WriteTo(writer);
        }
        var compressed = buffer.ToArray();
        await cache.SetAsync(cacheKey, compressed, TimeSpan.FromHours(24), ct);
        return (compressed, Quote(hash));
    }

    private static bool AcceptsGzip(HttpContext http) =>
        http.Request.GetTypedHeaders().AcceptEncoding.Any(e =>
            string.Equals(e.Value.Value, "gzip", StringComparison.OrdinalIgnoreCase) && (e.Quality ?? 1) > 0);

    private static string Quote(string hash) => $"\"{hash}\"";

    private static bool NotModified(HttpContext http, string etag)
        => http.Request.Headers.IfNoneMatch.ToString() is { Length: > 0 } inm && inm == etag;

    // One exact file, checked by the browser: this runs on the site's own origin, next to its visitors'
    // tokens. A new version needs its own checksum: openssl dgst -sha384 -binary standalone.js | base64 -w0
    private const string ScalarPage = """
        <!doctype html><html><head><meta charset="utf-8"/><title>API Reference</title></head>
        <body><script id="api-reference" data-url="/api/openapi.json"></script>
        <script src="https://cdn.jsdelivr.net/npm/@scalar/api-reference@1.89.0/dist/browser/standalone.js" integrity="sha384-xe2T/vWpnA8/GyHv6E94/qAF/Ajwj9UzVI2Q5fRon0voFzu5RRIIc+3+XDsFp5zB" crossorigin="anonymous"></script></body></html>
        """;
}
