using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Semver;

namespace Dcms.Shared.Storage.Packages;

/// <param name="Malware">The package itself is malicious, not merely flawed: refused, where the rest warn (ADR 0051).</param>
/// <param name="Dev">Only the build uses it, so most advisories (a dev server's, say) reach nobody.</param>
public sealed record PackageAdvisory(string Name, string Version, string Severity, string Title, string Url, bool Malware, bool Dev);

/// <summary>npm's published security advisories, the ones <c>npm audit</c> reads.</summary>
public sealed class NpmAdvisories(IHttpClientFactory http, ILogger<NpmAdvisories> logger)
{
    private static readonly string[] Severities = ["critical", "high", "moderate", "low"];

    /// <summary>What is known about these versions, malware and the worst first; null when npm could not be asked.</summary>
    public async Task<IReadOnlyList<PackageAdvisory>?> CheckAsync(IEnumerable<LockedVersion> packages, CancellationToken ct)
    {
        var all = packages.ToList();
        var shipped = all.Where(p => !p.Dev).Select(p => (p.Name, p.Version)).ToHashSet();
        var versions = all.Where(p => NpmRegistry.IsName(p.Name)).GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Version).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        if (versions.Count == 0) return [];
        try
        {
            using var response = await http.CreateClient(PackageStore.HttpClientName)
                .PostAsJsonAsync($"{NpmLock.Registry}-/npm/v1/security/advisories/bulk", versions, ct);
            response.EnsureSuccessStatusCode();
            var answer = await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? [];
            return answer
                .Where(a => versions.ContainsKey(a.Key))
                .SelectMany(a => (a.Value as JsonArray ?? []).OfType<JsonObject>().SelectMany(advisory => versions[a.Key]
                    .Where(v => Affects((string?)advisory["vulnerable_versions"], v))
                    .Select(v => new PackageAdvisory(a.Key, v,
                        (string?)advisory["severity"] ?? "unknown", (string?)advisory["title"] ?? "", (string?)advisory["url"] ?? "",
                        // CWE-506, embedded malicious code: how the advisory database marks malware.
                        (advisory["cwe"] as JsonArray ?? []).Any(c => (string?)c == "CWE-506"),
                        !shipped.Contains((a.Key, v))))))
                .OrderByDescending(a => a.Malware)
                .ThenBy(a => a.Dev)
                .ThenBy(a => Array.IndexOf(Severities, a.Severity) is var at and >= 0 ? at : Severities.Length)
                .ThenBy(a => a.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException
                                  || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(e, "npm's advisories could not be read for {Count} package(s).", versions.Count);
            return null;
        }
    }

    /// <summary>What is known about a changed lock. Malware is refused when something is being added: removing is how one gets rid of it.</summary>
    public async Task<IReadOnlyList<PackageAdvisory>?> CheckChangeAsync(IReadOnlyDictionary<string, string> files, bool adding, CancellationToken ct)
    {
        var known = await CheckAsync(LockedVersions.Read(files.GetValueOrDefault), ct);
        return adding && known?.Where(a => a.Malware).ToList() is { Count: > 0 } malware ? throw new PackageException(Refusal(malware)) : known;
    }

    public static string Refusal(IEnumerable<PackageAdvisory> malware) =>
        $"npm's security advisories list {string.Join(", ", malware.Select(a => $"{a.Name}@{a.Version} ({a.Url})").Distinct())} as malware. Remove it, or choose another version.";

    private static bool Affects(string? range, string version)
    {
        if (string.IsNullOrWhiteSpace(range) || !SemVersion.TryParse(version, SemVersionStyles.Strict, out var v)) return true;
        try
        {
            return SemVersionRange.ParseNpm(range, includeAllPrerelease: true).Contains(v);
        }
        catch (FormatException)
        {
            return true;
        }
    }
}
