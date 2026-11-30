using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dcms.PluginSdk.Abstractions;
using Microsoft.AspNetCore.Http;

namespace Dcms.Plugins.Chat.Site;

/// <summary>
/// The site client (ADR 0038): <c>chat.js</c>, embedded in this assembly, served at
/// <c>/api/{app}/chat.js</c> with the app's slug and name appended as the call. Same origin as the
/// page, so no CSP change, and a deploy updates every site at once.
/// </summary>
public static class ChatClient
{
    private static readonly string Script = Load();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static IResult Serve(HttpContext http, PluginInstanceContext? instance)
    {
        if (instance is null)
        {
            return Results.NotFound();
        }
        var defaults = new { title = instance.Name.Length > 100 ? instance.Name[..100] : instance.Name };
        var body = $"{Script}({JsonSerializer.Serialize(instance.Slug)},{JsonSerializer.Serialize(defaults, Web)});\n";
        var etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..32]}\"";

        http.Response.Headers.CacheControl = "public, max-age=300";
        http.Response.Headers.ETag = etag;
        http.Response.Headers.XContentTypeOptions = "nosniff";
        if (http.Request.Headers.IfNoneMatch == etag)
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        return Results.Text(body, "text/javascript; charset=utf-8");
    }

    private static string Load()
    {
        const string name = "Dcms.Plugins.Chat.Site.chat.js";
        using var stream = typeof(ChatClient).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded chat client '{name}' not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        // The file ends with the function expression; the call is appended per app.
        return reader.ReadToEnd().TrimEnd().TrimEnd(';');
    }
}
