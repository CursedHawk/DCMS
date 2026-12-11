using AwesomeAssertions;
using Dcms.Cli;
using Xunit;

namespace Dcms.Cli.Tests;

/// <summary>`dcms solution version --bump`: one more than the latest, in the part named.</summary>
public sealed class SolutionTests
{
    [Theory]
    [InlineData("1.4.2", "major", "2.0.0")]
    [InlineData("1.4.2", "minor", "1.5.0")]
    [InlineData("1.4.2", "patch", "1.4.3")]
    [InlineData("1.4", "patch", "1.4.1")]
    [InlineData("0.0.0", "minor", "0.1.0")]
    public void A_bump_is_one_more_in_its_part_and_resets_the_rest(string latest, string part, string next) =>
        Commands.NextVersion(Version.Parse(latest), part).Should().Be(next);

    [Fact]
    public void Only_major_minor_and_patch_bump() =>
        ((Action)(() => Commands.NextVersion(new Version(1, 0), "huge"))).Should().Throw<CliException>();
}
