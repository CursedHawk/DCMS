using System.Text.Json;
using Dcms.AdminApi.Environments;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data.Tenancy;

namespace Dcms.UnitTests.Config;

/// <summary>ADR 0044 GC0.3: a key that changed on the same row is a rename, not a removal and an add.</summary>
public sealed class RenameDiffTests
{
    private static readonly Guid Editors = Guid.NewGuid();
    private static readonly Guid Viewers = Guid.NewGuid();

    private static JsonElement Role(params string[] permissions) =>
        JsonSerializer.SerializeToElement(new { System = false, Permissions = permissions });

    private static Dictionary<string, Dictionary<string, JsonElement>> Baseline() => new()
    {
        ["roles"] = new() { ["Editors"] = Role("content:read"), ["Viewers"] = Role() },
    };

    private static Dictionary<string, Dictionary<string, Guid>> Ids() => new()
    {
        ["roles"] = new() { ["Editors"] = Editors, ["Viewers"] = Viewers },
    };

    private static Dictionary<string, Dictionary<string, EnvironmentConfigItem>> Now(params EnvironmentConfigItem[] items) => new()
    {
        ["roles"] = items.ToDictionary(i => i.Key),
    };

    [Fact]
    public void The_same_row_under_a_new_key_is_one_rename_carrying_its_old_key()
    {
        var changes = EnvironmentMigrator.Diff(Baseline(), Now(
            new("Writers", Role("content:read", "content:write")) { LocalId = Editors },
            new("Viewers", Role()) { LocalId = Viewers }), Ids());

        var rename = Assert.Single(changes);
        Assert.Equal(("Writers", "Editors", "update"), (rename.Key, rename.PreviousKey, rename.Op));
        Assert.True(JsonElement.DeepEquals(Role("content:read"), rename.Before!.Value));
    }

    [Fact]
    public void A_new_row_under_a_new_key_is_a_removal_and_an_add()
    {
        var changes = EnvironmentMigrator.Diff(Baseline(), Now(
            new("Writers", Role("content:read")) { LocalId = Guid.NewGuid() },
            new("Viewers", Role()) { LocalId = Viewers }), Ids());

        Assert.Equal([("Writers", "add"), ("Editors", "delete")], changes.Select(c => (c.Key, c.Op)));
        Assert.All(changes, c => Assert.Null(c.PreviousKey));
    }

    [Fact]
    public void Without_ids_nothing_is_a_rename()
    {
        var changes = EnvironmentMigrator.Diff(Baseline(), Now(
            new("Writers", Role("content:read")) { LocalId = Editors },
            new("Viewers", Role()) { LocalId = Viewers }));

        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public void The_inverse_of_a_rename_renames_back()
    {
        var change = new ConfigChange("roles", "Writers", null, Role("a"), Role("b")) { PreviousKey = "Editors" };

        var back = change.Inverse();

        Assert.Equal(("Editors", "Writers"), (back.Key, back.PreviousKey));
        Assert.True(JsonElement.DeepEquals(Role("b"), back.Before!.Value));
        Assert.Equal(change, back.Inverse());
    }

    [Fact]
    public void A_collections_order_is_locked_with_its_content_unless_it_has_a_policy_of_its_own()
    {
        static EnvironmentPolicy Policy(string kind, string? key, EnvironmentOwnership mode) => new() { Kind = kind, ItemKey = key, Mode = mode };
        var content = Policy("content", null, EnvironmentOwnership.Managed);

        Assert.Equal(EnvironmentOwnership.Managed, EnvironmentPolicies.Ownership([content], "content-order", "news/post"));
        Assert.Equal(EnvironmentOwnership.Mixed, EnvironmentPolicies.Ownership([Policy("content", "news/post", EnvironmentOwnership.Managed)], "content-order", "news/post"));
        Assert.Equal(EnvironmentOwnership.Local, EnvironmentPolicies.Ownership([content, Policy("content-order", null, EnvironmentOwnership.Local)], "content-order", "news/post"));
        Assert.Equal(EnvironmentOwnership.Managed, EnvironmentPolicies.Ownership([content, Policy("content-order", null, EnvironmentOwnership.Local)], "content", "news/post/a"));
    }

    [Fact]
    public void A_rename_is_local_or_managed_when_either_of_its_keys_is()
    {
        var rename = new ConfigChange("roles", "Writers", null, Role(), Role()) { PreviousKey = "Editors" };
        EnvironmentPolicy Policy(string key, EnvironmentOwnership mode) => new() { Kind = "roles", ItemKey = key, Mode = mode };

        Assert.Equal(EnvironmentOwnership.Local, EnvironmentMigrator.Ownership([Policy("Editors", EnvironmentOwnership.Local)], rename));
        Assert.Equal(EnvironmentOwnership.Local, EnvironmentMigrator.Ownership(
            [Policy("Editors", EnvironmentOwnership.Managed), Policy("Writers", EnvironmentOwnership.Local)], rename));
        Assert.Equal(EnvironmentOwnership.Managed, EnvironmentMigrator.Ownership([Policy("Editors", EnvironmentOwnership.Managed)], rename));
        Assert.Equal(EnvironmentOwnership.Mixed, EnvironmentMigrator.Ownership([], rename));
    }
}
