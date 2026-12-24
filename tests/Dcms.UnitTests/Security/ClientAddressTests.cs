using System.Net;
using Dcms.Shared.Security;

namespace Dcms.UnitTests.Security;

public sealed class ClientAddressTests
{
    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    public void An_address_counts_by_the_block_one_client_holds(string ip, string key) =>
        ClientAddress.Of(IPAddress.Parse(ip)).Should().Be(key);

    [Fact]
    public void No_address_is_one_key() => ClientAddress.Of((IPAddress?)null).Should().Be("unknown");
}
