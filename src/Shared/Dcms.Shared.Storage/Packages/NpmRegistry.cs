using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dcms.Shared.Storage.Packages;

/// <param name="Weekly">Downloads in the last week.</param>
/// <param name="Published">When <paramref name="Version"/>, the latest, was published.</param>
public sealed record FoundPackage(string Name, string Version, string? Description, long? Weekly, DateTimeOffset? Published, string? License);

/// <summary>The public npm registry's own metadata. Everything it answers was written by strangers: data, never markup.</summary>
public sealed partial class NpmRegistry(IHttpClientFactory http)
{
    [GeneratedRegex(@"^(?:@[a-z0-9-~][a-z0-9-._~]*/)?[a-z0-9-~][a-z0-9-._~]*$")]
    private static partial Regex Name();

    // No ':', '/', '#' or '@': that is how git, URL, file and alias specifiers are written.
    [GeneratedRegex(@"^[0-9A-Za-z.+\-^~<>=|* ]{1,100}$")]
    private static partial Regex Spec();

    public static bool IsName(string? name) => name is { Length: > 0 and <= 214 } && Name().IsMatch(name);

    /// <summary>A version, a range or a tag.</summary>
    public static bool IsSpec(string? spec) => spec is not null && Spec().IsMatch(spec) && !string.IsNullOrWhiteSpace(spec);

    public async Task<IReadOnlyList<FoundPackage>> SearchAsync(string query, CancellationToken ct, int size = 10)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 214) return [];
        var found = await Client().GetFromJsonAsync<JsonObject>($"{NpmLock.Registry}-/v1/search?text={Uri.EscapeDataString(query)}&size={size}", ct);
        return (found?["objects"] as JsonArray ?? []).Select(o => (Entry: o, Package: o?["package"]))
            .Where(o => o.Package?["name"] is not null && o.Package["version"] is not null)
            .Select(o => new FoundPackage(
                (string)o.Package!["name"]!, (string)o.Package["version"]!,
                (string?)o.Package["description"] is { } d ? d[..Math.Min(200, d.Length)] : null,
                (long?)o.Entry!["downloads"]?["weekly"],
                DateTimeOffset.TryParse((string?)o.Package["date"], out var date) ? date : null,
                o.Package["license"] is JsonValue license && license.TryGetValue<string>(out var id) ? id : null))
            .ToList();
    }

    /// <summary>One published version's package.json; null when there is no such package or version.</summary>
    public async Task<JsonObject?> ManifestAsync(string name, string version, CancellationToken ct)
    {
        using var response = await Client().GetAsync($"{Url(name)}/{Uri.EscapeDataString(version)}", ct);
        return await ReadAsync(response, name, ct);
    }

    /// <summary>The abbreviated document of every version: dependencies and dist, without readmes.</summary>
    public async Task<JsonObject> MetadataAsync(string name, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(name));
        request.Headers.Accept.ParseAdd("application/vnd.npm.install-v1+json");
        using var response = await Client().SendAsync(request, ct);
        return await ReadAsync(response, name, ct) ?? throw new PackageException($"There is no npm package {name}.");
    }

    private static async Task<JsonObject?> ReadAsync(HttpResponseMessage response, string name, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new PackageException($"npm answered {(int)response.StatusCode} for {name}.");
        return await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new PackageException($"npm sent nothing for {name}.");
    }

    private static string Url(string name) => IsName(name)
        ? $"{NpmLock.Registry}{name.Replace("/", "%2f", StringComparison.Ordinal)}"
        : throw new PackageException($"'{name}' is not an npm package name.");

    private HttpClient Client() => http.CreateClient(PackageStore.HttpClientName);
}
