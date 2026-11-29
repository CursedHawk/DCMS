using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dcms.PluginSdk.Abstractions;
using Microsoft.AspNetCore.Http;

namespace Dcms.Plugins.LiveChat.Site;

/// <summary>
/// The site widget (#679): <c>widget.js</c>, embedded in this assembly, served at
/// <c>/api/{app}/widget.js</c> with the app's slug and its configured heading, greeting and assistant
/// name appended as the call. Same origin as the page, so no CSP change, and a deploy updates every
/// site at once.
/// </summary>
public static class LiveChatWidget
{
    private static readonly string Script = Load();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static IResult Serve(HttpContext http, PluginInstanceContext? instance)
    {
        if (instance is null)
        {
            return Results.NotFound();
        }
        var defaults = Defaults(instance.Config.RootElement);
        var body = $"{Script}({JsonSerializer.Serialize(instance.Slug)},{JsonSerializer.Serialize(defaults, Web)});\n";
        var etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..32]}\"";

        // Short-lived: a settings change shows on sites within minutes, revalidated by the ETag.
        http.Response.Headers.CacheControl = "public, max-age=300";
        http.Response.Headers.ETag = etag;
        http.Response.Headers.XContentTypeOptions = "nosniff";
        if (http.Request.Headers.IfNoneMatch == etag)
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        return Results.Text(body, "text/javascript; charset=utf-8");
    }

    /// <summary>What the block leaves empty falls back to the app's own settings.</summary>
    internal static Dictionary<string, string> Defaults(JsonElement config)
    {
        var result = new Dictionary<string, string>();
        if (config.ValueKind != JsonValueKind.Object)
        {
            return result;
        }
        foreach (var key in new[] { "heading", "greeting", "botName" })
        {
            if (config.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                && v.GetString() is { Length: > 0 } text)
            {
                result[key] = text.Length > 300 ? text[..300] : text;
            }
        }
        return result;
    }

    private static string Load()
    {
        const string name = "Dcms.Plugins.LiveChat.Site.widget.js";
        using var stream = typeof(LiveChatWidget).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded live chat widget '{name}' not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        // The file ends with the function expression; the call is appended per app.
        return reader.ReadToEnd().TrimEnd().TrimEnd(';');
    }
}
