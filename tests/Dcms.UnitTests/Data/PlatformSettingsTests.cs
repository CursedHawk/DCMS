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
}
