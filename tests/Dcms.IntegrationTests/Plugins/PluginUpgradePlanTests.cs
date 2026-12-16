using System.Text.Json.Nodes;
using Dcms.AdminApi.Plugins;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime;
using Dcms.Shared.Data.Cms;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>ADR 0047 PV2: the upgrade plan chains each major's step and checks the result against the new schema.</summary>
public sealed class PluginUpgradePlanTests
{
    private sealed class Renamed : IPluginUpgrade
    {
        public int FromMajor => 1;
        public JsonNode MigrateConfig(JsonNode config)
        {
            config["title"] = config["name"]?.GetValue<string>();
            config.AsObject().Remove("name");
            return config;
        }
    }

    private sealed class NeedsTheme : IPluginUpgrade
    {
        public int FromMajor => 2;
        public JsonNode MigrateConfig(JsonNode config)
        {
            config["theme"] = "light";
            return config;
        }
        public IReadOnlyList<string> NeedsDecision(JsonNode config) => ["Pick a theme."];
    }

    private sealed class Plugin(PluginManifest manifest) : IPlugin
    {
        public PluginManifest Manifest => manifest;
    }

    private static PluginUpgrades Upgrades() =>
        new(new PluginRegistry([new Plugin(PluginManifest.Create("chain", "Chain", "Chained upgrades.", true,
                """{"type":"object","required":["title","theme"],"properties":{"title":{"type":"string"},"theme":{"type":"string"}},"additionalProperties":false}""")
            with { Version = "3.0.0", Upgrades = [new NeedsTheme(), new Renamed()] })]),
            new PluginConfigValidator(), null!, null!, null!, null!, null!, null!);

    private static PluginInstance App(string version, string config) =>
        new() { Id = Guid.NewGuid(), PluginId = "chain", PluginVersion = version, Slug = "c", ConfigJson = config };

    [Fact]
    public void Steps_run_in_order_from_the_pinned_major_and_collect_decisions()
    {
        var plan = Upgrades().Plan(App("1.4.0", """{"name":"Hi"}"""));
        plan.Needed.Should().BeTrue();
        plan.Problems.Should().BeEmpty();
        plan.Config!.ToJsonString().Should().Be("""{"title":"Hi","theme":"light"}""");
        plan.Decisions.Should().Equal("Pick a theme.");
        plan.Ready(unattended: false).Should().BeTrue();
        plan.Ready(unattended: true).Should().BeFalse("a decision stops the end-of-support upgrade");
    }

    [Fact]
    public void A_later_pin_skips_earlier_steps_and_a_misfit_is_a_problem()
    {
        var plan = Upgrades().Plan(App("2.0.0", """{"name":"Hi"}"""));
        plan.Problems.Should().NotBeEmpty("version 2's settings still say name, which 3 refuses");
        plan.Ready(unattended: false).Should().BeFalse();

        Upgrades().Plan(App("3.0.0", "{}")).Needed.Should().BeFalse();
    }

    [Fact]
    public void An_agent_sees_the_settings_only_where_the_apps_ai_tools_are_on()
    {
        var plan = Upgrades().Plan(App("1.0.0", """{"name":"Hi"}"""));
        var agent = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(Dcms.Shared.Security.Agents.AgentClaims.Grant, "g")], "test"));
        PluginUpgrades.For(agent, plan, aiToolsEnabled: false).Config.Should().BeNull();
        PluginUpgrades.For(agent, plan, aiToolsEnabled: true).Config.Should().NotBeNull();
        PluginUpgrades.For(new System.Security.Claims.ClaimsPrincipal(), plan, aiToolsEnabled: false).Config.Should().NotBeNull();
    }

    [Fact]
    public void A_package_names_a_plugin_alone_or_with_the_oldest_version_it_needs()
    {
        var entry = Dcms.AdminApi.Environments.Config.SolutionManifest.RequiredPlugin("forms", "2.1.0");
        entry.Should().Be("forms@>=2.1.0");
        Dcms.AdminApi.Environments.Config.SolutionManifest.ParsePlugin(entry).Should().Be(("forms", "2.1.0"));
        Dcms.AdminApi.Environments.Config.SolutionManifest.ParsePlugin("blog").Should().Be(("blog", (string?)null));
    }
}
