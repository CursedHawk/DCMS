using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Security;

namespace Dcms.PluginSdk.Runtime.Platform;

/// <summary><c>?render=html</c>: an item's Markdown fields as HTML, for clients that put them on a page.</summary>
public static class RenderedContent
{
    /// <summary>
    /// What turns an item's data into the form asked for; null when that is the data as it is, because
    /// nobody asked or the content type has no Markdown field.
    /// </summary>
    public static Func<JsonElement, JsonElement>? For(string? render, PluginManifest? plugin, string contentType)
    {
        if (!string.Equals(render, "html", StringComparison.OrdinalIgnoreCase)) return null;
        var fields = plugin?.ContentTypes.FirstOrDefault(t => t.Name == contentType)?.Fields
            .Where(f => f.Type == ContentFieldType.Markdown).Select(f => f.Name).ToList();
        return fields is not { Count: > 0 } ? null : data => Render(data, fields);
    }

    private static JsonElement Render(JsonElement data, List<string> fields)
    {
        if (data.ValueKind != JsonValueKind.Object) return data;
        var item = JsonObject.Create(data)!;
        foreach (var field in fields)
        {
            if (item[field] is JsonValue value && value.TryGetValue<string>(out var markdown)) item[field] = MarkdownHtml.Render(markdown);
        }
        return JsonSerializer.SerializeToElement(item);
    }
}
