using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// Site-level git operations over <see cref="ForgejoClient"/>: one Forgejo org per
/// tenant, one repo per site. Provisions repos, seeds the initial file map, maps
/// the IDE's save-delta to a single commit, and reads branches/history/trees. All
/// no-ops unless a machine token is configured (<see cref="Enabled"/>), so wiring
/// this into the site flow is safe before the git backend is fully provisioned.
/// </summary>
public sealed partial class SiteGitService(
    ForgejoClient forgejo, IOptions<ForgejoOptions> options, ILogger<SiteGitService> logger)
{
    private readonly ForgejoOptions _opts = options.Value;

    public bool Enabled => _opts.Enabled;

    public const string DefaultBranch = "main";

    /// <summary>The production branch. A push/merge here triggers the build+deploy
    /// (see the git webhook) — this is what "publish" lands on.</summary>
    public const string ReleaseBranch = "release";

    public string OrgFor(string tenantSlug) => _opts.OrgPrefix + Sanitize(tenantSlug);
    /// <summary>
    /// Ensure the tenant org and a repository for site <paramref name="siteId"/> exist, seeding
    /// <paramref name="files"/> as the initial commit when the repo is freshly created. It is named
    /// after the site (see <see cref="EnsureNamedRepoAsync"/>).
    /// </summary>
    public Task<SiteRepoInfo> EnsureRepoAsync(
        string tenantSlug, Guid siteId, string siteName, IReadOnlyDictionary<string, string> files,
        string? authorName, string? authorEmail, CancellationToken ct) =>
        EnsureNamedRepoAsync(tenantSlug, siteName, "site", SiteRepoOwner(siteId), files, authorName, authorEmail, ct);

    /// <summary>
    /// A repository named after <paramref name="name"/> (<c>careers</c>, else <c>careers-site</c>,
    /// <c>careers-site-2</c>, …; see <see cref="RepoNameCandidates"/>), never taking a name the org has
    /// or had for anything else: <paramref name="owner"/> is written in its description, so a request
    /// that finds it made by another for the same owner uses it, and anything else gets the next name.
    /// </summary>
    public async Task<SiteRepoInfo> EnsureNamedRepoAsync(
        string tenantSlug, string name, string kind, string owner, IReadOnlyDictionary<string, string> files,
        string? authorName, string? authorEmail, CancellationToken ct)
    {
        var org = OrgFor(tenantSlug);
        await forgejo.EnsureOrgAsync(org, ct);
        foreach (var candidate in RepoNameCandidates(name, kind))
        {
            // An old name another repository was renamed from still leads its clones there.
            if (await forgejo.GetRepoAsync(org, candidate, ct) is null && await forgejo.RenamedToAsync(org, candidate, ct) is not null) continue;
            try
            {
                return await EnsureRepoAsync(tenantSlug, candidate, files, authorName, authorEmail, ct, owner);
            }
            catch (RepoNameTakenException)
            {
            }
        }
        throw new InvalidOperationException($"No free repository name for '{name}' in {org}.");
    }

    /// <summary>
    /// The names a site's or app's repository may take, in order: its name, then with
    /// <paramref name="kind"/> after it. Never a configuration repository's, nor one ending in an id:
    /// an older app's repository is {plugin}-{id} and an older site's site-{id}, found by name.
    /// </summary>
    public static IEnumerable<string> RepoNameCandidates(string name, string kind)
    {
        var slug = Dcms.AdminApi.Environments.Config.LaneRepos.Slug(name, kind);
        return new[] { slug, $"{slug}-{kind}" }.Concat(Enumerable.Range(2, 50).Select(n => $"{slug}-{kind}-{n}"))
            .Where(n => n is not (Dcms.AdminApi.Environments.Config.LaneRepos.Default or Dcms.AdminApi.Environments.Config.LaneRepos.Legacy)
                        && !EndsInId().IsMatch(n));
    }

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")]
    private static partial Regex EndsInId();

    /// <summary>What an app's repository says it belongs to (its description in Forgejo).</summary>
    public static string AppRepoOwner(Guid instanceId) => $"DCMS app {instanceId}";

    /// <summary>What a site's repository says it belongs to (its description in Forgejo).</summary>
    public static string SiteRepoOwner(Guid siteId) => $"DCMS site {siteId}";

    /// <summary>
    /// The same for any repository in the tenant's org: a plugin's (ADR 0029) as much as a site's.
    /// With <paramref name="owner"/>, an existing repository is used only when its description is
    /// that; any other is <see cref="RepoNameTakenException"/>.
    /// </summary>
    public async Task<SiteRepoInfo> EnsureRepoAsync(
        string tenantSlug, string repo, IReadOnlyDictionary<string, string> files,
        string? authorName, string? authorEmail, CancellationToken ct, string? owner = null)
    {
        var org = OrgFor(tenantSlug);

        await forgejo.EnsureOrgAsync(org, ct);

        var created = false;
        var found = await forgejo.GetRepoAsync(org, repo, ct);
        if (found is null)
        {
            try
            {
                await forgejo.CreateRepoAsync(org, repo, DefaultBranch, ct, description: owner);
                created = true;
            }
            catch (ForgejoApiException e) when (owner is not null && e.Status == System.Net.HttpStatusCode.Conflict)
            {
                // Made meanwhile: by another request for the same site, or for something else.
                found = await forgejo.GetRepoAsync(org, repo, ct);
            }
        }
        if (!created && owner is not null && found?.Description != owner) throw new RepoNameTakenException();

        if (created && files.Count > 0)
        {
            await SeedAsync(org, repo, files, authorName, authorEmail, ct);
        }

        // Ensure the release (production) branch exists — a push here builds+deploys.
        await EnsureReleaseBranchAsync($"{org}/{repo}", ct);

        // Register the push webhook (build-on-push). Best-effort: a webhook failure
        // must not fail provisioning.
        try { await forgejo.EnsurePushWebhookAsync(org, repo, _opts.WebhookUrl, _opts.WebhookSecret, ct); }
        catch (Exception ex) { logger.LogWarning(ex, "Webhook registration failed for {Repo}", $"{org}/{repo}"); }

        var head = await forgejo.GetBranchHeadAsync(org, repo, DefaultBranch, ct);
        logger.LogInformation("Provisioned repo {Repo} (head {Head})", $"{org}/{repo}", head);
        return new SiteRepoInfo(
            $"{org}/{repo}", DefaultBranch, head,
            forgejo.HttpCloneUrl(org, repo), forgejo.SshCloneUrl(org, repo));
    }

    /// <summary>Replace the auto-init README with the real file map in a single commit.</summary>
    private async Task SeedAsync(
        string org, string repo, IReadOnlyDictionary<string, string> files,
        string? authorName, string? authorEmail, CancellationToken ct)
    {
        var changes = new List<FileChange>(files.Count + 1);
        foreach (var (path, content) in files)
        {
            if (string.Equals(path, "README.md", StringComparison.OrdinalIgnoreCase)) continue;
            changes.Add(FileChange.Put(path, content, sha: null));
        }
        // CreateRepo(auto_init) leaves a README.md; drop it unless the site provides one.
        if (!files.Keys.Any(p => string.Equals(p, "README.md", StringComparison.OrdinalIgnoreCase)))
        {
            var readmeSha = await forgejo.GetFileShaAsync(org, repo, "README.md", DefaultBranch, ct);
            if (readmeSha is not null) changes.Add(FileChange.Delete("README.md", readmeSha));
        }
        if (changes.Count == 0) return;
        await forgejo.ChangeFilesAsync(org, repo, DefaultBranch, "Seed site source", changes, authorName, authorEmail, ct);
    }

    /// <summary>Mirror an IDE save-delta to a git commit, resolving the current blob
    /// sha for each changed path. Best-effort: never throws — a git-side failure logs
    /// and returns null so it can't break the primary DB save. Returns the commit sha.</summary>
    public async Task<string?> CommitDeltaAsync(
        string repoFullName, string branch, string message,
        IReadOnlyDictionary<string, string> puts, IReadOnlyCollection<string> deletes,
        string? authorName, string? authorEmail, CancellationToken ct)
    {
        if (!Enabled) return null;
        try
        {
            var (org, repo) = Split(repoFullName);
            var changes = new List<FileChange>(puts.Count + deletes.Count);
            foreach (var (path, content) in puts)
            {
                var sha = await forgejo.GetFileShaAsync(org, repo, path, branch, ct);
                changes.Add(FileChange.Put(path, content, sha));
            }
            foreach (var path in deletes)
            {
                var sha = await forgejo.GetFileShaAsync(org, repo, path, branch, ct);
                if (sha is not null) changes.Add(FileChange.Delete(path, sha));
            }
            if (changes.Count == 0) return null;
            return (await forgejo.ChangeFilesAsync(org, repo, branch, message, changes, authorName, authorEmail, ct)).Sha;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Git mirror commit to {Repo}@{Branch} failed", repoFullName, branch);
            return null;
        }
    }

    /// <summary>Commit a create/update/delete batch to a branch; returns the new commit sha.</summary>
    public async Task<string> CommitAsync(
        string repoFullName, string branch, string message, IReadOnlyList<FileChange> changes,
        string? authorName, string? authorEmail, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        return (await forgejo.ChangeFilesAsync(org, repo, branch, message, changes, authorName, authorEmail, ct)).Sha;
    }

    public Task<Dictionary<string, string>> ReadFilesAsync(string repoFullName, string reference, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        return forgejo.ReadTreeAsync(org, repo, reference, ct);
    }

    /// <summary>Head commit sha of a branch (or null if missing).</summary>
    public Task<string?> HeadShaAsync(string repoFullName, string branch, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        return forgejo.GetBranchHeadAsync(org, repo, branch, ct);
    }

    /// <summary>Make the branch's tree exactly match <paramref name="desired"/> in one commit
    /// (create/update changed files, delete removed ones) and return the resulting head sha.
    /// Used at publish to guarantee git reflects the DB draft even if a mirror commit was missed.</summary>
    public async Task<string?> SyncAsync(
        string repoFullName, string branch, IReadOnlyDictionary<string, string> desired,
        string message, string? authorName, string? authorEmail, CancellationToken ct)
    {
        if (!Enabled) return null;
        return (await CommitTreeAsync(repoFullName, branch, desired, message, authorName, authorEmail, null, ct)).Sha;
    }

    /// <summary>
    /// Commits what turns the tree at <paramref name="onto"/> (a commit; the branch's head when null)
    /// into <paramref name="desired"/>. Only those files are written, each checked against what it was
    /// there: a commit that landed on the branch since keeps its other files, and one that changed the
    /// same file refuses this (<see cref="ForgejoApiException.BranchMoved"/>).
    /// </summary>
    /// <returns>The branch's commit, and whether it stands on more than <paramref name="onto"/>.</returns>
    public async Task<(string? Sha, bool Moved)> CommitTreeAsync(
        string repoFullName, string branch, IReadOnlyDictionary<string, string> desired,
        string message, string? authorName, string? authorEmail, string? onto, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        onto ??= await forgejo.GetBranchHeadAsync(org, repo, branch, ct);
        var current = await forgejo.TreeShasAsync(org, repo, onto ?? branch, ct);

        var changes = new List<FileChange>();
        foreach (var (path, content) in desired)
        {
            var sha = current.GetValueOrDefault(path);
            if (sha is not null && sha == BlobSha(content)) continue;
            // A binary file is held as text that does not read back to its bytes: the same text is no change.
            if (sha is not null && await forgejo.BlobTextAsync(org, repo, sha, ct) == content) continue;
            changes.Add(FileChange.Put(path, content, sha));
        }
        foreach (var (path, sha) in current)
        {
            // One Forgejo would not give (too large) was never in the draft: not a deletion.
            if (!desired.ContainsKey(path) && await forgejo.BlobTextAsync(org, repo, sha, ct) is not null) changes.Add(FileChange.Delete(path, sha));
        }

        if (changes.Count == 0) return (onto, false);
        var (committed, parent) = await forgejo.ChangeFilesAsync(org, repo, branch, message, changes, authorName, authorEmail, ct);
        return (committed, parent is not null && parent != onto);
    }

    /// <summary>The id git gives a file of this content.</summary>
    private static string BlobSha(string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
#pragma warning disable CA5350 // git's own object id, not a security decision
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData([.. System.Text.Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"), .. bytes]));
#pragma warning restore CA5350
    }

    /// <summary>Register (idempotently) the push webhook that triggers builds.</summary>
    public Task EnsureWebhookAsync(string repoFullName, CancellationToken ct, bool deletes = false)
    {
        var (org, repo) = Split(repoFullName);
        return forgejo.EnsurePushWebhookAsync(org, repo, _opts.WebhookUrl, _opts.WebhookSecret, ct, deletes);
    }

    /// <summary>
    /// Delete a site's repo when the site itself is deleted. Best-effort: the DCMS
    /// row is the source of truth for whether the site exists, so a Forgejo outage
    /// must not block the delete — it leaves an orphaned repo, which is recoverable,
    /// where a half-deleted site is not. Returns whether the repo actually went away.
    /// </summary>
    public async Task<bool> DeleteRepoAsync(string repoFullName, CancellationToken ct)
    {
        if (!Enabled) return false;
        var (org, repo) = Split(repoFullName);
        try
        {
            await forgejo.DeleteRepoAsync(org, repo, ct);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete Forgejo repo {Repo}; it is now orphaned.", repoFullName);
            return false;
        }
    }

    /// <summary>
    /// Delete a tenant's whole Forgejo org, once its site repos are gone. Best-effort
    /// for the same reason as <see cref="DeleteRepoAsync"/>: an orphaned org is tidy-up,
    /// a half-deleted tenant is not.
    /// </summary>
    public async Task<bool> DeleteOrgAsync(string tenantSlug, CancellationToken ct)
    {
        if (!Enabled) return false;
        var org = OrgFor(tenantSlug);
        try
        {
            await forgejo.DeleteOrgAsync(org, ct);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete Forgejo org {Org}; it is now orphaned.", org);
            return false;
        }
    }

    /// <summary>The git identity used for platform-made commits (to distinguish IDE/publish
    /// commits from external CLI pushes in the webhook).</summary>
    public string CommitterEmail => _opts.CommitterEmail;

    /// <summary>
    /// Whether people may push to a site's <c>release</c> themselves: not where the environment
    /// leaves the site to deployments (ADR 0026), whose code arrives only by a deployment's push.
    /// </summary>
    public Task LockReleaseAsync(string repoFullName, bool locked, CancellationToken ct, string branch = ReleaseBranch)
    {
        var (org, repo) = Split(repoFullName);
        return forgejo.ProtectBranchAsync(org, repo, branch, locked, ct);
    }

    /// <summary>HTTP + SSH clone URLs for the IDE clone panel.</summary>
    public (string Http, string Ssh) CloneUrls(string repoFullName)
    {
        var (org, repo) = Split(repoFullName);
        return (forgejo.HttpCloneUrl(org, repo), forgejo.SshCloneUrl(org, repo));
    }

    public Task<IReadOnlyList<ForgejoClient.BranchInfo>> BranchesAsync(string repoFullName, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        return forgejo.ListBranchesAsync(org, repo, ct);
    }

    /// <summary>Create <paramref name="newBranch"/> off <paramref name="fromBranch"/> (idempotent).</summary>
    public Task CreateBranchAsync(string repoFullName, string newBranch, string fromBranch, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        return forgejo.CreateBranchAsync(org, repo, newBranch, fromBranch, ct);
    }

    /// <summary>Ensure the release branch exists (create it off the default branch if
    /// missing). Idempotent and best-effort — used to back-fill repos provisioned
    /// before the release-branch model existed. Returns the release HEAD sha (or null).</summary>
    public async Task<string?> EnsureReleaseBranchAsync(string repoFullName, CancellationToken ct, string branch = ReleaseBranch)
    {
        if (!Enabled) return null;
        var (org, repo) = Split(repoFullName);
        var head = await forgejo.GetBranchHeadAsync(org, repo, branch, ct);
        if (head is not null) return head;
        try { await forgejo.CreateBranchAsync(org, repo, branch, DefaultBranch, ct); }
        catch (Exception ex) { logger.LogWarning(ex, "Release-branch ensure failed for {Repo}", repoFullName); }
        return await forgejo.GetBranchHeadAsync(org, repo, branch, ct);
    }

    public Task<IReadOnlyList<ForgejoClient.CommitInfo>> HistoryAsync(string repoFullName, string branch, int limit, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        return forgejo.ListCommitsAsync(org, repo, branch, limit, ct);
    }

    // ---------- merge (feature → release) ----------

    /// <summary>Diff summary of <paramref name="head"/> against <paramref name="base"/>
    /// (files the merge would bring), for the pre-merge review.</summary>
    public Task<ForgejoClient.CompareResult> CompareAsync(string repoFullName, string @base, string head, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        return forgejo.CompareAsync(org, repo, @base, head, ct);
    }

    /// <summary>Merge <paramref name="head"/> into <paramref name="base"/> with a real 3-way
    /// git merge. Clean changes on either side auto-merge; only files both sides changed to
    /// different content are conflicts. A clean merge advances <paramref name="base"/> (a push
    /// to <c>release</c> → build) and returns its sha; a conflict makes no commit and returns
    /// the unmerged files with base/ours/theirs content for resolution
    /// (<see cref="ResolveMergeAsync"/>).</summary>
    public async Task<MergeOutcome> MergeAsync(
        string repoFullName, string @base, string head, CancellationToken ct)
    {
        if (!Enabled) return new MergeOutcome(false, null, false, []);
        if (string.Equals(@base, ReleaseBranch, StringComparison.Ordinal) || @base.StartsWith("env/", StringComparison.Ordinal))
            await EnsureReleaseBranchAsync(repoFullName, ct, @base);

        var result = await MergeViaGitAsync(repoFullName, @base, head, resolutions: null, null, null, ct)
            ?? new GitMergeResult(false, null, []);
        if (result.UpToDate) return new MergeOutcome(false, await HeadShaAsync(repoFullName, @base, ct), true, []);
        if (result.Sha is not null) return new MergeOutcome(true, result.Sha, false, []);
        return new MergeOutcome(false, null, false, result.Conflicts);
    }

    /// <summary>Complete a conflicted merge of <paramref name="head"/> into
    /// <paramref name="base"/>: re-run the 3-way merge, overlay the caller's per-file
    /// resolutions (null content = delete) onto the auto-merged tree, and commit the genuine
    /// two-parent merge (→ build when base is <c>release</c>). Falls back to a single-parent
    /// tree-sync commit only if the git CLI is unusable. Null when a conflicting file was left undecided:
    /// nothing is written then.</summary>
    /// <param name="headFollows">Whether <paramref name="head"/> takes the merge as well. Only for a branch the
    /// caller may write: it is a write to it, so never the live branch merged into a working one.</param>
    public async Task<string?> ResolveMergeAsync(
        string repoFullName, string @base, string head, IReadOnlyDictionary<string, string?> resolutions,
        string? authorName, string? authorEmail, CancellationToken ct, bool headFollows = false)
    {
        try
        {
            var result = await MergeViaGitAsync(repoFullName, @base, head, resolutions, authorName, authorEmail, ct, headFollows);
            if (result?.Sha is not null) return result.Sha;
            if (result?.UpToDate == true) return await HeadShaAsync(repoFullName, @base, ct);
            if (result?.Conflicts.Count > 0) return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Two-parent merge via git CLI failed for {Repo} ({Head}→{Base}); falling back to tree-sync commit.",
                repoFullName, head, @base);
        }
        return await ResolveMergeCore(repoFullName, @base, head, resolutions, authorName, authorEmail, ct);
    }

    private async Task<string?> ResolveMergeCore(
        string repoFullName, string @base, string head, IReadOnlyDictionary<string, string?> resolutions,
        string? authorName, string? authorEmail, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        // Best-effort fallback: start from the head tree (so head's changes are kept) and
        // overlay the resolutions, then sync onto base. Loses two-parent topology but keeps content.
        var result = await forgejo.ReadTreeAsync(org, repo, head, ct);
        foreach (var (path, content) in resolutions)
        {
            if (content is null) result.Remove(path);
            else result[path] = content;
        }
        return await SyncAsync(repoFullName, @base, result, $"Merge {head} into {@base} (resolved)", authorName, authorEmail, ct);
    }

    /// <summary>Replay a working draft onto a branch whose HEAD has moved past
    /// <paramref name="baseSha"/> (the sha the draft was based on), at file granularity —
    /// the same model as <see cref="MergeAsync"/>. Starting from the current HEAD tree:
    /// a file only the user changed is applied; a file only the branch changed is kept;
    /// a file changed on both sides to <b>different</b> content is a conflict (both making
    /// the same change is not). Returns the merged file map and any true conflicts, so a
    /// commit onto a moved branch succeeds whenever the edits don't overlap.</summary>
    public async Task<ReconcileResult> ReconcileAsync(
        string repoFullName, string head, string baseSha,
        IReadOnlyDictionary<string, string> draft, CancellationToken ct)
    {
        var (org, repo) = Split(repoFullName);
        var baseTree = await forgejo.TreeShasAsync(org, repo, baseSha, ct);
        var headTree = await forgejo.TreeShasAsync(org, repo, head, ct);

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        var conflicts = new List<MergeFile>();
        // Only what differs is fetched: a file the branch left alone is as the draft has it.
        async Task<string?> TextAsync(string? sha) => sha is null ? null : await forgejo.BlobTextAsync(org, repo, sha, ct);

        foreach (var path in baseTree.Keys.Union(headTree.Keys, StringComparer.Ordinal).Union(draft.Keys, StringComparer.Ordinal))
        {
            var (b, h, d) = (baseTree.GetValueOrDefault(path), headTree.GetValueOrDefault(path), draft.GetValueOrDefault(path));
            // Compared as text when the ids differ: a binary file is held as text that does not read back to its bytes.
            var before = d is not null && b is not null && BlobSha(d) == b ? d : await TextAsync(b);
            if (d == before)                       // user didn't touch it → keep HEAD's version
            {
                if ((h == b ? d : await TextAsync(h)) is { } kept) merged[path] = kept;
                continue;
            }
            var theirs = h == b ? before : await TextAsync(h);
            if (h != b && theirs != d)             // both sides changed it, differently → conflict
            {
                conflicts.Add(new MergeFile(path, theirs, d, before));
                if (theirs is not null) merged[path] = theirs;
                continue;
            }
            if (d is not null) merged[path] = d;   // user's version (or deletion) is safe on top of HEAD
        }

        return new ReconcileResult(merged, conflicts);
    }

    private static (string Org, string Repo) Split(string fullName)
    {
        var i = fullName.IndexOf('/');
        return i < 0 ? (fullName, "") : (fullName[..i], fullName[(i + 1)..]);
    }

    // Forgejo org/repo names allow [A-Za-z0-9-_.]; collapse anything else from the
    // slug to a hyphen so the org name is always valid.
    private static string Sanitize(string s) => NonSlug().Replace(s, "-").Trim('-').ToLowerInvariant();

    [GeneratedRegex("[^A-Za-z0-9-_.]+")]
    private static partial Regex NonSlug();
}

/// <summary>Where a site's source lives in git.</summary>
public sealed record SiteRepoInfo(
    string RepoFullName, string DefaultBranch, string? HeadSha, string HttpCloneUrl, string SshCloneUrl);

/// <summary>Result of a merge attempt into the target (base) branch.</summary>
public sealed record MergeOutcome(bool Merged, string? Sha, bool UpToDate, IReadOnlyList<MergeFile> Conflicts);

/// <summary>Low-level result of the git-CLI merge (<see cref="SiteGitService.MergeViaGitAsync"/>).</summary>
internal sealed record GitMergeResult(bool UpToDate, string? Sha, IReadOnlyList<MergeFile> Conflicts);

/// <summary>A file in conflict, with each side's content (null = absent on that side):
/// <paramref name="ReleaseContent"/> = the base/target-branch version ("ours"),
/// <paramref name="BranchContent"/> = the incoming version ("theirs"),
/// <paramref name="BaseContent"/> = the common ancestor (for a 3-way view).</summary>
public sealed record MergeFile(string Path, string? ReleaseContent, string? BranchContent, string? BaseContent = null);

/// <summary>Result of replaying a working draft onto a moved branch
/// (<see cref="SiteGitService.ReconcileAsync"/>): the file map to commit, plus any files
/// changed on both sides that need manual resolution.</summary>
public sealed record ReconcileResult(IReadOnlyDictionary<string, string> Merged, IReadOnlyList<MergeFile> Conflicts);

/// <summary>The org has a repository of that name belonging to something else.</summary>
public sealed class RepoNameTakenException() : Exception("The repository name is taken.");
