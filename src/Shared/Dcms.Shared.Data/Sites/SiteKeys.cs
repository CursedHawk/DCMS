namespace Dcms.Shared.Data.Sites;

/// <summary>
/// A site's key across environments (ADR 0044): readable, from its name. It names the site's file in
/// the configuration repository and is how every environment's copy of it is found.
/// </summary>
public static class SiteKeys
{
    /// <summary><c>Hr Portal!</c> → <c>hr-portal</c>; never empty, at most 48 characters.</summary>
    public static string Slug(string? name)
    {
        var chars = (name ?? "").ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        return slug.Length == 0 ? "site" : slug;
    }

    /// <summary>A new site's key: its slug and a short part of its id, unique without asking other environments.</summary>
    public static string ForNew(string? name, Guid id) => $"{Slug(name)}-{id.ToString("N")[..6]}";

    /// <summary>The first of <c>slug</c>, <c>slug-2</c>, … not in <paramref name="taken"/>, which it joins.</summary>
    public static string Unique(string? name, ISet<string> taken)
    {
        var slug = Slug(name);
        var key = slug;
        for (var n = 2; !taken.Add(key); n++) key = $"{slug}-{n}";
        return key;
    }
}
