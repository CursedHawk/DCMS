using System.Text.Json;
using Dcms.Shared.Data.Platform;

namespace Dcms.UnitTests.Data;

public sealed class PlatformSettingsTests
{
    private static JsonElement J(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void Every_setting_has_one_key_and_a_valid_default()
    {
        PlatformSettings.All.Select(s => s.Key).Should().OnlyHaveUniqueItems();
        PlatformSettings.All.Should().OnlyContain(s => PlatformSettings.Validate(s.Key, s.DefaultJson) == null);
    }

    /// <summary>The settings are shown to operators and copied to every process: never a secret.</summary>
    [Fact]
    public void No_setting_holds_a_secret()
    {
        // Only text can carry a secret, and a key that names one ends in one of these; a number,
        // a switch or a choice about secrets (auth.passwordMinLength, features.default.aiPlatformKey) cannot.
        string[] secretish = ["secret", "password", "apikey", "api_key", "key", "token", "credential", "privatekey"];
        PlatformSettings.All.Should().OnlyContain(s =>
            s.Kind != SettingKind.Text || !secretish.Any(w => s.Key.EndsWith(w, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void An_override_must_fit_its_kind_and_range()
    {
        PlatformSettings.Validate("no.such", J(1)).Should().Contain("no setting");
        PlatformSettings.Validate(PlatformSettings.DeletionGraceDays, J(0)).Should().Contain("between 1 and 365");
        PlatformSettings.Validate(PlatformSettings.DeletionGraceDays, J("7")).Should().Contain("whole number");
        PlatformSettings.Validate(PlatformSettings.DeletionGraceDays, J(7)).Should().BeNull();
    }

    [Fact]
    public void A_stored_value_the_catalogue_refuses_reads_as_the_default()
    {
        var snapshot = new PlatformSettingsSnapshot();
        snapshot.Int(PlatformSettings.DeletionGraceDays).Should().Be(30);

        snapshot.Replace([(PlatformSettings.DeletionGraceDays, "14"), ("gone.setting", "1")]);
        snapshot.Int(PlatformSettings.DeletionGraceDays).Should().Be(14);

        snapshot.Replace([(PlatformSettings.DeletionGraceDays, "9999")]);
        snapshot.Int(PlatformSettings.DeletionGraceDays).Should().Be(30);

        snapshot.Replace([(PlatformSettings.DeletionGraceDays, "{not json")]);
        snapshot.Int(PlatformSettings.DeletionGraceDays).Should().Be(30);
    }

    [Fact]
    public void A_setting_is_read_as_its_own_kind()
    {
        var read = () => new PlatformSettingsSnapshot().Bool(PlatformSettings.DeletionGraceDays);
        read.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Text_and_list_settings_refuse_the_wrong_shape_and_an_unknown_key_is_named()
    {
        PlatformSettings.Validate(PlatformSettings.MaintenanceMessage, J(5)).Should().Contain("must be text");
        PlatformSettings.Validate(PlatformSettings.MaintenanceMessage, J(new string('x', 501))).Should().Contain("at most 500");
        PlatformSettings.Validate(PlatformSettings.SignupAllowedDomains, J(new object[] { "a.test", 3 })).Should().Contain("list of text");
        PlatformSettings.Validate(PlatformSettings.SignupAllowedDomains, J(new[] { "" })).Should().Contain("1-256 characters");
        PlatformSettings.Validate(PlatformSettings.AiProviderKinds, J(new[] { "nope" })).Should().Contain("not one of");
        PlatformSettings.Validate("no.such", J(1)).Should().Contain("no setting");
        PlatformSettings.Exists(PlatformSettings.SignupMode).Should().BeTrue();

        var get = () => PlatformSettings.Get("no.such");
        get.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_workspaces_stored_features_keep_only_what_is_still_valid()
    {
        Dcms.Shared.Data.Tenancy.TenantFeatures.Exists(Dcms.Shared.Data.Tenancy.TenantFeatures.CustomDomains).Should().BeTrue();
        Dcms.Shared.Data.Tenancy.TenantFeatures.Validate("no.such", J(true)).Should().Contain("no feature");

        Dcms.Shared.Data.Tenancy.TenantFeatures.Parse(null).Should().BeEmpty();
        Dcms.Shared.Data.Tenancy.TenantFeatures.Parse("[]").Should().BeEmpty("not an object");
        Dcms.Shared.Data.Tenancy.TenantFeatures.Parse("{broken").Should().BeEmpty("not JSON at all");
        var parsed = Dcms.Shared.Data.Tenancy.TenantFeatures.Parse("""{"domains.custom": false, "ai.platformKey": "yes", "gone": true}""");
        parsed.Should().ContainSingle().Which.Key.Should().Be("domains.custom");
    }
}
