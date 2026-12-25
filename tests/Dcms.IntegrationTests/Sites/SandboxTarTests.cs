extern alias SiteBuilderApp;
using System.Formats.Tar;
using SiteBuilderApp::Dcms.SiteBuilder;

namespace Dcms.IntegrationTests.Sites;

/// <summary>
/// The tar handoff of a Mode B build (SR2): the tree goes in owned by the sandbox user, so the
/// build can rewrite what it was given (yarn rewrites yarn.lock), and only plain files come back
/// out of what the untrusted build left in dist/.
/// </summary>
public sealed class SandboxTarTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("dcms-sandboxtar-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task The_tree_goes_in_owned_by_the_sandbox_user_with_every_directory_before_its_files()
    {
        var tree = Path.Combine(_root, "tree");
        Directory.CreateDirectory(Path.Combine(tree, "src", "lib"));
        await File.WriteAllTextAsync(Path.Combine(tree, "yarn.lock"), "lock", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(tree, "src", "lib", "api.ts"), "export {}", TestContext.Current.CancellationToken);

        using var tar = new MemoryStream();
        await SandboxTar.WriteAsync(tree, tar, TestContext.Current.CancellationToken);
        tar.Position = 0;

        var entries = new List<TarEntry>();
        using (var reader = new TarReader(tar))
        {
            while (reader.GetNextEntry(copyData: true) is { } entry)
            {
                entries.Add(entry);
            }
        }

        var names = entries.Select(e => e.Name).ToList();
        names.Should().BeEquivalentTo("./", "src/", "yarn.lock", "src/lib/", "src/lib/api.ts");
        names.IndexOf("./").Should().Be(0);
        names.IndexOf("src/").Should().BeLessThan(names.IndexOf("src/lib/"));
        names.IndexOf("src/lib/").Should().BeLessThan(names.IndexOf("src/lib/api.ts"));
        entries.Should().OnlyContain(e => e.Uid == SandboxTar.SandboxUid && e.Gid == SandboxTar.SandboxUid);
        entries.Single(e => e.Name == "yarn.lock").Mode.Should().HaveFlag(UnixFileMode.UserWrite);
        new StreamReader(entries.Single(e => e.Name == "src/lib/api.ts").DataStream!).ReadToEnd().Should().Be("export {}");
    }

    [Fact]
    public async Task Only_plain_files_inside_dist_come_back_out()
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "dist/"));
            Add(writer, "dist/index.html", "<html>");
            Add(writer, "dist/assets/app.js", "app");
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "dist/secrets") { LinkName = "/etc/passwd" });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "dist/hard") { LinkName = "/etc/shadow" });
            Add(writer, "dist/../escape.txt", "out");
            Add(writer, "dist//etc/rooted.txt", "out");
        }
        tar.Position = 0;
        var dist = Path.Combine(_root, "dist");

        var written = await SandboxTar.ExtractFilesAsync(tar, dist, TestContext.Current.CancellationToken);

        written.Should().Be(2);
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(_root, p).Replace('\\', '/'))
            .Should().BeEquivalentTo("dist/index.html", "dist/assets/app.js");
        (await File.ReadAllTextAsync(Path.Combine(dist, "assets", "app.js"), TestContext.Current.CancellationToken)).Should().Be("app");
    }

    [Fact]
    public async Task A_build_that_hands_back_too_much_is_refused()
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            Add(writer, "dist/a.txt", "12345");
            Add(writer, "dist/b.txt", "12345");
        }
        async Task<int> Extract(long max)
        {
            tar.Position = 0;
            return await SandboxTar.ExtractFilesAsync(tar, Path.Combine(_root, "dist"), TestContext.Current.CancellationToken, max);
        }

        (await Extract(10)).Should().Be(2);
        await FluentActions.Awaiting(() => Extract(9)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*too large*");
    }

    private static void Add(TarWriter writer, string name, string content) =>
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)),
        });
}
