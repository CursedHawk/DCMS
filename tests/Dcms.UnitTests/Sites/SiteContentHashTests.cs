using Dcms.Shared.Data.Sites;

namespace Dcms.UnitTests.Sites;

/// <summary>ADR 0045: a build is found again by its files, whatever commit holds them.</summary>
public class SiteContentHashTests
{
    [Fact]
    public void The_same_files_hash_the_same_in_any_order()
    {
        SiteFileMap.ContentHash("""{"files":{"a.js":"1","b.js":"2"}}""")
            .Should().Be(SiteFileMap.ContentHash("""{"files":{"b.js":"2","a.js":"1"}}"""));
    }

    [Fact]
    public void Other_content_paths_or_boundaries_hash_otherwise()
    {
        var hash = SiteFileMap.ContentHash("""{"files":{"a.js":"1"}}""");
        SiteFileMap.ContentHash("""{"files":{"a.js":"2"}}""").Should().NotBe(hash);
        SiteFileMap.ContentHash("""{"files":{"b.js":"1"}}""").Should().NotBe(hash);
        SiteFileMap.ContentHash("""{"files":{"ab":"c"}}""").Should().NotBe(SiteFileMap.ContentHash("""{"files":{"a":"bc"}}"""));
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Theory]
    [InlineData("src/pages/[...slug].tsx", true)]
    [InlineData("notes..txt", true)]
    [InlineData("../secrets", false)]
    [InlineData("src/../../secrets", false)]
    [InlineData("src\\..\\secrets", false)]
    [InlineData("src/..", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData(" ", false)]
    public void A_path_may_hold_dots_but_never_climb_out(string path, bool safe) =>
        SiteFileMap.IsSafePath(path).Should().Be(safe);
}
