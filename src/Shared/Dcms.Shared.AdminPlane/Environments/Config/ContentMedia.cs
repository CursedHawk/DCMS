using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dcms.Shared.Data.Media;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// Media in configuration (ADR 0045): content names a media file by its hash, <c>@media:{sha256}</c>,
/// never by an asset id, which means nothing in another workspace. A field holding an asset id becomes
/// the marker, and so does the id in a <c>/api/media/{id}/…</c> address inside text (rich text). An
/// environment resolves the marker to its library's file of that hash; a package carries the files.
/// </summary>
public static partial class ContentMedia
{
    // rls: callers enter the tenant's scope (the environment's, or RlsScope.Tenant); every query also names the tenant.
    public const string Prefix = "@media:";

    [GeneratedRegex("/api/media/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})")]
    private static partial Regex AddressById();

    [GeneratedRegex("/api/media/@media:([0-9a-f]{64})")]
    private static partial Regex AddressByHash();

    [GeneratedRegex("^@media:([0-9a-f]{64})$")]
    private static partial Regex Marker();

    /// <summary>Every id in <paramref name="node"/> that may be an asset's: whole-string GUIDs, and ids in media addresses.</summary>
    public static void CollectIds(JsonNode? node, HashSet<Guid> into)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (_, child) in o) CollectIds(child, into);
                break;
            case JsonArray a:
                foreach (var child in a) CollectIds(child, into);
                break;
            case JsonValue v when v.TryGetValue<string>(out var s):
                if (Guid.TryParse(s, out var id)) into.Add(id);
                else foreach (Match m in AddressById().Matches(s)) into.Add(Guid.Parse(m.Groups[1].Value));
                break;
        }
    }

    /// <summary>Every hash <paramref name="value"/> names.</summary>
    public static IEnumerable<string> HashesIn(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(p => HashesIn(p.Value)),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(HashesIn),
        JsonValueKind.String when value.GetString() is { } s => Marker().Match(s) is { Success: true } m
            ? [m.Groups[1].Value]
            : AddressByHash().Matches(s).Select(x => x.Groups[1].Value),
        _ => [],
    };

    /// <summary>A string with each asset's id (a whole GUID, or in a media address) replaced by its marker.</summary>
    public static string? Mark(string s, IReadOnlyDictionary<Guid, string> hashes)
    {
        if (Guid.TryParse(s, out var id)) return hashes.TryGetValue(id, out var hash) ? Prefix + hash : null;
        var marked = AddressById().Replace(s, m => hashes.TryGetValue(Guid.Parse(m.Groups[1].Value), out var h) ? "/api/media/" + Prefix + h : m.Value);
        return ReferenceEquals(marked, s) || marked == s ? null : marked;
    }

    /// <summary>A string with each marker put back as <paramref name="ids"/>' asset; null when it has none.</summary>
    public static string? Resolve(string s, Func<string, Guid> ids)
    {
        if (Marker().Match(s) is { Success: true } m) return ids(m.Groups[1].Value).ToString();
        if (!s.Contains("/api/media/" + Prefix, StringComparison.Ordinal)) return null;
        return AddressByHash().Replace(s, x => "/api/media/" + ids(x.Groups[1].Value));
    }

    /// <summary>The hash of each of <paramref name="ids"/> that is one of <paramref name="tenantId"/>'s media files.</summary>
    public static async Task<Dictionary<Guid, string>> HashesOfAsync(MediaDbContext media, Guid tenantId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var wanted = ids.ToArray();
        return await media.Assets.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.TenantId == tenantId && wanted.Contains(a.Id) && a.Sha256 != "")
            .ToDictionaryAsync(a => a.Id, a => a.Sha256, ct);
    }

    /// <summary><paramref name="tenantId"/>'s file of each hash (its own, or the one it is also known by); the oldest where several are.</summary>
    public static async Task<Dictionary<string, MediaAsset>> FilesAsync(MediaDbContext media, Guid tenantId, IReadOnlyCollection<string> hashes, CancellationToken ct)
    {
        if (hashes.Count == 0) return new(StringComparer.Ordinal);
        var wanted = hashes.ToArray();
        var found = await media.Assets.IgnoreQueryFilters().AsNoTracking().Include(a => a.Variants)
            .Where(a => a.TenantId == tenantId && (wanted.Contains(a.Sha256) || (a.OriginSha256 != null && wanted.Contains(a.OriginSha256))))
            .OrderBy(a => a.CreatedAt).ToListAsync(ct);
        var files = new Dictionary<string, MediaAsset>(StringComparer.Ordinal);
        foreach (var asset in found)
        {
            files.TryAdd(asset.Sha256, asset);
            if (asset.OriginSha256 is { } origin) files.TryAdd(origin, asset);
        }
        return files;
    }
}
