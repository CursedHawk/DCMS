using Dcms.PluginSdk.Abstractions;
using Dcms.Plugins.VisitorAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.PluginSdk.Tests;

/// <summary>
/// F301: content-api must refuse the published visitor signing key in every environment but
/// Development, not only in one literally named "Production".
/// </summary>
public sealed class VisitorKeyGuardTests
{
    [Theory]
    [InlineData("Staging")]
    [InlineData("prod")]
    [InlineData("Production")]
    public void The_site_plane_refuses_an_unset_key_outside_development(string environment)
    {
        var host = new PluginHost(PluginPlane.Site, new ConfigurationBuilder().Build(), environment);

        var act = () => new VisitorAuthPlugin().ConfigureServices(new ServiceCollection(), host);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Visitor__SigningKey*");
    }

    [Fact]
    public void Development_keeps_the_development_key()
    {
        var host = new PluginHost(PluginPlane.Site, new ConfigurationBuilder().Build(), "Development");

        var act = () => new VisitorAuthPlugin().ConfigureServices(new ServiceCollection(), host);

        act.Should().NotThrow();
    }
}
