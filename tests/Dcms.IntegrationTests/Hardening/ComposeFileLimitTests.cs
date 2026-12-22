using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Dcms.IntegrationTests.Hardening;

/// <summary>
/// 2026-12-22: on Alpine .NET leaves Docker's limit of 1,024 open files as it is, and a hundred busy
/// visitors took the edge down. Every service of ours that keeps running states its own limit.
/// </summary>
public sealed class ComposeFileLimitTests
{
    [Theory]
    [InlineData("docker-compose.yml")]
    [InlineData("docker-compose.prod.yml")]
    public void Every_service_of_ours_raises_its_open_file_limit(string file)
    {
        using var reader = File.OpenText(Path.Combine(ComposeOwnerConnectionTests.RepoRoot(), file));
        var compose = new DeserializerBuilder().Build().Deserialize<Dictionary<object, object>>(new MergingParser(new Parser(reader)));
        var services = ((Dictionary<object, object>)compose["services"]).ToDictionary(s => (string)s.Key, s => s.Value as Dictionary<object, object> ?? []);
        var ours = services.Where(s => s.Value.GetValueOrDefault("restart") is string restart && restart != "no" && s.Value.GetValueOrDefault("build") is Dictionary<object, object> build
            && build.GetValueOrDefault("dockerfile") is string dockerfile && dockerfile.StartsWith("src/Services/", StringComparison.Ordinal)).ToList();

        ours.Should().NotBeEmpty();
        ours.Where(s => !s.Value.ContainsKey("ulimits")).Select(s => s.Key).Should().BeEmpty();
    }
}
