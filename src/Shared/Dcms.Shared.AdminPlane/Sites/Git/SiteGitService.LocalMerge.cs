using System.Text;


namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// The one git operation the Forgejo REST API can't express: a real two-parent
/// merge commit when a feature branch conflicts with <c>release</c>. The Contents
/// API only makes single-parent commits, so a resolved merge would otherwise leave
/// the feature history detached from release. Here we drive the git CLI in a throwaway
/// clone to record the merge properly (release + head as parents), overlaying the
/// user's per-file resolutions, then push release (→ webhook build).
/// </summary>
public sealed partial class SiteGitService
{
    /// <summary>
    /// A real 3-way merge of <paramref name="head"/> into <paramref name="base"/> via the git
    /// CLI in a throwaway clone. Clean changes on either side auto-merge; only files that both
    /// sides changed to different content are conflicts. Two modes:
    /// <list type="bullet">
    /// <item><b>Detect</b> (<paramref name="resolutions"/> null): a clean merge is committed and
    /// pushed (returns its sha); a conflict returns the unmerged files with base/ours/theirs
    /// content and makes no commit.</item>
    /// <item><b>Resolve</b> (<paramref name="resolutions"/> given): re-runs the merge, overlays
    /// the caller's per-file resolutions (null = delete) onto the auto-merged tree, then commits
    /// the genuine two-parent merge and pushes.</item>
    /// </list>
    /// Returns null (caller may fall back) only when git is disabled.
    /// </summary>
    private async Task<GitMergeResult?> MergeViaGitAsync(
        string repoFullName, string @base, string head,
        IReadOnlyDictionary<string, string?>? resolutions,
        string? authorName, string? authorEmail, CancellationToken ct, bool headFollows = false)
    {
        if (!Enabled) return null;
        var (org, repo) = Split(repoFullName);

        var work = Path.Combine(Path.GetTempPath(), "dcms-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var url = CloneUrl(org, repo);
            // A normal (non-single-branch) clone fetches every branch tip, so origin/<head>
            // is present for the merge below.
            await RunGitAsync(work, null, ct, "clone", "--branch", @base, "--no-tags", url, ".");

            // Nothing to do if head is already contained in base.
            var ahead = (await RunGitAsync(work, null, ct, "rev-list", "--count", $"HEAD..origin/{head}")).Trim();
            if (ahead == "0") return new GitMergeResult(UpToDate: true, Sha: null, Conflicts: []);

            var env = CommitEnv(
                authorName ?? _opts.CommitterName, authorEmail ?? _opts.CommitterEmail,
                _opts.CommitterName, _opts.CommitterEmail);

            // Attempt the real merge. A conflict exits non-zero and leaves unmerged paths.
            var merge = await RunGitRawAsync(work, env, ct, "merge", "--no-ff", "--no-commit", "origin/" + head);
            var unmerged = (await RunGitAsync(work, null, ct, "diff", "--name-only", "--diff-filter=U"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (resolutions is null)
            {
                if (unmerged.Length > 0)
                {
                    var conflicts = new List<MergeFile>(unmerged.Length);
                    foreach (var path in unmerged)
                    {
                        conflicts.Add(new MergeFile(
                            path,
                            await ShowStageAsync(work, 2, path, ct),   // ours = base branch
                            await ShowStageAsync(work, 3, path, ct),   // theirs = head branch
                            await ShowStageAsync(work, 1, path, ct)));  // base = merge-base
                    }
                    return new GitMergeResult(UpToDate: false, Sha: null, Conflicts: conflicts);
                }
                if (merge.ExitCode != 0)
                {
                    // Failed for a reason other than content conflict (e.g. bad ref).
                    throw new InvalidOperationException($"git merge failed: {Redact(merge.Stderr)}");
                }
                // Clean merge: commit the two-parent merge and push.
            }
            else
            {
                if (unmerged.Except(resolutions.Keys, StringComparer.Ordinal).ToList() is { Count: > 0 } open)
                {
                    return new GitMergeResult(UpToDate: false, Sha: null, Conflicts: [.. open.Select(path => new MergeFile(path, null, null, null))]);
                }
                // Only what is in conflict: the rest is the merge's own, not the caller's to rewrite.
                await StageAsync(work, unmerged.ToDictionary(path => path, path => resolutions[path]), ct);
            }

            await RunGitAsync(work, env, ct, "commit", "-m", $"Merge {head} into {@base}");
            await RunGitAsync(work, null, ct, "push", "origin", "HEAD:" + @base);
            if (headFollows)
            {
                // What was settled belongs to the branch it was written on too, or the next change to
                // that file meets the same conflict again. Never forced: a branch that has moved on
                // since keeps its own commits, and takes this with its next merge.
                await RunGitRawAsync(work, null, ct, "push", "origin", "HEAD:refs/heads/" + head);
            }
            var sha = (await RunGitAsync(work, null, ct, "rev-parse", "HEAD")).Trim();
            return new GitMergeResult(UpToDate: false, Sha: string.IsNullOrEmpty(sha) ? null : sha, Conflicts: []);
        }
        finally
        {
            TryDeleteDir(work);
        }
    }

    /// <summary>
    /// Puts commit <paramref name="sha"/> on <paramref name="targetRepo"/>'s <paramref name="branch"/>,
    /// fetching it from the first of <paramref name="sourceRepos"/> that has it: how a site's code
    /// moves between a workspace's environments (ADR 0026), whose repositories live side by side on
    /// the same Forgejo. Forced, because what the branch held was reviewed before this was asked
    /// for. Returns false when no source has the commit.
    /// </summary>
    public async Task<bool> TransplantAsync(
        IReadOnlyList<string> sourceRepos, string targetRepo, string sha, string branch, CancellationToken ct)
    {
        if (!Enabled) return false;
        var work = Path.Combine(Path.GetTempPath(), "dcms-transplant-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            await RunGitAsync(work, null, ct, "init", "--bare", "--quiet", ".");
            foreach (var (org, repo) in sourceRepos.Prepend(targetRepo).Select(Split))
            {
                await RunGitRawAsync(work, null, ct, "fetch", "--no-tags", "--quiet", CloneUrl(org, repo), "+refs/heads/*:refs/remotes/x/*");
                if ((await RunGitRawAsync(work, null, ct, "cat-file", "-e", sha + "^{commit}")).ExitCode == 0)
                {
                    var (targetOrg, targetName) = Split(targetRepo);
                    await RunGitAsync(work, null, ct, "push", "--force", "--quiet", CloneUrl(targetOrg, targetName), $"{sha}:refs/heads/{branch}");
                    return true;
                }
            }
            return false;
        }
        finally
        {
            TryDeleteDir(work);
        }
    }

    /// <summary>
    /// Makes <paramref name="targetRepo"/>'s <paramref name="branch"/> hold exactly the files of
    /// commit <paramref name="sha"/> (fetched from the first of <paramref name="sourceRepos"/> that
    /// has it) as one commit on top of what the branch held: a fast-forward, so a release a locked
    /// environment protects takes it (Forgejo refuses a protected branch every force push), and the
    /// environment's release history is its deployments, never rewritten. Returns the branch's
    /// head, or null when no source has the commit.
    /// </summary>
    public async Task<string?> PutTreeAsync(
        IReadOnlyList<string> sourceRepos, string targetRepo, string sha, string branch, string message, CancellationToken ct)
    {
        if (!Enabled) return null;
        var (org, repo) = Split(targetRepo);
        var work = Path.Combine(Path.GetTempPath(), "dcms-tree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            await RunGitAsync(work, null, ct, "clone", "--branch", branch, "--no-tags", "--quiet", CloneUrl(org, repo), ".");
            var index = 0;
            foreach (var (sourceOrg, sourceName) in sourceRepos.Select(Split))
            {
                if ((await RunGitRawAsync(work, null, ct, "cat-file", "-e", sha + "^{commit}")).ExitCode == 0) break;
                await RunGitRawAsync(work, null, ct, "fetch", "--no-tags", "--quiet", CloneUrl(sourceOrg, sourceName), $"+refs/heads/*:refs/remotes/s{index++}/*");
            }
            if ((await RunGitRawAsync(work, null, ct, "cat-file", "-e", sha + "^{commit}")).ExitCode != 0) return null;
            var head = (await RunGitAsync(work, null, ct, "rev-parse", "HEAD")).Trim();
            var tree = (await RunGitAsync(work, null, ct, "rev-parse", sha + "^{tree}")).Trim();
            if ((await RunGitAsync(work, null, ct, "rev-parse", "HEAD^{tree}")).Trim() == tree) return head;
            // The commit itself where the branch is behind it (ADR 0044: environments sharing one
            // repository then hold the very same commit); a new commit with its files otherwise.
            if ((await RunGitRawAsync(work, null, ct, "merge-base", "--is-ancestor", "HEAD", sha)).ExitCode == 0)
            {
                await RunGitAsync(work, null, ct, "push", "--quiet", "origin", $"{sha}:refs/heads/{branch}");
                return sha;
            }
            var env = CommitEnv(_opts.CommitterName, _opts.CommitterEmail, _opts.CommitterName, _opts.CommitterEmail);
            var commit = (await RunGitAsync(work, env, ct, "commit-tree", tree, "-p", head, "-m", message)).Trim();
            await RunGitAsync(work, null, ct, "push", "--quiet", "origin", $"{commit}:refs/heads/{branch}");
            return commit;
        }
        finally
        {
            TryDeleteDir(work);
        }
    }

    /// <summary>
    /// Lays what changed between <paramref name="from"/> and <paramref name="to"/> onto
    /// <paramref name="targetRepo"/>'s <paramref name="branch"/> as one commit, a three-way merge:
    /// how a feature's code reaches an environment whose code has moved on since the feature
    /// branched (ADR 0026) — only the feature's changes, none of what came before it. Both commits
    /// are fetched from <paramref name="sourceRepos"/>. Never forced: the result descends from what
    /// the branch held. Files both sides changed in the same places are returned, and nothing is pushed.
    /// </summary>
    public async Task<GitRangeResult> ApplyRangeAsync(
        IReadOnlyList<string> sourceRepos, string targetRepo, string from, string to, string branch, string message, CancellationToken ct)
    {
        if (!Enabled) return new GitRangeResult(Found: false, Sha: null, Conflicts: []);
        var (org, repo) = Split(targetRepo);
        var work = Path.Combine(Path.GetTempPath(), "dcms-range-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            await RunGitAsync(work, null, ct, "clone", "--branch", branch, "--no-tags", "--quiet", CloneUrl(org, repo), ".");
            var index = 0;
            foreach (var (sourceOrg, sourceName) in sourceRepos.Select(Split))
            {
                await RunGitRawAsync(work, null, ct, "fetch", "--no-tags", "--quiet", CloneUrl(sourceOrg, sourceName), $"+refs/heads/*:refs/remotes/s{index++}/*");
            }
            foreach (var sha in new[] { from, to })
            {
                if ((await RunGitRawAsync(work, null, ct, "cat-file", "-e", sha + "^{commit}")).ExitCode != 0)
                {
                    return new GitRangeResult(Found: false, Sha: null, Conflicts: []);
                }
            }
            if ((await RunGitAsync(work, null, ct, "diff", "--name-only", from, to)).Trim().Length == 0)
            {
                return new GitRangeResult(Found: true, Sha: (await RunGitAsync(work, null, ct, "rev-parse", "HEAD")).Trim(), Conflicts: []);
            }
            // A three-way merge of the trees with the range's start as the base, as a cherry-pick of
            // the range would: what both sides changed alike (the same file deleted on each) is clean.
            var merged = await RunGitRawAsync(work, null, ct, "merge-tree", "--write-tree", "--name-only", "--no-messages", "--merge-base", from, "HEAD", to);
            var lines = merged.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (merged.ExitCode != 0)
            {
                return new GitRangeResult(Found: true, Sha: null,
                    Conflicts: merged.ExitCode == 1 && lines.Length > 1 ? lines[1..] : [Redact(merged.Stderr).Trim()]);
            }
            var head = (await RunGitAsync(work, null, ct, "rev-parse", "HEAD")).Trim();
            if ((await RunGitAsync(work, null, ct, "rev-parse", "HEAD^{tree}")).Trim() == lines[0])
            {
                return new GitRangeResult(Found: true, Sha: head, Conflicts: []); // already here
            }
            var env = CommitEnv(_opts.CommitterName, _opts.CommitterEmail, _opts.CommitterName, _opts.CommitterEmail);
            var commit = (await RunGitAsync(work, env, ct, "commit-tree", lines[0], "-p", head, "-m", message)).Trim();
            await RunGitAsync(work, null, ct, "push", "--quiet", "origin", $"{commit}:refs/heads/{branch}");
            return new GitRangeResult(Found: true, Sha: commit, Conflicts: []);
        }
        finally
        {
            TryDeleteDir(work);
        }
    }

    /// <summary>Content of a conflicted file at a merge stage (1=base, 2=ours, 3=theirs),
    /// or null if the file is absent at that stage (add/add, delete/modify, …).</summary>
    private async Task<string?> ShowStageAsync(string workDir, int stage, string path, CancellationToken ct)
    {
        var result = await RunGitRawAsync(workDir, null, ct, "show", $":{stage}:{path}");
        return result.ExitCode == 0 ? result.Stdout : null;
    }

    /// <summary>
    /// Stages what somebody decided for each file (null: deleted). The paths are theirs, so nothing is
    /// written to disk: git refuses one that leaves the repository or enters <c>.git</c>, whose config
    /// is commands it runs, and a link in the tree cannot send the write anywhere else.
    /// </summary>
    private async Task StageAsync(string workDir, IReadOnlyDictionary<string, string?> resolutions, CancellationToken ct)
    {
        foreach (var (path, content) in resolutions)
        {
            if (content is null)
            {
                await RunGitAsync(workDir, null, ct, "update-index", "--force-remove", "--", path);
                continue;
            }
            var blob = Encoding.ASCII.GetString(await Git.RunBytesAsync(workDir, null, Encoding.UTF8.GetBytes(content), ct, "hash-object", "-w", "--stdin")).Trim();
            await RunGitAsync(workDir, null, ct, "update-index", "--add", "--cacheinfo", $"100644,{blob},{path}");
        }
    }

    private string CloneUrl(string org, string repo)
    {
        var uri = new Uri(_opts.BaseUrl);
        return $"{uri.Scheme}://{uri.Authority}/{org}/{repo}.git";
    }

    private Dcms.AdminApi.Git.GitCli Git => _gitCli ??= new(_opts.Token);
    private Dcms.AdminApi.Git.GitCli? _gitCli;

    private static Dictionary<string, string> CommitEnv(
        string authorName, string authorEmail, string committerName, string committerEmail) =>
        Dcms.AdminApi.Git.GitCli.CommitEnv(authorName, authorEmail, committerName, committerEmail);

    private Task<string> RunGitAsync(
        string workDir, IReadOnlyDictionary<string, string>? env, CancellationToken ct, params string[] args) =>
        Git.RunAsync(workDir, env, ct, args);

    private async Task<GitRun> RunGitRawAsync(
        string workDir, IReadOnlyDictionary<string, string>? env, CancellationToken ct, params string[] args)
    {
        var run = await Git.RunRawAsync(workDir, env, ct, args);
        return new GitRun(run.ExitCode, run.Stdout, run.Stderr);
    }

    private readonly record struct GitRun(int ExitCode, string Stdout, string Stderr);

    private string Redact(string s) => Git.Redact(s);

    private static void TryDeleteDir(string dir) => Dcms.AdminApi.Git.GitCli.TryDeleteDir(dir);
}

/// <param name="Found">Whether both commits were found in the given repositories.</param>
/// <param name="Sha">The branch's new head; null when nothing was pushed.</param>
/// <param name="Conflicts">Files both sides changed in the same places.</param>
public sealed record GitRangeResult(bool Found, string? Sha, IReadOnlyList<string> Conflicts);
