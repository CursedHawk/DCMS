using Dcms.AdminApi.Environments;

namespace Dcms.UnitTests.Config;

/// <summary>ADR 0045 part 2: an upload's id says when it came, which is how the sweep finds stale ones.</summary>
public sealed class SolutionFilesTests
{
    [Fact]
    public void A_v7_id_carries_the_moment_it_was_made()
    {
        var at = DateTimeOffset.UtcNow;
        var made = SolutionFiles.CreatedAt(Guid.CreateVersion7(at));
        made.ToUnixTimeMilliseconds().Should().Be(at.ToUnixTimeMilliseconds());
        SolutionFiles.UploadKey(Guid.Empty, Guid.Empty).Should().StartWith(SolutionFiles.TenantPrefix(Guid.Empty));
    }
}
