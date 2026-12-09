using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Data.Sites;

namespace Dcms.UnitTests.Sites;

public class SiteKeyTests
{
    [Fact]
    public void A_key_is_a_readable_slug_unique_in_the_workspace()
    {
        SiteKeys.Slug("Hr Portal!").Should().Be("hr-portal");
        SiteKeys.Slug("  ").Should().Be("site");
        SiteKeys.Slug(new string('a', 80)).Should().HaveLength(48);
        var taken = new HashSet<string>(StringComparer.Ordinal) { "hr-portal" };
        SiteKeys.Unique("HR portal", taken).Should().Be("hr-portal-2");
        SiteKeys.Unique("HR portal", taken).Should().Be("hr-portal-3");
        SiteKeys.ForNew("Shop", Guid.Parse("0123456789abcdef0123456789abcdef")).Should().Be("shop-012345");
    }

    [Fact]
    public void Renaming_moves_only_the_sites_keys()
    {
        var map = new Dictionary<string, string> { ["old"] = "new" };
        SiteKeyBackfill.RenameKeys("""{"sites":{"old":1,"other":2},"roles":{"old":3}}""", map)
            .Should().Be("""{"sites":{"new":1,"other":2},"roles":{"old":3}}""");
        SiteKeyBackfill.RenameChanges("""[{"kind":"sites","key":"old","previousKey":"old"},{"kind":"roles","key":"old"}]""", map)
            .Should().Be("""[{"kind":"sites","key":"new","previousKey":"new"},{"kind":"roles","key":"old"}]""");
    }
}
