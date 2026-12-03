namespace Dcms.Shared.Data.Edge;

/// <summary>
/// Which hostnames a platform-managed certificate (a wildcard, mostly) already serves: the edge
/// skips issuing those, and the consoles say "covered by" instead of "no certificate yet".
/// </summary>
public static class CertificateCoverage
{
    public static string Normalize(string host) => host.Split(':')[0].Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>
    /// The one wildcard that could cover this hostname: <c>a.b.c</c> → <c>*.b.c</c>, or null for
    /// a name with nothing to its left. Exactly one, because a wildcard matches exactly one label
    /// (RFC 6125): <c>*.b.c</c> does not cover <c>x.a.b.c</c>.
    /// </summary>
    public static string? WildcardParent(string hostname)
    {
        var dot = hostname.IndexOf('.', StringComparison.Ordinal);
        return dot <= 0 || dot == hostname.Length - 1
            ? null
            : string.Concat("*.", hostname.AsSpan(dot + 1));
    }

    /// <summary>Every managed certificate usable now: issued, with its key, in date.</summary>
    public static IQueryable<EdgeCertificate> UsableManaged(this IQueryable<EdgeCertificate> certificates, DateTimeOffset now) =>
        certificates.Where(c => c.ManagedCertificateId != null && c.EncryptedPrivateKey != "" && c.NotAfter > now && c.NotBefore <= now);

    /// <summary>The names on every managed certificate usable now.</summary>
    public static IQueryable<string[]> ManagedNames(this IQueryable<EdgeCertificate> certificates, DateTimeOffset now) =>
        certificates.UsableManaged(now).Select(c => c.SubjectAlternativeNames);

    /// <summary>The name that serves a hostname (itself, or its wildcard), or null when none of them does.</summary>
    public static Func<string, string?> Matcher(IEnumerable<string[]> names)
    {
        var all = names.SelectMany(n => n).ToHashSet(StringComparer.Ordinal);
        return hostname =>
        {
            var normalized = Normalize(hostname);
            if (all.Contains(normalized)) return normalized;
            return WildcardParent(normalized) is { } parent && all.Contains(parent) ? parent : null;
        };
    }
}
