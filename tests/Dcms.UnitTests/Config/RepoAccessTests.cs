using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Security;

namespace Dcms.UnitTests.Config;

/// <summary>Who gets what on a functions repository: its binding's permissions, or the workspace's code:read.</summary>
public sealed class RepoAccessTests
{
    private static readonly RepoBinding Binding = new() { ReadPermission = "fn:read", EditPermission = "fn:edit" };

    [Fact]
    public void Editors_write_code_readers_read_and_a_role_without_either_gets_nothing()
    {
        RepoAccessReconciler.AccessFor(Binding, new HashSet<string> { "fn:edit" }, false).Should().Be("write");
        RepoAccessReconciler.AccessFor(Binding, new HashSet<string>(), true).Should().Be("write");
        RepoAccessReconciler.AccessFor(Binding, new HashSet<string> { "fn:read" }, false).Should().Be("read");
        RepoAccessReconciler.AccessFor(Binding, new HashSet<string> { PlatformPermissions.CodeRead }, false).Should().Be("read");
        RepoAccessReconciler.AccessFor(Binding, new HashSet<string> { PlatformPermissions.ContentWrite }, false).Should().BeNull();
    }
}
