using Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments.Config;

namespace Dcms.UnitTests.Config;

public class MainLineTests
{
    private static ConfigRepoGit.LogEntry C(string sha, params string[] parents) =>
        new(sha, "a", "a@x", DateTimeOffset.UnixEpoch, sha, parents);

    // A converted development that deploys to staging and production: a fork point for each (roots
    // here), a migration still pending for staging, and the join on top, staging's line first.
    private static readonly List<ConfigRepoGit.LogEntry> Graph =
    [
        C("forkS"), C("m1", "forkS"), C("forkP"), C("join", "m1", "forkP"),
    ];

    [Fact]
    public void Production_reads_its_own_line_and_is_offered_nothing_but_the_join()
    {
        // git log forkP..join lists the staging line too; only the join is on production's side.
        var line = EnvironmentMigrator.MainLine(Graph.Where(c => c.Sha != "forkP").ToList(), "join", "forkP");
        line.Select(c => c.Sha).Should().Equal("join");
        line[0].Parents[0].Should().Be("forkP", "the join's changes are read against production's line");
    }

    [Fact]
    public void Staging_still_reads_the_first_parent_line()
    {
        var line = EnvironmentMigrator.MainLine(Graph.Where(c => c.Sha != "forkS").ToList(), "join", "forkS");
        line.Select(c => c.Sha).Should().Equal("m1", "join");
        line[1].Parents[0].Should().Be("m1");
    }

    [Fact]
    public void Without_a_base_it_is_the_first_parent_line_to_the_root()
    {
        EnvironmentMigrator.MainLine(Graph, "join", null).Select(c => c.Sha).Should().Equal("forkS", "m1", "join");
    }

    [Fact]
    public void A_feature_offers_its_own_line_not_the_side_a_deployment_brought_in()
    {
        // A feature forked at dev1: its copy, its own cut, then development's later work merged in.
        // Development (at dev2) is the base; only the feature's first-parent chain is its own.
        var range = new List<ConfigRepoGit.LogEntry> { C("dev1"), C("copy", "dev1"), C("cut", "copy"), C("merge", "cut", "dev2") };
        EnvironmentMigrator.OwnLine(range, "merge", "dev1").Select(c => c.Sha).Should().Equal("copy", "cut", "merge");
        EnvironmentMigrator.MainLine(range, "merge", "dev2").Select(c => c.Sha).Should().Equal(new[] { "merge" },
            "the main line follows the parent that reaches the base, and misses the feature's own cut");
    }
}
