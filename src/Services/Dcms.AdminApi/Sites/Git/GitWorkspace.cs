using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Data.Sites;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// The git side of one web-IDE workspace: a repository, its default branch, and each member's
/// working draft per branch. A Mode B site is one (its drafts are keyed by the site's id); a
/// plugin's repository is another (keyed by its <see cref="RepoBinding"/>'s id, ADR 0029). The
/// routes of both resolve their own owner and permissions, then hand the rest to
/// <see cref="GitWorkspaces"/>, so a site and a Functions repository behave the same in the IDE.
/// </summary>
/// <param name="Id">What drafts are keyed by (<see cref="SiteDraft.SiteId"/>).</param>
/// <param name="Announce">Tells whoever has the workspace open that a branch moved: (branch, sha, message, author, actor).</param>
/// <param name="AnnounceDraft">Tells the same account's other tabs that its draft moved; null where nobody listens.</param>
/// <param name="RefuseRelease">Whether a commit or merge onto <c>release</c> is refused here (a deployment-managed environment, a missing permission).</param>
/// <param name="CanEdit">Whether the caller may write working branches: a merge into release asks only for the right to publish.</param>
public sealed record GitWorkspace(
    Guid Id,
    Guid TenantId,
    string? RepoFullName,
    string DefaultBranch,
    Func<string, string?, string?, string?, Guid?, CancellationToken, Task> Announce,
    Func<DraftUpdate, CancellationToken, Task>? AnnounceDraft = null,
    Func<CancellationToken, Task<IResult?>>? RefuseRelease = null,
    string LiveBranch = SiteGitService.ReleaseBranch,
    Func<CancellationToken, Task<BranchOwnership>>? Ownership = null,
    Func<Task<bool>>? CanEdit = null)
{
    /// <summary>The effective branch of a request: the given one, else the workspace's default.</summary>
    public string Branch(string? branch) => string.IsNullOrWhiteSpace(branch) ? DefaultBranch : branch.Trim();

    /// <summary>The name a new branch gets: in this environment's namespace unless it is already its own.</summary>
    public async Task<string> NameForAsync(string wanted, CancellationToken ct) =>
        Ownership is null ? wanted : (await Ownership(ct)).NameFor(wanted);

    /// <summary>
    /// The branch a request means: <c>release</c> (or nothing) is this environment's live branch,
    /// whatever it is named where environments share the repository (ADR 0044).
    /// </summary>
    public string Live(string? branch) =>
        string.IsNullOrWhiteSpace(branch) || branch.Trim() == SiteGitService.ReleaseBranch ? LiveBranch : branch.Trim();

    /// <summary>
    /// A branch that is not this environment's code (ADR 0045): another environment's live or
    /// publishing branch, or a branch in its namespace. It changes there, and reaches this
    /// environment only by a deployment, never from this one's IDE.
    /// </summary>
    public async Task<IResult?> RefuseOtherEnvironmentAsync(string branch, CancellationToken ct) =>
        branch == LiveBranch || Ownership is null || (await Ownership(ct)).Owns(branch)
            ? null
            : Results.Conflict(new { error = $"{branch} is another environment's code: it changes there, and reaches this one only by a deployment." });
}

public sealed record SaveFilesRequest(int? BaseVersion, Dictionary<string, FileWrite>? Put, DeleteEntry[]? Delete, string? ClientId, string? Origin);
public sealed record FileWrite(string Content, string? BaseHash);
public sealed record DeleteEntry(string Path, string? BaseHash);
public sealed record GitRestoreRequest(string Sha);
/// <param name="Resolutions">Per conflicted file, the content to commit (null deletes it): the IDE's per-file resolution.</param>
public sealed record CommitRequest(string? Branch, string? TargetBranch, string? NewBranch, string Message, string? Description, string? Resolve,
    Dictionary<string, string?>? Resolutions = null);
public sealed record CreateBranchRequest(string Name, string? From);
public sealed record MergeRequest(string Head, string? Base, string? Strategy);
public sealed record ResolveMergeRequest(string Head, string? Base, Dictionary<string, string?>? Resolutions);

/// <summary>The IDE and source-control operations every <see cref="GitWorkspace"/> shares.</summary>
public static class GitWorkspaces
{
    /// <summary>
    /// The current user's working draft for a branch: the "being worked on" version autosaves
    /// flush into, decoupled from git (commits are explicit). A first open is seeded from the
    /// branch's HEAD (recording BaseSha for divergence detection at commit time), or from
    /// <paramref name="fallbackSeed"/> while there is no repository yet.
    /// </summary>
    public static async Task<IResult> LoadDraftAsync(
        GitWorkspace ws, string? branch, Func<Dictionary<string, string>>? fallbackSeed,
        SitesDbContext db, SiteGitService git, CurrentUser user, CancellationToken ct)
    {
        var userId = user.UserId ?? Guid.Empty;
        var b = ws.Branch(branch);
        // Another environment's branch (a stale choice of the IDE's) opens this environment's own instead.
        if (await ws.RefuseOtherEnvironmentAsync(b, ct) is not null)
            b = await ws.RefuseOtherEnvironmentAsync(ws.DefaultBranch, ct) is null ? ws.DefaultBranch : ws.LiveBranch;
        var draft = await db.Drafts.FirstOrDefaultAsync(d => d.SiteId == ws.Id && d.UserId == userId && d.Branch == b, ct);

        if (draft is null)
        {
            // Seed from git HEAD (or the fallback if the repo isn't ready).
            var headSha = ws.RepoFullName is not null ? await git.HeadShaAsync(ws.RepoFullName, b, ct) : null;
            var seeded = ws.RepoFullName is not null && headSha is not null
                ? await git.ReadFilesAsync(ws.RepoFullName, b, ct)
                : fallbackSeed?.Invoke() ?? new Dictionary<string, string>();
            // A freshly auto-initialised repo has only the placeholder README; treat that as
            // empty so the IDE seeds its starter instead of showing it.
            if (seeded.Count == 1 && seeded.ContainsKey("README.md")) seeded.Clear();
            draft = new SiteDraft
            {
                Id = Guid.NewGuid(),
                TenantId = ws.TenantId,
                SiteId = ws.Id,
                UserId = userId,
                Branch = b,
                DefinitionJson = SiteFileMap.Serialize(seeded),
                BaseSha = headSha,
                Version = 0,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            db.Drafts.Add(draft);
            await db.SaveChangesAsync(ct);
        }
        else if (ws.RepoFullName is not null && draft.BaseSha is not null
                 && await git.HeadShaAsync(ws.RepoFullName, b, ct) is { } head && head != draft.BaseSha)
        {
            // The branch moved without this draft (a deployment, a colleague, a `git push`). A
            // draft with no edits of its own follows it; one with edits stays, and committing
            // reconciles them onto the new head.
            // The commit it started from may be gone with a repository made again: then only a draft
            // that is what the branch has now can follow it.
            var based = await git.ReadBaseAsync(ws.RepoFullName, draft.BaseSha, ct)
                ?? await git.ReadFilesAsync(ws.RepoFullName, head, ct);
            if (based.Count == 1 && based.ContainsKey("README.md")) based = new Dictionary<string, string>(); // seeded as empty, above
            if (SiteFileMap.Parse(draft.DefinitionJson) is var mine && mine.Count == based.Count
                && mine.All(f => based.TryGetValue(f.Key, out var v) && v == f.Value))
            {
                draft.DefinitionJson = SiteFileMap.Serialize(await git.ReadFilesAsync(ws.RepoFullName, head, ct));
                draft.BaseSha = head;
                // Edited meanwhile (another tab): it stays as edited, and committing reconciles it.
                await TrySaveAsync(db, draft, ct);
            }
        }

        var files = SiteFileMap.Parse(draft.DefinitionJson);
        return Results.Ok(new
        {
            branch = b,
            baseSha = draft.BaseSha,
            version = draft.Version,
            files,
            hashes = SiteFileMap.HashAll(files),
        });
    }

    /// <summary>How often a commit is worked out again when others keep committing first.</summary>
    private const int CommitAttempts = 10;

    /// <summary>One commit at a time per branch in this process. Striped: unrelated branches may now and then share a turn.</summary>
    private static class CommitTurns
    {
        private static readonly SemaphoreSlim[] Stripes = [.. Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1))];

        public static async Task<IDisposable> TakeAsync(string branch, CancellationToken ct)
        {
            var stripe = Stripes[(uint)string.GetHashCode(branch, StringComparison.Ordinal) % Stripes.Length];
            await stripe.WaitAsync(ct);
            return new Turn(stripe);
        }

        private sealed class Turn(SemaphoreSlim stripe) : IDisposable
        {
            public void Dispose() => stripe.Release();
        }
    }

    /// <summary>
    /// Saves the draft as one more version of it. False when it was saved by someone else since it was
    /// read (<see cref="SiteDraft.Version"/>): it is read again, for the caller to redo its change.
    /// </summary>
    private static async Task<bool> TrySaveAsync(SitesDbContext db, SiteDraft draft, CancellationToken ct)
    {
        draft.Version++;
        draft.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await db.Entry(draft).ReloadAsync(ct);
            return false;
        }
    }

    /// <summary>
    /// Granular per-file save into the current user's working draft for a branch. Merges only
    /// the named files into the stored draft; each entry carries the hash the client last saw,
    /// so the same account editing the same file+branch from two tabs is reported as a conflict
    /// (409) instead of clobbering. Edits to different files just merge. No git write here.
    /// </summary>
    public static async Task<IResult> SaveFilesAsync(
        GitWorkspace ws, string? branch, SaveFilesRequest body, SitesDbContext db, CurrentUser user, CancellationToken ct)
    {
        var userId = user.UserId ?? Guid.Empty;
        var b = ws.Branch(branch);
        if (await ws.RefuseOtherEnvironmentAsync(b, ct) is { } other) return other;
        var draft = await db.Drafts.FirstOrDefaultAsync(d => d.SiteId == ws.Id && d.UserId == userId && d.Branch == b, ct);
        if (draft is null)
            return Results.BadRequest(new { error = "Open the branch before saving." });

        var put = body.Put ?? new Dictionary<string, FileWrite>();
        var del = body.Delete ?? [];

        foreach (var path in put.Keys.Concat(del.Select(d => d.Path)))
        {
            // A workspace owns its whole project, so nothing is off-limits beyond path-safety.
            if (!SiteFileMap.IsSafePath(path))
                return Results.BadRequest(new { error = $"Illegal path in file map: {path}" });
        }

        // Written against the draft as it was read: when another save (a second tab, the AI agent) or a
        // commit got in between, this one is worked out again on what that left.
        do
        {
            var files = SiteFileMap.Parse(draft.DefinitionJson);
            var conflicts = new List<object>();
            foreach (var (path, write) in put)
            {
                var current = files.TryGetValue(path, out var c) ? SiteFileMap.Hash(c) : null;
                if (write.BaseHash != current)
                    conflicts.Add(new { path, current = files.GetValueOrDefault(path) });
            }
            foreach (var d in del)
            {
                var current = files.TryGetValue(d.Path, out var c) ? SiteFileMap.Hash(c) : null;
                if (d.BaseHash != current)
                    conflicts.Add(new { path = d.Path, current = files.GetValueOrDefault(d.Path) });
            }
            if (conflicts.Count > 0)
                return Results.Json(
                    new { error = "conflict", version = draft.Version, conflicts },
                    statusCode: StatusCodes.Status409Conflict);

            foreach (var (path, write) in put) files[path] = write.Content;
            foreach (var d in del) files.Remove(d.Path);
            draft.DefinitionJson = SiteFileMap.Serialize(files);
        }
        while (!await TrySaveAsync(db, draft, ct));

        /*
         * Announce the write, so a second tab (or the AI agent, which writes through this same
         * endpoint) learns the draft moved while the author is still typing rather than when
         * their next save is refused. The payload names the actor and the new version; the
         * client ignores anything that is not its own draft or is an echo of what it holds.
         */
        if (ws.AnnounceDraft is { } announce)
        {
            await announce(new DraftUpdate(
                SiteId: ws.Id,
                Branch: b,
                Version: draft.Version,
                Paths: [.. put.Keys, .. del.Select(d => d.Path)],
                ActorUserId: user.UserId,
                OccurredAt: DateTimeOffset.UtcNow,
                // Echoed so the writing tab can recognise its own save. Clamped: this is
                // client-supplied and goes straight back out over the hub.
                ClientId: Truncate(body.ClientId, 64)), ct);
        }

        return Results.Ok(new
        {
            version = draft.Version,
            hashes = put.ToDictionary(kv => kv.Key, kv => SiteFileMap.Hash(kv.Value.Content)),
        });
    }

    public static async Task<IResult> BranchesAsync(GitWorkspace ws, SiteGitService git, CancellationToken ct)
    {
        if (ws.RepoFullName is null) return Results.Ok(Array.Empty<object>());
        var branches = await git.BranchesAsync(ws.RepoFullName, ct);
        // Only this environment's code: another's is neither edited nor merged from here.
        var ownership = ws.Ownership is { } load ? await load(ct) : null;
        return Results.Ok(branches.Where(b => ownership is null || ownership.Owns(b.Name)).Select(b => new { name = b.Name, sha = b.Commit?.Id }));
    }

    public static async Task<IResult> HistoryAsync(GitWorkspace ws, string? branch, int? limit, SiteGitService git, CancellationToken ct)
    {
        if (ws.RepoFullName is null) return Results.Ok(Array.Empty<object>());
        var commits = await git.HistoryAsync(ws.RepoFullName, ws.Branch(branch), Math.Clamp(limit ?? 50, 1, 100), ct);
        return Results.Ok(commits.Select(c => new
        {
            sha = c.Sha,
            shortSha = c.Sha.Length >= 7 ? c.Sha[..7] : c.Sha,
            message = c.Commit?.Message,
            author = c.Commit?.Author?.Name,
            date = c.Commit?.Author?.Date,
            htmlUrl = c.HtmlUrl,
            avatar = c.Author?.AvatarUrl,
        }));
    }

    /// <summary>
    /// Source-control "changes": the current user's working draft on a branch vs that branch's
    /// git HEAD. Content is included (both sides) so the Monaco diff needs no extra round-trip;
    /// oversized files return null content (marked truncated).
    /// </summary>
    public static async Task<IResult> ChangesAsync(
        GitWorkspace ws, string? branch, SitesDbContext db, CurrentUser user, SiteGitService git, CancellationToken ct)
    {
        if (ws.RepoFullName is null || !git.Enabled) return Results.Ok(Array.Empty<object>());

        var userId = user.UserId ?? Guid.Empty;
        var b = ws.Branch(branch);
        var draft = await db.Drafts.FirstOrDefaultAsync(d => d.SiteId == ws.Id && d.UserId == userId && d.Branch == b, ct);
        var draftFiles = draft is null ? new Dictionary<string, string>() : SiteFileMap.Parse(draft.DefinitionJson);
        var headFiles = await git.ReadFilesAsync(ws.RepoFullName, b, ct);

        const int maxDiffBytes = 512 * 1024;
        static string? Cap(string? s) => s is not null && s.Length <= maxDiffBytes ? s : null;

        var changes = new List<object>();
        foreach (var path in draftFiles.Keys.Union(headFiles.Keys).OrderBy(p => p, StringComparer.Ordinal))
        {
            var inHead = headFiles.TryGetValue(path, out var headContent);
            var inDraft = draftFiles.TryGetValue(path, out var draftContent);
            string status;
            if (inDraft && !inHead) status = "added";
            else if (!inDraft && inHead) status = "deleted";
            else if (headContent != draftContent) status = "modified";
            else continue; // unchanged
            changes.Add(new
            {
                path,
                status,
                headContent = Cap(headContent),
                draftContent = Cap(draftContent),
                truncated = (inHead && headContent!.Length > maxDiffBytes)
                            || (inDraft && draftContent!.Length > maxDiffBytes),
            });
        }
        return Results.Ok(changes);
    }

    /// <summary>
    /// Commits the current user's working draft (on <c>branch</c>) to that same branch, an
    /// existing <c>targetBranch</c>, or a fresh <c>newBranch</c>. The user is the git author; the
    /// platform is the committer. A commit to <c>release</c> fires the push webhook. Committing
    /// to the same branch after it moved underneath the draft replays the draft's edits onto the
    /// new head; a file changed on both sides is a 409 <c>branch-moved</c> unless
    /// <c>resolve</c> says whose version wins, or <c>resolutions</c> gives every such file's content.
    /// </summary>
    public static async Task<IResult> CommitAsync(
        GitWorkspace ws, CommitRequest body, SitesDbContext db, CurrentUser user, SiteGitService git, CancellationToken ct)
    {
        if (!git.Enabled) return Results.Problem("Git backend is not configured.", statusCode: 503);
        if (string.IsNullOrWhiteSpace(body.Message))
            return Results.BadRequest(new { error = "A commit message is required." });
        if (ws.RepoFullName is null)
            return Results.BadRequest(new { error = "This workspace has no git repository." });

        var userId = user.UserId ?? Guid.Empty;
        var sourceBranch = ws.Branch(body.Branch);
        if (await ws.RefuseOtherEnvironmentAsync(sourceBranch, ct) is { } foreign) return foreign;
        var draft = await db.Drafts.FirstOrDefaultAsync(d => d.SiteId == ws.Id && d.UserId == userId && d.Branch == sourceBranch, ct);
        if (draft is null) return Results.BadRequest(new { error = "Nothing to commit — open the branch first." });

        var target = !string.IsNullOrWhiteSpace(body.NewBranch) ? await ws.NameForAsync(body.NewBranch!.Trim(), ct)
            : string.IsNullOrWhiteSpace(body.TargetBranch) ? sourceBranch : body.TargetBranch!.Trim();
        // A release this environment leaves to deployments moves by a deployment only; the
        // platform commits as a git admin, past the branch's protection. Checked whichever way
        // the request names it: "creating" release reuses the branch there.
        if (target == SiteGitService.ReleaseBranch) target = ws.LiveBranch;
        if (await ws.RefuseOtherEnvironmentAsync(target, ct) is { } other) return other;
        if (target == ws.LiveBranch && ws.RefuseRelease is { } refuse && await refuse(ct) is { } refused)
        {
            return refused;
        }
        if (!string.IsNullOrWhiteSpace(body.NewBranch))
        {
            await git.CreateBranchAsync(ws.RepoFullName, target, sourceBranch, ct);
        }

        var message = string.IsNullOrWhiteSpace(body.Description)
            ? body.Message!.Trim()
            : body.Message!.Trim() + "\n\n" + body.Description!.Trim();
        var draftFiles = SiteFileMap.Parse(draft.DefinitionJson);
        IReadOnlyDictionary<string, string> toCommit;
        string? sha;

        // Commits to one branch take turns here, so they do not keep overtaking each other; another
        // replica or a `git push` still can, and then this is worked out again on the new head.
        using var turn = await CommitTurns.TakeAsync($"{ws.RepoFullName}@{target}", ct);
        for (var attempt = 1; ; attempt++)
        {
            toCommit = draftFiles;
            var head = await git.HeadShaAsync(ws.RepoFullName, target, ct);
            if (target == sourceBranch && draft.BaseSha is not null && head is not null && head != draft.BaseSha)
            {
                var reconcile = await git.ReconcileAsync(ws.RepoFullName, head, draft.BaseSha, draftFiles, ct);
                if (reconcile.Conflicts.Count > 0)
                {
                    var resolve = body.Resolve?.Trim().ToLowerInvariant();
                    // Resolutions must cover exactly the conflicts there are now: the branch may have moved again since.
                    var resolutions = body.Resolutions;
                    var resolvedEach = resolutions is not null
                        && reconcile.Conflicts.All(f => resolutions.ContainsKey(f.Path))
                        && resolutions.Keys.All(p => reconcile.Conflicts.Any(f => f.Path == p));
                    if (resolve is not ("mine" or "theirs") && !resolvedEach)
                        return Results.Json(
                            new
                            {
                                error = "branch-moved",
                                head,
                                files = reconcile.Conflicts.Select(f => new
                                {
                                    path = f.Path,
                                    // ReleaseContent = the branch's current version; BranchContent = your edit.
                                    branchContent = f.ReleaseContent,
                                    draftContent = f.BranchContent,
                                    baseContent = f.BaseContent,
                                }),
                            },
                            statusCode: StatusCodes.Status409Conflict);

                    // "theirs" is already reflected in reconcile.Merged (it holds HEAD's version
                    // for conflicting files); "mine" overlays the draft's version.
                    var merged = new Dictionary<string, string>(reconcile.Merged, StringComparer.Ordinal);
                    if (resolvedEach)
                        foreach (var (path, content) in resolutions!)
                        {
                            if (content is null) merged.Remove(path);
                            else merged[path] = content;
                        }
                    else if (resolve == "mine")
                        foreach (var f in reconcile.Conflicts)
                        {
                            if (f.BranchContent is null) merged.Remove(f.Path);
                            else merged[f.Path] = f.BranchContent;
                        }
                    toCommit = merged;
                }
                else
                {
                    toCommit = reconcile.Merged;
                }
            }

            try
            {
                (sha, var moved) = await git.CommitTreeAsync(ws.RepoFullName, target, toCommit, message, user.Name, user.Email, head, ct);
                // It stands on someone's commit to other files: the draft continues from both.
                if (moved && sha is not null) toCommit = await git.ReadFilesAsync(ws.RepoFullName, sha, ct);
                break;
            }
            catch (ForgejoApiException ex) when (ex.BranchMoved)
            {
                if (attempt == CommitAttempts)
                    return Results.Conflict(new { error = "Others are committing to this branch right now. Try again in a moment." });
                await Task.Delay(Random.Shared.Next(50, 150 * attempt), ct);
            }
        }

        // Committed here, the draft now equals the new head (with anything a reconcile pulled in).
        // Committed to another branch, the source reverts to its unchanged head, its draft clean again.
        var basedOn = target == sourceBranch ? sha : await git.HeadShaAsync(ws.RepoFullName, sourceBranch, ct);
        var clean = target == sourceBranch ? toCommit : await git.ReadFilesAsync(ws.RepoFullName, sourceBranch, ct);
        do
        {
            // What was saved into the draft while the commit ran stays in it, as edits on the new head.
            var files = new Dictionary<string, string>(clean, StringComparer.Ordinal);
            var now = SiteFileMap.Parse(draft.DefinitionJson);
            foreach (var path in now.Keys.Union(draftFiles.Keys, StringComparer.Ordinal))
            {
                var saved = now.GetValueOrDefault(path);
                if (saved == draftFiles.GetValueOrDefault(path)) continue;
                if (saved is null) files.Remove(path);
                else files[path] = saved;
            }
            (draft.DefinitionJson, draft.BaseSha) = (SiteFileMap.Serialize(files), basedOn);
        }
        while (!await TrySaveAsync(db, draft, ct));

        // Everyone else with the workspace open is told the branch moved — most of all whoever
        // edits the SAME branch, whose draft is now based on a commit that is no longer HEAD.
        await ws.Announce(target, sha, body.Message?.Trim(), user.Name ?? user.Email, user.UserId, ct);

        return Results.Ok(new { sha, branch = target });
    }

    /// <summary>Creates a branch off another (defaults to the workspace's default branch).</summary>
    public static async Task<IResult> CreateBranchAsync(GitWorkspace ws, CreateBranchRequest body, SiteGitService git, CancellationToken ct)
    {
        if (!git.Enabled) return Results.Problem("Git backend is not configured.", statusCode: 503);
        if (string.IsNullOrWhiteSpace(body.Name))
            return Results.BadRequest(new { error = "A branch name is required." });
        if (ws.RepoFullName is null)
            return Results.BadRequest(new { error = "This workspace has no git repository." });
        var from = ws.Branch(body.From);
        // Code comes into an environment by a deployment, never by branching another's.
        if (await ws.RefuseOtherEnvironmentAsync(from, ct) is { } other) return other;
        var name = await ws.NameForAsync(body.Name!.Trim(), ct);
        if (await ws.RefuseOtherEnvironmentAsync(name, ct) is { } taken) return taken;
        await git.CreateBranchAsync(ws.RepoFullName, name, from, ct);
        return Results.Ok(new { name, from });
    }

    /// <summary>Pre-merge review: what merging <c>head</c> into <c>base</c> (default release) would bring.</summary>
    public static async Task<IResult> CompareAsync(GitWorkspace ws, string head, string? @base, SiteGitService git, CancellationToken ct)
    {
        if (ws.RepoFullName is null || !git.Enabled || string.IsNullOrWhiteSpace(head))
            return Results.Ok(new { totalCommits = 0, files = Array.Empty<object>() });
        var b = ws.Live(@base);
        var cmp = await git.CompareAsync(ws.RepoFullName, b, head.Trim(), ct);
        return Results.Ok(new
        {
            totalCommits = cmp.TotalCommits,
            files = (cmp.Files ?? []).Select(f => new { path = f.Filename, status = f.Status }),
        });
    }

    /// <summary>
    /// Merges <c>head</c> into <c>base</c> (default release): a real 3-way merge, only true
    /// conflicts need resolution. A clean merge into release fires the push webhook.
    /// </summary>
    public static async Task<IResult> MergeAsync(GitWorkspace ws, MergeRequest body, CurrentUser user, SiteGitService git, CancellationToken ct)
    {
        if (!git.Enabled) return Results.Problem("Git backend is not configured.", statusCode: 503);
        if (string.IsNullOrWhiteSpace(body.Head))
            return Results.BadRequest(new { error = "A source branch is required." });
        if (ws.RepoFullName is null)
            return Results.BadRequest(new { error = "This workspace has no git repository." });

        var @base = ws.Live(body.Base);
        if (await ws.RefuseOtherEnvironmentAsync(@base, ct) is { } other) return other;
        if (await ws.RefuseOtherEnvironmentAsync(body.Head!.Trim(), ct) is { } foreign) return foreign;
        if (@base == ws.LiveBranch && ws.RefuseRelease is { } refuse && await refuse(ct) is { } refused)
            return refused;
        // Re-assert the webhook when shipping to release (recovers a repo whose initial hook
        // registration failed — otherwise the merge would never build).
        if (@base == ws.LiveBranch)
            try { await git.EnsureWebhookAsync(ws.RepoFullName, ct); } catch { /* best effort */ }

        var outcome = await git.MergeAsync(ws.RepoFullName, @base, body.Head!.Trim(), ct);
        if (outcome.Merged || outcome.UpToDate)
        {
            if (outcome.Merged)
                await ws.Announce(@base, outcome.Sha, $"Merge {body.Head!.Trim()} into {@base}", user.Name ?? user.Email, user.UserId, ct);
            return Results.Ok(new { merged = outcome.Merged, upToDate = outcome.UpToDate, sha = outcome.Sha });
        }
        return Results.Ok(new
        {
            merged = false,
            conflict = true,
            files = outcome.Conflicts.Select(f => new
            {
                path = f.Path,
                releaseContent = f.ReleaseContent,
                branchContent = f.BranchContent,
                baseContent = f.BaseContent,
            }),
        });
    }

    /// <summary>
    /// Completes a conflicted merge: the caller's per-file resolutions onto the auto-merged tree,
    /// committed as the two-parent merge. A null resolution deletes the file.
    /// </summary>
    public static async Task<IResult> ResolveMergeAsync(
        GitWorkspace ws, ResolveMergeRequest body, CurrentUser user, SiteGitService git, CancellationToken ct)
    {
        if (!git.Enabled) return Results.Problem("Git backend is not configured.", statusCode: 503);
        if (string.IsNullOrWhiteSpace(body.Head))
            return Results.BadRequest(new { error = "A source branch is required." });
        if (ws.RepoFullName is null)
            return Results.BadRequest(new { error = "This workspace has no git repository." });

        var @base = ws.Live(body.Base);
        if (await ws.RefuseOtherEnvironmentAsync(@base, ct) is { } other) return other;
        if (await ws.RefuseOtherEnvironmentAsync(body.Head!.Trim(), ct) is { } foreign) return foreign;
        if (@base == ws.LiveBranch && ws.RefuseRelease is { } refuse && await refuse(ct) is { } refused)
            return refused;
        var sha = await git.ResolveMergeAsync(
            ws.RepoFullName, @base, body.Head!.Trim(), body.Resolutions ?? new Dictionary<string, string?>(), user.Name, user.Email, ct,
            headFollows: @base == ws.LiveBranch && body.Head!.Trim() != @base && ws.CanEdit is { } canEdit && await canEdit());
        if (sha is null)
        {
            return Results.Conflict(new { error = "The merge was not made: a conflicting file is not decided yet, or the branch moved meanwhile. Look at the conflicts again, then settle every one." });
        }
        await ws.Announce(@base, sha, $"Merge {body.Head!.Trim()} into {@base}", user.Name ?? user.Email, user.UserId, ct);
        return Results.Ok(new { merged = true, sha });
    }

    /// <summary>
    /// Restores an earlier commit's tree into the current user's working draft on a branch. It
    /// does not commit: the user reviews the diff and commits explicitly.
    /// </summary>
    public static async Task<IResult> RestoreAsync(
        GitWorkspace ws, GitRestoreRequest body, string? branch, SitesDbContext db, CurrentUser user, SiteGitService git, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Sha))
            return Results.BadRequest(new { error = "A commit sha is required." });
        if (ws.RepoFullName is null || !git.Enabled)
            return Results.BadRequest(new { error = "This workspace has no git repository." });

        var userId = user.UserId ?? Guid.Empty;
        var b = ws.Branch(branch);
        if (await ws.RefuseOtherEnvironmentAsync(b, ct) is { } other) return other;
        var files = await git.ReadFilesAsync(ws.RepoFullName, body.Sha, ct);

        var draft = await db.Drafts.FirstOrDefaultAsync(d => d.SiteId == ws.Id && d.UserId == userId && d.Branch == b, ct);
        if (draft is null)
        {
            draft = new SiteDraft
            {
                Id = Guid.NewGuid(),
                TenantId = ws.TenantId,
                SiteId = ws.Id,
                UserId = userId,
                Branch = b,
                BaseSha = await git.HeadShaAsync(ws.RepoFullName, b, ct),
            };
            db.Drafts.Add(draft);
        }
        // Restoring replaces the draft, whatever it holds by now.
        do draft.DefinitionJson = SiteFileMap.Serialize(files);
        while (!await TrySaveAsync(db, draft, ct));

        return Results.Ok(new
        {
            branch = b,
            version = draft.Version,
            files,
            hashes = SiteFileMap.HashAll(files),
        });
    }

    /// <summary>
    /// Clamps a client-supplied string that is about to be broadcast over the hub: opaque to the
    /// server, compared only, but echoed to every watching connection, so never unbounded.
    /// </summary>
    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= max ? value : value[..max];
}
