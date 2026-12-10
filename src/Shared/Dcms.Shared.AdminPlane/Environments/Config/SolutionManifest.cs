using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// A solution's <c>.dcms/solution.json</c> (ADR 0045): who it is, and what it needs from outside
/// itself. The platform writes it on every commit, from the items committed: their references to
/// items it does not hold (and which solution holds each), the plugins its apps are made of, the
/// variables its items use and the link references they name. An import checks these against
/// the workspace it lands in; a push is checked against them.
/// </summary>
public sealed record SolutionManifest(
    Guid Id, string UniqueName, string DisplayName, string? Version,
    SolutionManifest.Requirements Requires, List<SolutionManifest.Variable> Variables, List<SolutionManifest.LinkReference> Links)
{
    /// <param name="Plugins">The plugins its apps are instances of: enabled where it is imported.</param>
    /// <param name="Solutions">The solutions holding what <paramref name="Items"/> names.</param>
    /// <param name="Items">What its items point at and it does not hold; <see cref="RequiredItem.Solution"/> null: the workspace's own (main).</param>
    public sealed record Requirements(List<string> Plugins, List<RequiredSolution> Solutions, List<RequiredItem> Items);

    public sealed record RequiredSolution(Guid Id, string UniqueName);

    public sealed record RequiredItem(string Kind, string Key, Guid? Solution);

    /// <summary>A <c>${{ vars.NAME }}</c> or <c>${{ secrets.NAME }}</c> its items use: a value every environment holding it must have.</summary>
    public sealed record Variable(string Name, bool Secret);

    /// <summary>A package's (S4): the code commit a site or Functions app runs, carried as <c>code/{n}.bundle</c>, n its index.</summary>
    public sealed record CodeCommit(string Kind, string Key, string Commit);

    /// <summary>Who makes it (S5), recognised by its unique name where it is imported; null when no one is named.</summary>
    public PublisherInfo? Publisher { get; init; }

    public sealed record PublisherInfo(string UniqueName, string DisplayName, string Prefix);

    /// <summary>In a package only: the code its items run, in the order of the bundles.</summary>
    public List<CodeCommit> Code { get; init; } = [];

    /// <summary>A link's reference (<c>{kind}/{name}/…</c>): each environment binds the name to the environment it links to.</summary>
    public sealed record LinkReference(string Name, string Kind);

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);

    /// <summary>The manifest among a commit's files; null when there is none (the configuration repository) or it does not parse.</summary>
    public static SolutionManifest? Read(IReadOnlyDictionary<string, byte[]> files)
    {
        if (!files.TryGetValue(EnvironmentMigrator.ManifestPath, out var bytes)) return null;
        try
        {
            return JsonSerializer.Deserialize<SolutionManifest>(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The references it declares it takes from elsewhere, as <c>kind/key</c>.</summary>
    [JsonIgnore]
    public IReadOnlySet<string> Declared => (Requires?.Items ?? []).Select(i => $"{i.Kind}/{i.Key}").ToHashSet(StringComparer.Ordinal);
}
