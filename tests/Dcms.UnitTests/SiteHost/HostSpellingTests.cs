using Dcms.Shared.Sites;
using Dcms.SiteHost;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.UnitTests.SiteHost;

/// <summary>A Host is the visitor's to spell: it must not decide how much site-host keeps (F207, F209).</summary>
public class HostSpellingTests
{
    [Theory]
    [InlineData("shop.example")]
    [InlineData("SHOP.Example")]
    [InlineData("shop.example:8443")]
    public void Every_spelling_of_a_host_has_one_sitemap_address(string host)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        SitemapEndpoints.BaseUrl(http.Request).Should().Be("https://shop.example");
    }

    [Fact]
    public async Task A_name_longer_than_dns_allows_is_not_looked_up_or_kept()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        // No services: a lookup would throw.
        var resolver = new DomainResolver(new ServiceCollection().BuildServiceProvider(), cache);

        (await resolver.ResolveAsync(new string('a', 254), TestContext.Current.CancellationToken)).Should().BeNull();
        cache.Count.Should().Be(0);
    }
}
