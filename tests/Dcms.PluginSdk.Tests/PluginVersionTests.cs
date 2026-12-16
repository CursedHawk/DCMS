using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Hosting;
using Dcms.Plugins.All;
using Dcms.Plugins.Facebook;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.PluginSdk.Tests;

/// <summary>ADR 0047: a plugin's version comes from its project, and its package holds only its own code.</summary>
public class PluginVersionTests
{
    [Theory]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("1.2.0", "1.10.0", -1)]
    [InlineData("2.0.0", "1.99.99", 1)]
    public void Versions_compare_by_number(string a, string b, int sign) =>
        Assert.Equal(sign, Math.Sign(PluginVersions.Compare(a, b)));

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.0.0-beta")]
    [InlineData("v1.0.0")]
    [InlineData("")]
    public void Only_major_minor_patch_is_a_version(string version) =>
        Assert.False(PluginVersions.TryParse(version, out _));

    [Fact]
    public void Every_built_in_plugin_reports_the_version_its_project_declares()
    {
        var registry = new ServiceCollection().AddDcmsPlugins(p => p.AddAll()).BuildServiceProvider().GetRequiredService<PluginRegistry>();
        foreach (var plugin in registry.Plugins)
        {
            var (version, days) = PluginManifest.VersionOf(plugin.GetType().Assembly);
            Assert.Equal(version, plugin.Manifest.Version);
            Assert.Equal(days, plugin.Manifest.PreviousSupportDays);
            Assert.True(PluginVersions.TryParse(plugin.Manifest.Version, out _), plugin.Manifest.Id);
        }
    }

    [Fact]
    public void The_version_is_read_from_the_assembly_metadata()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VersionedPlugin"), AssemblyBuilderAccess.Run,
        [
            Metadata("DcmsPluginVersion", "2.3.4"),
            Metadata("DcmsPluginPreviousSupportDays", "180"),
        ]);
        Assert.Equal(("2.3.4", 180), PluginManifest.VersionOf(assembly));
        Assert.Equal((PluginVersions.Initial, PluginManifest.DefaultPreviousSupportDays), PluginManifest.VersionOf(typeof(PluginVersionTests).Assembly));
    }

    [Fact]
    public void A_built_in_package_holds_the_plugin_and_its_private_helpers_only()
    {
        var plugin = new FacebookPlugin();
        var package = PluginPackages.Build(plugin, installed: false);
        using var zip = new ZipArchive(new MemoryStream(package));
        var names = zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["Dcms.Plugins.Facebook.dll", "Dcms.Plugins.Meta.Core.dll", PluginPackages.ManifestFile], names);

        using var meta = zip.GetEntry(PluginPackages.ManifestFile)!.Open();
        var manifest = JsonSerializer.Deserialize<PluginPackages.PackageManifest>(meta)!;
        Assert.Equal((plugin.Manifest.Id, plugin.Manifest.Version, typeof(FacebookPlugin).FullName), (manifest.Id, manifest.Version, manifest.Type));
        // The same files give the same bytes: the hash names the release.
        Assert.Equal(PluginPackages.Sha256(package), PluginPackages.Sha256(PluginPackages.Build(plugin, installed: false)));
    }

    private static CustomAttributeBuilder Metadata(string key, string value) =>
        new(typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!, [key, value]);
}
