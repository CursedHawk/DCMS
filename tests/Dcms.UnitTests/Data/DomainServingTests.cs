using Dcms.Shared.Data.Edge;
using Dcms.Shared.Data.Tenancy;

namespace Dcms.UnitTests.Data;

public sealed class DomainServingTests
{
    [Theory]
    [InlineData(false, false, false, false, false, "unverified")]
    [InlineData(true, false, false, false, false, "unlinked")]
    [InlineData(true, true, false, false, false, "site-deleted")]
    [InlineData(true, true, true, false, false, "unpublished")]
    [InlineData(true, true, true, true, true, "suspended")]
    [InlineData(true, true, true, true, false, null)]
    public void The_first_failing_condition_is_the_reason(bool verified, bool linked, bool site, bool published, bool suspended, string? reason) =>
        DomainServing.NotServingBecause(verified, linked, site, published, suspended).Should().Be(reason);

    [Fact]
    public void A_wildcard_covers_one_label_and_names_itself()
    {
        var match = CertificateCoverage.Matcher([["*.dcms.highgeek.eu", "highgeek.eu"]]);

        match("abc.dcms.highgeek.eu").Should().Be("*.dcms.highgeek.eu");
        match("ABC.dcms.highgeek.eu.").Should().Be("*.dcms.highgeek.eu", "names are compared normalized");
        match("highgeek.eu").Should().Be("highgeek.eu");
        match("x.abc.dcms.highgeek.eu").Should().BeNull("a wildcard matches exactly one label");
        match("www.acme.example").Should().BeNull();
    }
}
