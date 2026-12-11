using Dcms.PluginSdk.Abstractions.Contracts;

namespace Dcms.PluginSdk.Abstractions.Platform;

/// <param name="ReadPermission">The calling plugin's own action (<c>read</c>) or full key that may read the repository in the IDE.</param>
/// <param name="EditPermission">… edit, commit and branch it.</param>
/// <param name="PublishPermission">… merge into <c>release</c>, which is what a push builds from.</param>
/// <param name="Seed">The first commit's files, when the repository is created by this call.</param>
/// <param name="InstanceId">Required only outside an instance (a job or event handler); must be the caller's own instance.</param>
public sealed record RepoSetup(
    string ReadPermission,
    string EditPermission,
    string PublishPermission,
    IReadOnlyDictionary<string, string>? Seed = null,
    Guid? InstanceId = null);

/// <param name="Id">What the IDE addresses it by: <c>/api/admin/repos/{Id}</c>.</param>
/// <param name="ReleaseManaged">
/// This environment leaves the instance's code to deployments (ADR 0026), under the plugin's own
/// configuration kind: what reaches <c>release</c> and goes live comes from them, never by hand here.
/// </param>
public sealed record RepoInfo(Guid Id, string RepoFullName, string DefaultBranch, string HttpCloneUrl, string SshCloneUrl, bool ReleaseManaged = false);

public sealed record RepoQuery(Guid? InstanceId = null);

/// <param name="Reference">A branch or a commit sha.</param>
public sealed record RepoFilesQuery(string Reference, Guid? InstanceId = null);

public sealed record RepoFiles(IReadOnlyDictionary<string, string> Files);

public sealed record RepoHeadQuery(string Branch, Guid? InstanceId = null);

public sealed record RepoHead(string? Sha);

/// <param name="Branch">Any branch but <c>release</c>, which only a merge moves; made from <paramref name="From"/> if missing.</param>
/// <param name="Put">Files to write, by path.</param>
/// <param name="Delete">Paths to remove.</param>
/// <param name="From">The branch a missing <paramref name="Branch"/> starts from; the default branch when null.</param>
public sealed record RepoCommit(
    string Branch, string Message, IReadOnlyDictionary<string, string>? Put = null, IReadOnlyList<string>? Delete = null,
    Guid? InstanceId = null, string? From = null);

/// <param name="Sha">The new commit; null when nothing changed.</param>
public sealed record RepoCommitResult(string? Sha);

/// <param name="Base">Where to merge into: <c>release</c> by default, which builds.</param>
public sealed record RepoMerge(string Head, string Base = "release", Guid? InstanceId = null);

/// <param name="Conflicts">Paths changed on both sides; nothing was merged. Resolve them in the IDE.</param>
public sealed record RepoMergeResult(bool Merged, bool UpToDate, string? Sha, IReadOnlyList<string> Conflicts);

/// <summary>A commit of the instance's repository, here or in another environment, by its id.</summary>
public sealed record RepoContentQuery(string Sha, Guid? InstanceId = null);

/// <summary>The commit's content: its git tree; null when no environment has the commit.</summary>
public sealed record RepoContent(string? Tree);

/// <param name="Sha">A commit of the same instance's repository in another of the tenant's environments.</param>
/// <param name="Branch">The branch here to hold exactly that commit's files, as one new commit on top.</param>
public sealed record RepoAdopt(string Sha, string Branch, string Message, Guid? InstanceId = null);

/// <param name="Sha">The branch's head after; null when no environment has the commit.</param>
public sealed record RepoAdoptResult(string? Sha);

/// <summary>
/// A git repository for one of the calling plugin's instances, one per environment, edited in
/// the platform's web IDE like a Mode B site (ADR 0029). The plugin decides what the files mean
/// and which of its permissions read, edit and publish them; the platform keeps the repository,
/// the drafts and the history, and tells the plugin when <c>release</c> moves
/// (<see cref="RepoPushed"/>).
///
/// <para><b>Available in admin-api only</b>, where git is: nothing on the public plane edits code.</para>
/// </summary>
[DcmsContract("dcms.repos", 1, Description = "A git repository per instance, edited in the web IDE (admin plane only).",
    Events = [typeof(RepoPushed)])]
public interface IPluginRepos
{
    /// <summary>Creates the instance's repository in its environment, or returns the existing one.</summary>
    [Operation(OpRisk.Safe)]
    Task<RepoInfo> EnsureAsync(RepoSetup input, CancellationToken ct);

    [Operation(OpRisk.Read)]
    Task<RepoInfo?> GetAsync(RepoQuery input, CancellationToken ct);

    [Operation(OpRisk.Read)]
    Task<RepoFiles> ReadFilesAsync(RepoFilesQuery input, CancellationToken ct);

    [Operation(OpRisk.Read)]
    Task<RepoHead> HeadAsync(RepoHeadQuery input, CancellationToken ct);

    /// <summary>
    /// Commits files to a working branch, as the IDE would. The caller checks who may: the
    /// platform knows only that the plugin owns the repository.
    /// </summary>
    [Operation(OpRisk.Safe)]
    Task<RepoCommitResult> CommitAsync(RepoCommit input, CancellationToken ct);

    /// <summary>
    /// Merges one branch into another, <c>release</c> by default (a push: the plugin is told).
    /// Refused into <c>release</c> where the environment leaves the instance to deployments.
    /// </summary>
    [Operation(OpRisk.Dangerous)]
    Task<RepoMergeResult> MergeAsync(RepoMerge input, CancellationToken ct);

    /// <summary>
    /// Puts a commit of the instance's repository in another environment (the same plugin, the same
    /// instance slug) on a branch here: how the plugin's environment kind moves code between
    /// environments, as sites' does. A fast-forward, so a release locked to deployments takes it.
    /// </summary>
    [Operation(OpRisk.Dangerous)]
    Task<RepoAdoptResult> AdoptAsync(RepoAdopt input, CancellationToken ct);

    /// <summary>
    /// What a commit of the instance's code holds (its git tree), looked for where
    /// <see cref="AdoptAsync"/> looks: so the plugin's environment kind can tell a copy of the same
    /// code under another commit id from new code.
    /// </summary>
    [Operation(OpRisk.Read)]
    Task<RepoContent> ContentAsync(RepoContentQuery input, CancellationToken ct);
}

/// <summary>
/// A plugin's repository moved on <see cref="Branch"/>: a commit or merge in the IDE, or a plain
/// <c>git push</c>. Published by the platform for every bound repository; a plugin subscribes to
/// act on its own (<see cref="PluginId"/>). The pusher is not named: the webhook proves the push
/// came from git, not who made it.
/// </summary>
[ContractEvent("dcms.repo.pushed")]
public sealed record RepoPushed(Guid InstanceId, Guid EnvironmentId, string PluginId, string Branch, string? Sha) : IPluginEvent;
