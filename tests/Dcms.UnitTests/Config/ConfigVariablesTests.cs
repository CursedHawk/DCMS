using System.Text.Json;
using Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments.Config;

namespace Dcms.UnitTests.Config;

/// <summary>ADR 0044 GC0.4: configuration names variables, each environment resolves them, export says them again.</summary>
public sealed class ConfigVariablesTests
{
    private static readonly Dictionary<string, string> Dev = new() { ["GA_ID"] = "G-DEV", ["HOST"] = "dev.example.com" };
    private static readonly Dictionary<string, string> Prod = new() { ["GA_ID"] = "G-PROD", ["HOST"] = "example.com" };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void A_value_resolves_with_each_environments_own_and_reads_back_as_the_expression()
    {
        var config = Json("""{"measurementId":"${{ vars.GA_ID }}","api":"https://${{vars.HOST}}/v1","n":3,"tags":["${{ vars.GA_ID }}"]}""");

        var (dev, secrets, bindings) = ConfigVariables.Resolve(config, Dev);
        var (prod, _, _) = ConfigVariables.Resolve(config, Prod);

        Assert.Empty(secrets);
        Assert.Equal("G-DEV", dev.GetProperty("measurementId").GetString());
        Assert.Equal("https://dev.example.com/v1", dev.GetProperty("api").GetString());
        Assert.Equal("G-PROD", prod.GetProperty("tags")[0].GetString());
        Assert.Equal(["/measurementId", "/api", "/tags/0"], bindings.Select(b => b.Path));
        Assert.True(JsonElement.DeepEquals(config, ConfigVariables.Template(dev, bindings, Dev)));
        Assert.True(JsonElement.DeepEquals(config, ConfigVariables.Template(prod, bindings, Prod)));
    }

    [Fact]
    public void A_setting_changed_by_hand_since_is_the_items_own_change()
    {
        var config = Json("""{"measurementId":"${{ vars.GA_ID }}"}""");
        var (_, _, bindings) = ConfigVariables.Resolve(config, Dev);

        var exported = ConfigVariables.Template(Json("""{"measurementId":"G-HAND"}"""), bindings, Dev);

        Assert.Equal("G-HAND", exported.GetProperty("measurementId").GetString());
    }

    [Fact]
    public void A_missing_variable_is_named_and_a_secret_outside_secrets_is_refused()
    {
        var missing = Assert.Throws<EnvironmentMigrationException>(() =>
            ConfigVariables.Resolve(Json("""{"a":"${{ vars.NOPE }}"}"""), Dev));
        Assert.Equal("environments.errors.missingVariable", missing.Key);
        Assert.Contains("NOPE", missing.Detail);

        var leaked = Assert.Throws<EnvironmentMigrationException>(() =>
            ConfigVariables.Resolve(Json("""{"a":"Bearer ${{ secrets.TOKEN }}"}"""), Dev));
        Assert.Equal("environments.errors.secretOutsideSecrets", leaked.Key);
    }

    [Fact]
    public void Secrets_come_off_the_value_and_export_as_their_expressions_only()
    {
        var config = Json("""{"name":"Shop","$secrets":{"key":"${{ secrets.SHOP_KEY }}"}}""");

        var (live, secrets, bindings) = ConfigVariables.Resolve(config, Dev);

        Assert.False(live.TryGetProperty(ConfigVariables.SecretsBlock, out _));
        Assert.Equal("${{ secrets.SHOP_KEY }}", secrets["key"]);
        Assert.Empty(bindings);
        var exported = ConfigVariables.Template(live, [(ConfigVariables.SecretPath("key"), secrets["key"])], Dev);
        Assert.True(JsonElement.DeepEquals(config, exported));
        Assert.Throws<EnvironmentMigrationException>(() =>
            ConfigVariables.Resolve(Json("""{"$secrets":{"key":"plain text"}}"""), Dev));
    }

    [Theory]
    [InlineData("GA_ID", true)]
    [InlineData("_x1", true)]
    [InlineData("1abc", false)]
    [InlineData("a-b", false)]
    [InlineData("", false)]
    public void Variable_names(string name, bool valid) => Assert.Equal(valid, ConfigVariables.IsName(name));
}
