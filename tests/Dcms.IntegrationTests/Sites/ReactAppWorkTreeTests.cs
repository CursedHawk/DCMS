extern alias SiteBuilderApp;
using SiteBuilderApp::Dcms.SiteBuilder;

namespace Dcms.IntegrationTests.Sites;

/// <summary>
/// The work tree a Mode B build hands its sandbox. The sandbox runs as another uid, so what
/// site-builder wrote must be rewritable by it: yarn 1 rewrites an out-of-date yarn.lock in place,
/// and with the file left 0644 that publish failed with EACCES.
/// </summary>
public sealed class ReactAppWorkTreeTests
{
    [Fact]
    public void Every_file_and_directory_the_builder_wrote_is_writable_by_the_sandbox()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var root = Directory.CreateTempSubdirectory("dcms-worktree-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src", "lib"));
            File.WriteAllText(Path.Combine(root, "yarn.lock"), "");
            File.WriteAllText(Path.Combine(root, "src", "lib", "api.ts"), "");
            File.SetUnixFileMode(Path.Combine(root, "yarn.lock"), UnixFileMode.UserRead | UnixFileMode.UserWrite);

            ReactAppBuilder.OpenToSandbox(root);

            File.GetUnixFileMode(Path.Combine(root, "yarn.lock")).Should().HaveFlag(UnixFileMode.OtherWrite);
            File.GetUnixFileMode(Path.Combine(root, "src", "lib", "api.ts")).Should().HaveFlag(UnixFileMode.OtherWrite);
            File.GetUnixFileMode(Path.Combine(root, "src", "lib")).Should().HaveFlag(UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
