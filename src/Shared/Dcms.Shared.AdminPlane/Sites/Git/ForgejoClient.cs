using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// Thin typed client over the Forgejo (Gitea-compatible) REST API v1. Covers just
/// the operations the site git integration needs: provisioning orgs/repos, reading
/// and committing file trees, branches, commit history, archive download for the
/// builder, and webhook registration. Auth is a machine token sent as
/// "Authorization: token &lt;token&gt;". JSON is snake_case, matching the API.
/// </summary>
public sealed class ForgejoClient(HttpClient http, IOptions<ForgejoOptions> options, ILogger<ForgejoClient> logger)
{
    private readonly ForgejoOptions _opts = options.Value;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // ---------- orgs ----------

    /// <summary>Create the org if it does not already exist (private visibility).</summary>
    public async Task EnsureOrgAsync(string org, CancellationToken ct)
    {
        using var head = await http.GetAsync($"/api/v1/orgs/{Uri.EscapeDataString(org)}", ct);
        if (head.StatusCode == HttpStatusCode.OK) return;
        if (head.StatusCode != HttpStatusCode.NotFound) await ThrowFor(head, ct);

        using var res = await http.PostAsJsonAsync("/api/v1/orgs",
            new CreateOrgOption(org, org, "private"), Json, ct);
        // 201 created; 422 if it raced into existence between the check and create.
        if (res.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity))
            await ThrowFor(res, ct);
    }

    /// <summary>
    /// Delete an org. Forgejo refuses while it still owns repos, so callers delete
    /// the repos first. 404 counts as success so a half-finished tenant delete can
    /// simply be re-run.
    /// </summary>
    public async Task DeleteOrgAsync(string org, CancellationToken ct)
    {
        using var res = await http.DeleteAsync($"/api/v1/orgs/{Uri.EscapeDataString(org)}", ct);
        if (res.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return;
        await ThrowFor(res, ct);
    }

    // ---------- repos ----------

    public async Task<bool> RepoExistsAsync(string owner, string repo, CancellationToken ct)
    {
        using var res = await http.GetAsync($"/api/v1/repos/{owner}/{repo}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return false;
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
        return true;
    }

    /// <summary>The repo, or null when it does not exist.</summary>
    /// <summary>
    /// The repository <paramref name="repo"/> was renamed to, if it was: Forgejo answers the old name
    /// with a redirect, which the client follows without its token (and so to a 404). Asked here
    /// without following, the token kept, and only within the same owner.
    /// </summary>
    public async Task<RepoInfo?> RenamedToAsync(string owner, string repo, CancellationToken ct)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var once = new HttpClient(handler) { BaseAddress = http.BaseAddress };
        once.DefaultRequestHeaders.Authorization = http.DefaultRequestHeaders.Authorization;
        using var res = await once.GetAsync($"/api/v1/repos/{owner}/{repo}", ct);
        if ((int)res.StatusCode is < 300 or >= 400 || res.Headers.Location is not { } location) return null;
        var path = (location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?')[0]).TrimEnd('/');
        var prefix = $"/api/v1/repos/{owner}/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || path[prefix.Length..].Contains('/')) return null;
        return await GetRepoAsync(owner, Uri.UnescapeDataString(path[prefix.Length..]), ct);
    }

    public async Task<RepoInfo?> GetRepoAsync(string owner, string repo, CancellationToken ct)
    {
        using var res = await http.GetAsync($"/api/v1/repos/{owner}/{repo}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
        return await res.Content.ReadFromJsonAsync<RepoInfo>(Json, ct);
    }

    /// <summary>
    /// Permanently delete a repo, history included. Treats 404 as success so a
    /// site whose repo was already removed still deletes cleanly.
    /// </summary>
    public async Task DeleteRepoAsync(string owner, string repo, CancellationToken ct)
    {
        using var res = await http.DeleteAsync($"/api/v1/repos/{owner}/{repo}", ct);
        if (res.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return;
        await ThrowFor(res, ct);
    }

    /// <summary>Create an auto-initialised repo in the org and return it. Idempotent-ish:
    /// callers should check <see cref="RepoExistsAsync"/> first for the fast path.</summary>
    public async Task<RepoInfo> CreateRepoAsync(string org, string repo, string defaultBranch, CancellationToken ct, bool autoInit = true,
        string? description = null)
    {
        using var res = await http.PostAsJsonAsync($"/api/v1/orgs/{Uri.EscapeDataString(org)}/repos",
            new CreateRepoOption(repo, Private: true, AutoInit: autoInit, DefaultBranch: defaultBranch, Description: description), Json, ct);
        if (res.StatusCode != HttpStatusCode.Created) await ThrowFor(res, ct);
        return (await res.Content.ReadFromJsonAsync<RepoInfo>(Json, ct))!;
    }

    // ---------- branches ----------

    public async Task<IReadOnlyList<BranchInfo>> ListBranchesAsync(string owner, string repo, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<List<BranchInfo>>(
            $"/api/v1/repos/{owner}/{repo}/branches?limit=100", Json, ct);
        return list ?? [];
    }

    /// <summary>Head commit sha of a branch, or null if the branch does not exist.</summary>
    public async Task<string?> GetBranchHeadAsync(string owner, string repo, string branch, CancellationToken ct)
    {
        using var res = await http.GetAsync(
            $"/api/v1/repos/{owner}/{repo}/branches/{Uri.EscapeDataString(branch)}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
        var info = await res.Content.ReadFromJsonAsync<BranchInfo>(Json, ct);
        return info?.Commit?.Id;
    }

    /// <summary>Deletes a branch; one already gone is no error.</summary>
    public async Task DeleteBranchAsync(string owner, string repo, string branch, CancellationToken ct)
    {
        using var res = await http.DeleteAsync($"/api/v1/repos/{owner}/{repo}/branches/{Uri.EscapeDataString(branch)}", ct);
        if (res.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotFound)) await ThrowFor(res, ct);
    }

    public async Task CreateBranchAsync(string owner, string repo, string newBranch, string fromBranch, CancellationToken ct)
    {
        using var res = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/branches",
            new CreateBranchOption(newBranch, fromBranch), Json, ct);
        if (res.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity))
            await ThrowFor(res, ct);
    }

    /// <summary>Blob sha of a single file at a ref, or null if it doesn't exist.</summary>
    public async Task<string?> GetFileShaAsync(string owner, string repo, string path, string reference, CancellationToken ct)
    {
        using var res = await http.GetAsync(
            $"/api/v1/repos/{owner}/{repo}/contents/{path}?ref={Uri.EscapeDataString(reference)}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
        var meta = await res.Content.ReadFromJsonAsync<ContentMeta>(Json, ct);
        return meta?.Sha;
    }

    // ---------- file tree ----------

    /// <summary>Read every blob at a ref into a path→content map. Walks the recursive
    /// git tree, then fetches each blob (base64) — used to hydrate the IDE / builder.</summary>
    public async Task<Dictionary<string, string>> ReadTreeAsync(string owner, string repo, string reference, CancellationToken ct)
    {
        var read = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(await TreeShasAsync(owner, repo, reference, ct), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (entry, token) =>
            {
                if (await BlobTextAsync(owner, repo, entry.Value, token) is { } text) read[entry.Key] = text;
            });
        return new Dictionary<string, string>(read, StringComparer.Ordinal);
    }

    /// <summary>A tree's files and the id of each one's content: one request, whatever its size.</summary>
    public async Task<Dictionary<string, string>> TreeShasAsync(string owner, string repo, string reference, CancellationToken ct)
    {
        var tree = await http.GetFromJsonAsync<GitTree>(
            $"/api/v1/repos/{owner}/{repo}/git/trees/{Uri.EscapeDataString(reference)}?recursive=true&per_page=1000",
            Json, ct);
        return (tree?.Tree ?? []).Where(e => e.Type == "blob" && e.Path is not null).ToDictionary(e => e.Path!, e => e.Sha, StringComparer.Ordinal);
    }

    /// <summary>A file's content by its id; null when Forgejo does not give it (too large).</summary>
    public async Task<string?> BlobTextAsync(string owner, string repo, string sha, CancellationToken ct)
    {
        var blob = await http.GetFromJsonAsync<GitBlob>($"/api/v1/repos/{owner}/{repo}/git/blobs/{sha}", Json, ct);
        return blob?.Content is null ? null
            : blob.Encoding == "base64" ? Encoding.UTF8.GetString(Convert.FromBase64String(blob.Content)) : blob.Content;
    }

    /// <summary>Apply a batch of create/update/delete operations as one commit on a
    /// branch, and return the resulting commit and the one it was made on: the branch's head by then.</summary>
    public async Task<(string Sha, string? Parent)> ChangeFilesAsync(
        string owner, string repo, string branch, string message,
        IReadOnlyList<FileChange> changes, string? authorName, string? authorEmail, CancellationToken ct)
    {
        var identity = new CommitIdentity(
            authorName ?? _opts.CommitterName, authorEmail ?? _opts.CommitterEmail);
        var body = new ChangeFilesOptions(
            branch, message, changes,
            Author: identity,
            Committer: new CommitIdentity(_opts.CommitterName, _opts.CommitterEmail));
        using var res = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/contents", body, Json, ct);
        if (res.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK)) await ThrowFor(res, ct);
        var result = await res.Content.ReadFromJsonAsync<FilesResponse>(Json, ct);
        return result?.Commit is { } commit ? (commit.Sha, commit.Parents?.FirstOrDefault()?.Sha)
            : throw new InvalidOperationException("Forgejo change-files returned no commit sha.");
    }

    // ---------- history ----------

    public async Task<IReadOnlyList<CommitInfo>> ListCommitsAsync(
        string owner, string repo, string branch, int limit, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<List<CommitInfo>>(
            $"/api/v1/repos/{owner}/{repo}/commits?sha={Uri.EscapeDataString(branch)}&limit={limit}&stat=false",
            Json, ct);
        return list ?? [];
    }

    // ---------- compare / pull requests (merge) ----------

    /// <summary>Diff summary between two refs (files changed in <paramref name="head"/>
    /// relative to <paramref name="base"/>), for the pre-merge review.</summary>
    public async Task<CompareResult> CompareAsync(string owner, string repo, string @base, string head, CancellationToken ct)
    {
        // The `...` (three-dot) form compares head against the merge-base with base.
        var spec = $"{Uri.EscapeDataString(@base)}...{Uri.EscapeDataString(head)}";
        var res = await http.GetFromJsonAsync<CompareResult>(
            $"/api/v1/repos/{owner}/{repo}/compare/{spec}", Json, ct);
        return res ?? new CompareResult(0, []);
    }

    /// <summary>Open a pull request head → base and return it (with the computed
    /// mergeable flag). If one already exists (409), the open PR is returned instead.</summary>
    public async Task<PullInfo?> CreatePullAsync(
        string owner, string repo, string @base, string head, string title, string? body, CancellationToken ct)
    {
        using var res = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/pulls",
            new CreatePullOption(@base, head, title, body), Json, ct);
        if (res.StatusCode == HttpStatusCode.Created)
            return await res.Content.ReadFromJsonAsync<PullInfo>(Json, ct);

        if (res.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            // A PR for this head→base is already open — reuse it.
            var open = await http.GetFromJsonAsync<List<PullInfo>>(
                $"/api/v1/repos/{owner}/{repo}/pulls?state=open&limit=50", Json, ct) ?? [];
            return open.FirstOrDefault(p =>
                string.Equals(p.Head?.Ref, head, StringComparison.Ordinal) &&
                string.Equals(p.Base?.Ref, @base, StringComparison.Ordinal));
        }
        await ThrowFor(res, ct);
        return null;
    }

    /// <summary>The repository's open pull requests, every page.</summary>
    public async Task<List<PullSummary>> ListOpenPullsAsync(string owner, string repo, CancellationToken ct)
    {
        var path = $"/api/v1/repos/{owner}/{repo}/pulls?state=open";
        try
        {
            return await AllPagesAsync<PullSummary>(path, ct);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Forgejo now and then answers 404 for a repository it has (seen in CI on new ones): ask once more.
            logger.LogWarning("Forgejo answered 404 listing the pull requests of {Owner}/{Repo}; asking once more.", owner, repo);
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            return await AllPagesAsync<PullSummary>(path, ct);
        }
    }

    /// <summary>A pull request's reviews, oldest first, every page.</summary>
    public Task<List<PullReview>> ListReviewsAsync(string owner, string repo, long index, CancellationToken ct) =>
        AllPagesAsync<PullReview>($"/api/v1/repos/{owner}/{repo}/pulls/{index}/reviews", ct);

    /// <summary>A review by the bot, tied to <paramref name="commitId"/>: a comment, since nobody approves their own pull request.</summary>
    public async Task SubmitBotReviewAsync(string owner, string repo, long index, string commitId, string body, CancellationToken ct)
    {
        using var res = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/pulls/{index}/reviews",
            new { @event = "COMMENT", body, commit_id = commitId }, Json, ct);
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
    }

    // ---------- push mirrors (ADR 0044 GC4.7) ----------

    public sealed record PushMirror(string? RemoteName, string? RemoteAddress, string? LastUpdate, string? LastError, string? Interval, bool SyncOnCommit);
    private sealed record CreatePushMirrorOption(string RemoteAddress, string? RemoteUsername, string? RemotePassword, string Interval, bool SyncOnCommit);

    /// <summary>The repository's push mirrors. Forgejo keeps each mirror's credentials and never gives them back.</summary>
    public Task<List<PushMirror>> ListPushMirrorsAsync(string owner, string repo, CancellationToken ct) =>
        AllPagesAsync<PushMirror>($"/api/v1/repos/{owner}/{repo}/push_mirrors", ct);

    public async Task<PushMirror?> AddPushMirrorAsync(string owner, string repo, string address, string? username, string? password, string interval, CancellationToken ct)
    {
        using var res = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/push_mirrors",
            new CreatePushMirrorOption(address, username, password, interval, SyncOnCommit: true), Json, ct);
        if (res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created)) await ThrowFor(res, ct);
        return await res.Content.ReadFromJsonAsync<PushMirror>(Json, ct);
    }

    public async Task<bool> DeletePushMirrorAsync(string owner, string repo, string name, CancellationToken ct)
    {
        using var res = await http.DeleteAsync($"/api/v1/repos/{owner}/{repo}/push_mirrors/{Uri.EscapeDataString(name)}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return false;
        if (res.StatusCode != HttpStatusCode.NoContent) await ThrowFor(res, ct);
        return true;
    }

    /// <summary>Pushes every mirror of the repository now.</summary>
    public async Task SyncPushMirrorsAsync(string owner, string repo, CancellationToken ct)
    {
        using var res = await http.PostAsync($"/api/v1/repos/{owner}/{repo}/push_mirrors-sync", null, ct);
        if (res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent)) await ThrowFor(res, ct);
    }

    /// <summary>The bot's own login.</summary>
    public async Task<string> BotLoginAsync(CancellationToken ct) =>
        (await http.GetFromJsonAsync<UserInfo>("/api/v1/user", Json, ct))?.Login ?? throw new InvalidOperationException("Forgejo did not say who the bot is.");

    /// <summary>A repository of an organization, as its listing gives it.</summary>
    public sealed record OrgRepo(string Name, string FullName, bool Archived);

    /// <summary>Every repository of <paramref name="org"/>, archived ones included.</summary>
    public Task<List<OrgRepo>> ListOrgReposAsync(string org, CancellationToken ct) =>
        AllPagesAsync<OrgRepo>($"/api/v1/orgs/{Uri.EscapeDataString(org)}/repos", ct);

    private async Task<List<T>> AllPagesAsync<T>(string path, CancellationToken ct)
    {
        const int limit = 50;
        var all = new List<T>();
        for (var page = 1; page <= 100; page++)
        {
            var batch = await http.GetFromJsonAsync<List<T>>($"{path}{(path.Contains('?') ? '&' : '?')}limit={limit}&page={page}", Json, ct) ?? [];
            all.AddRange(batch);
            if (batch.Count < limit) return all;
        }
        throw new InvalidOperationException($"More than 5000 items at {path}.");
    }

    /// <summary>Fetch a pull request (its <c>mergeable</c> flag is computed lazily, so
    /// callers may need to re-read shortly after creation).</summary>
    public async Task<PullInfo?> GetPullAsync(string owner, string repo, long index, CancellationToken ct)
    {
        using var res = await http.GetAsync($"/api/v1/repos/{owner}/{repo}/pulls/{index}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
        return await res.Content.ReadFromJsonAsync<PullInfo>(Json, ct);
    }

    /// <summary>Merge a pull request with the given style (merge|squash|rebase). Returns
    /// true on success; false when the merge is blocked (conflict / not mergeable).</summary>
    public async Task<bool> MergePullAsync(string owner, string repo, long index, string style, CancellationToken ct)
    {
        using var res = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/pulls/{index}/merge",
            new MergePullOption(style), Json, ct);
        if (res.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent)
            return true;
        if (res.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.MethodNotAllowed)
            return false;
        await ThrowFor(res, ct);
        return false;
    }

    public async Task ClosePullAsync(string owner, string repo, long index, CancellationToken ct)
    {
        using var res = await http.PatchAsJsonAsync($"/api/v1/repos/{owner}/{repo}/pulls/{index}",
            new EditPullOption("closed"), Json, ct);
        if (res.StatusCode != HttpStatusCode.Created && res.StatusCode != HttpStatusCode.OK)
        {
            // Best-effort cleanup — a failure to close a stale PR must not break the flow.
            logger.LogWarning("Failed to close PR #{Index} on {Repo}: {Status}", index, $"{owner}/{repo}", res.StatusCode);
        }
    }

    // ---------- archive (builder) ----------

    /// <summary>Download a ref as a gzipped tarball (repo contents), for the offline build.</summary>
    public async Task<byte[]> GetArchiveAsync(string owner, string repo, string reference, CancellationToken ct)
    {
        using var res = await http.GetAsync(
            $"/api/v1/repos/{owner}/{repo}/archive/{Uri.EscapeDataString(reference)}.tar.gz",
            HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    // ---------- webhooks ----------

    /// <param name="deletes">Also Forgejo's <c>delete</c> event: a deleted branch is not reported as a push.</param>
    public async Task EnsurePushWebhookAsync(string owner, string repo, string url, string secret, CancellationToken ct, bool deletes = false)
    {
        string[] events = deletes ? ["push", "delete"] : ["push"];
        // Avoid duplicates: a hook already targeting this url is kept, its events widened when short.
        var existing = await http.GetFromJsonAsync<List<WebhookInfo>>(
            $"/api/v1/repos/{owner}/{repo}/hooks?limit=50", Json, ct) ?? [];
        var hook = existing.FirstOrDefault(h => h.Config is not null && h.Config.TryGetValue("url", out var u) && u == url);
        if (hook is not null)
        {
            if (events.All(e => hook.Events?.Contains(e) == true)) return;
            using var patch = await http.PatchAsJsonAsync($"/api/v1/repos/{owner}/{repo}/hooks/{hook.Id}", new { events, active = true }, Json, ct);
            if (!patch.IsSuccessStatusCode) await ThrowFor(patch, ct);
            return;
        }

        var body = new CreateHookOption(
            Type: "gitea", Active: true, Events: events,
            Config: new Dictionary<string, string>
            {
                ["url"] = url,
                ["content_type"] = "json",
                ["secret"] = secret,
            });
        using var res = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/hooks", body, Json, ct);
        if (res.StatusCode != HttpStatusCode.Created) await ThrowFor(res, ct);
    }

    // ---------- commit statuses ----------

    /// <summary>Sets <paramref name="context"/>'s status on a commit: pending, success, failure or error.</summary>
    public async Task SetCommitStatusAsync(string owner, string repo, string sha, string state, string context, string description, CancellationToken ct)
    {
        var body = new { state, context, description = description.Length > 255 ? description[..255] : description };
        using var res = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/statuses/{sha}", body, Json, ct);
        if (res.StatusCode != HttpStatusCode.Created) await ThrowFor(res, ct);
    }

    /// <summary>The latest state of <paramref name="context"/> on a commit; null when it has none.</summary>
    public async Task<string?> GetCommitStatusAsync(string owner, string repo, string sha, string context, CancellationToken ct)
    {
        // The plain list, its newest by id: the combined-status endpoint answers 500 now and then.
        var statuses = await http.GetFromJsonAsync<List<CommitStatusInfo>>($"/api/v1/repos/{owner}/{repo}/statuses/{sha}?limit=50", Json, ct);
        return statuses?.Where(s => s.Context == context).MaxBy(s => s.Id)?.Status;
    }

    public sealed record CommitStatusInfo(long Id, string? Context, string? Status);

    // ---------- branch protection ----------

    /// <summary>
    /// Lets only the bot push or merge pull requests into <paramref name="branch"/> (on), or anyone with write access again
    /// (off). Idempotent both ways.
    /// </summary>
    public async Task ProtectBranchAsync(string owner, string repo, string branch, bool on, CancellationToken ct)
    {
        var rule = $"/api/v1/repos/{owner}/{repo}/branch_protections/{Uri.EscapeDataString(branch)}";
        if (!on)
        {
            using var removed = await http.DeleteAsync(rule, ct);
            if (removed.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotFound)) await ThrowFor(removed, ct);
            return;
        }
        var bot = await http.GetFromJsonAsync<UserInfo>("/api/v1/user", Json, ct)
                  ?? throw new InvalidOperationException("Forgejo did not say who the bot is.");
        var body = new
        {
            rule_name = branch,
            enable_push = true,
            enable_push_whitelist = true,
            push_whitelist_usernames = new[] { bot.Login },
            // A pull request merged in Forgejo's UI is not a push: without this, anyone with
            // write could merge into the branch through one, around the push whitelist.
            enable_merge_whitelist = true,
            merge_whitelist_usernames = new[] { bot.Login },
        };
        // In place when it exists: no moment in which the branch is open.
        using var updated = await http.PatchAsJsonAsync(rule, body, Json, ct);
        if (updated.StatusCode == HttpStatusCode.OK) return;
        if (updated.StatusCode != HttpStatusCode.NotFound) await ThrowFor(updated, ct);
        using var created = await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/branch_protections", body, Json, ct);
        if (created.StatusCode != HttpStatusCode.Created) await ThrowFor(created, ct);
    }

    /// <summary>Whether a rule names exactly this branch.</summary>
    public async Task<bool> IsBranchProtectedAsync(string owner, string repo, string branch, CancellationToken ct)
    {
        using var res = await http.GetAsync($"/api/v1/repos/{owner}/{repo}/branch_protections/{Uri.EscapeDataString(branch)}", ct);
        if (res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NotFound)) await ThrowFor(res, ct);
        return res.StatusCode == HttpStatusCode.OK;
    }

    /// <summary>
    /// ADR 0045: lets <paramref name="username"/> push to the branches <paramref name="rule"/> (a glob,
    /// e.g. <c>development/**</c>) covers, or stops it; the bot always may. Creates the rule when it
    /// is missing. Forgejo 11 has no rule priority and picks among overlapping globs unreliably, so
    /// callers give it rules that never overlap; exact branch names are matched before any glob.
    /// Read-modify-write of the allow-list: callers take turns (<see cref="RepoAccessReconciler.ExclusiveAsync"/>).
    /// </summary>
    public async Task AllowPushAsync(string owner, string repo, string rule, string username, bool allowed, CancellationToken ct)
    {
        var path = $"/api/v1/repos/{owner}/{repo}/branch_protections/{Uri.EscapeDataString(rule)}";
        var bot = (await http.GetFromJsonAsync<UserInfo>("/api/v1/user", Json, ct)
                   ?? throw new InvalidOperationException("Forgejo did not say who the bot is.")).Login;
        using var current = await http.GetAsync(path, ct);
        if (current.StatusCode != HttpStatusCode.OK && current.StatusCode != HttpStatusCode.NotFound) await ThrowFor(current, ct);
        var exists = current.StatusCode == HttpStatusCode.OK;
        var list = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { bot };
        if (exists && (await current.Content.ReadFromJsonAsync<JsonElement>(ct)).TryGetProperty("push_whitelist_usernames", out var names)
            && names.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in names.EnumerateArray()) if (name.GetString() is { } n) list.Add(n);
        }
        var changed = allowed ? list.Add(username) : list.Remove(username);
        if (exists && !changed) return;
        var body = new
        {
            rule_name = rule,
            enable_push = true,
            enable_push_whitelist = true,
            push_whitelist_usernames = list.ToArray(),
            enable_merge_whitelist = true,
            merge_whitelist_usernames = list.ToArray(),
        };
        using var res = exists
            ? await http.PatchAsJsonAsync(path, body, Json, ct)
            : await http.PostAsJsonAsync($"/api/v1/repos/{owner}/{repo}/branch_protections", body, Json, ct);
        if (res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created)) await ThrowFor(res, ct);
    }

    /// <summary>Archives a repository: read-only, kept, out of the way (ADR 0044: a per-environment repository once unified).</summary>
    public async Task ArchiveRepoAsync(string owner, string repo, CancellationToken ct)
    {
        using var res = await http.PatchAsJsonAsync($"/api/v1/repos/{owner}/{repo}", new { archived = true }, Json, ct);
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
    }

    /// <summary>Renames a repository within its owner; Forgejo redirects the old address.</summary>
    public async Task RenameRepoAsync(string owner, string repo, string newName, CancellationToken ct)
    {
        using var res = await http.PatchAsJsonAsync($"/api/v1/repos/{owner}/{repo}", new { name = newName }, Json, ct);
        if (res.StatusCode != HttpStatusCode.OK) await ThrowFor(res, ct);
    }

    // ---------- users / collaborators (repo authorization) ----------

    /// <summary>Resolve a Forgejo username from an exact email match, or null if no
    /// account has that email yet (e.g. the user hasn't been provisioned/logged in).</summary>
    public async Task<string?> FindUsernameByEmailAsync(string email, CancellationToken ct)
    {
        var res = await http.GetFromJsonAsync<UserSearchResult>(
            $"/api/v1/users/search?q={Uri.EscapeDataString(email)}&limit=50", Json, ct);
        return res?.Data?.FirstOrDefault(u =>
            string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase))?.Login;
    }

    /// <summary>Grant a user collaborator access to a repo at the given permission
    /// ("read" | "write" | "admin"). Idempotent — re-adding updates the level.</summary>
    public async Task AddCollaboratorAsync(string owner, string repo, string username, string permission, CancellationToken ct)
    {
        using var res = await http.PutAsJsonAsync(
            $"/api/v1/repos/{owner}/{repo}/collaborators/{Uri.EscapeDataString(username)}",
            new AddCollaboratorOption(permission), Json, ct);
        if (res.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.Created or HttpStatusCode.OK))
            await ThrowFor(res, ct);
    }

    /// <summary>Revoke a user's collaborator access to a repo. A 404 (not a collaborator)
    /// is treated as success so reconciliation is idempotent.</summary>
    public async Task RemoveCollaboratorAsync(string owner, string repo, string username, CancellationToken ct)
    {
        using var res = await http.DeleteAsync(
            $"/api/v1/repos/{owner}/{repo}/collaborators/{Uri.EscapeDataString(username)}", ct);
        if (res.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotFound))
            await ThrowFor(res, ct);
    }

    /// <summary>List the current collaborator logins on a repo (excludes the owner org).</summary>
    public async Task<IReadOnlyList<string>> ListCollaboratorLoginsAsync(string owner, string repo, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<List<UserInfo>>(
            $"/api/v1/repos/{owner}/{repo}/collaborators?limit=100", Json, ct);
        return list?.Select(u => u.Login).ToList() ?? [];
    }

    /// <summary>The emails of an organization's team; none when there is no such team or organization.</summary>
    public async Task<List<string>> TeamEmailsAsync(string org, string team, CancellationToken ct)
    {
        try
        {
            var id = (await AllPagesAsync<TeamInfo>($"/api/v1/orgs/{org}/teams", ct)).FirstOrDefault(t => t.Name == team)?.Id;
            return id is null ? [] : (await AllPagesAsync<UserInfo>($"/api/v1/teams/{id}/members", ct)).Select(u => u.Email).OfType<string>().ToList();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }
    }

    /// <summary>
    /// Puts a user in, or takes them out of, the organization's team of that name, made (with no
    /// repository of its own) when missing. Forgejo lists an organization only to its team members;
    /// what the user may do there stays with their repository grants.
    /// </summary>
    public async Task SetTeamMemberAsync(string org, string team, string username, bool member, CancellationToken ct)
    {
        var id = (await AllPagesAsync<TeamInfo>($"/api/v1/orgs/{org}/teams", ct)).FirstOrDefault(t => t.Name == team)?.Id;
        if (id is null)
        {
            if (!member) return;
            using var created = await http.PostAsJsonAsync($"/api/v1/orgs/{org}/teams",
                new CreateTeamOption(team, "Everyone the workspace's repositories are open to.", "read", false, ["repo.code"]), Json, ct);
            if (!created.IsSuccessStatusCode) await ThrowFor(created, ct);
            id = (await created.Content.ReadFromJsonAsync<TeamInfo>(Json, ct))!.Id;
        }
        var path = $"/api/v1/teams/{id}/members/{Uri.EscapeDataString(username)}";
        using var res = member ? await http.PutAsync(path, null, ct) : await http.DeleteAsync(path, ct);
        if (res.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.OK) && !(res.StatusCode == HttpStatusCode.NotFound && !member))
            await ThrowFor(res, ct);
    }

    // ---------- clone URLs (for the IDE clone panel) ----------

    public string HttpCloneUrl(string owner, string repo) =>
        $"{_opts.PublicUrl.TrimEnd('/')}/{owner}/{repo}.git";

    public string SshCloneUrl(string owner, string repo) =>
        $"ssh://git@{_opts.SshHost}:{_opts.SshPort}/{owner}/{repo}.git";

    // ---------- helpers ----------

    private async Task ThrowFor(HttpResponseMessage res, CancellationToken ct)
    {
        var body = await res.Content.ReadAsStringAsync(ct);
        logger.LogError("Forgejo API {Method} {Uri} -> {Status}: {Body}",
            res.RequestMessage?.Method, res.RequestMessage?.RequestUri, (int)res.StatusCode, body);
        throw new ForgejoApiException(res.StatusCode, body);
    }

    // ---------- DTOs ----------

    private sealed record CreateOrgOption(string Username, string FullName, string Visibility);
    private sealed record CreateRepoOption(string Name, bool Private, bool AutoInit, string DefaultBranch, string? Description = null);
    private sealed record CreateBranchOption(
        [property: JsonPropertyName("new_branch_name")] string NewBranchName,
        [property: JsonPropertyName("old_branch_name")] string OldBranchName);

    /// <param name="Size">Kilobytes on disk, as Forgejo reports it.</param>
    public sealed record RepoInfo(long Id, string Name, string FullName, string DefaultBranch, string CloneUrl, string SshUrl, long Size = 0,
        string? Description = null);
    public sealed record BranchInfo(string Name, BranchCommit? Commit);
    public sealed record BranchCommit(string Id);

    private sealed record ContentMeta(string? Sha);
    private sealed record GitTree(List<GitTreeEntry>? Tree, bool Truncated);
    private sealed record GitTreeEntry(string? Path, string? Type, string Sha);
    private sealed record GitBlob(string? Content, string? Encoding);

    public sealed record CommitInfo(string Sha, RepoCommit? Commit, string? HtmlUrl, CommitAuthor? Author);
    public sealed record RepoCommit(string Message, CommitUser? Author);
    public sealed record CommitUser(string Name, string Email, DateTimeOffset Date);
    public sealed record CommitAuthor(string? Login, string? AvatarUrl);

    public sealed record CompareResult(
        [property: JsonPropertyName("total_commits")] int TotalCommits,
        [property: JsonPropertyName("files")] List<CompareFile>? Files);
    public sealed record CompareFile(
        [property: JsonPropertyName("filename")] string Filename,
        [property: JsonPropertyName("status")] string? Status);

    private sealed record CreatePullOption(string Base, string Head, string Title, string? Body);
    private sealed record MergePullOption([property: JsonPropertyName("Do")] string Do);
    private sealed record EditPullOption(string State);
    public sealed record PullInfo(
        long Number, bool? Mergeable,
        [property: JsonPropertyName("head")] PullRef? Head,
        [property: JsonPropertyName("base")] PullRef? Base);
    public sealed record PullRef([property: JsonPropertyName("ref")] string? Ref, [property: JsonPropertyName("sha")] string? Sha = null);
    public sealed record PullSummary(long Number, string? Title, [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("head")] PullRef? Head, [property: JsonPropertyName("base")] PullRef? Base, PullUser? User);
    public sealed record PullUser(string? Login, string? Email);
    public sealed record PullReview(string? State, [property: JsonPropertyName("commit_id")] string? CommitId, PullUser? User,
        bool Stale = false, bool Dismissed = false, string? Body = null);

    private sealed record ChangeFilesOptions(
        string Branch, string Message, IReadOnlyList<FileChange> Files,
        CommitIdentity Author, CommitIdentity Committer);
    private sealed record CommitIdentity(string Name, string Email);
    private sealed record FilesResponse(FileCommit? Commit);
    private sealed record FileCommit(string Sha, List<CommitParent>? Parents);
    private sealed record CommitParent(string Sha);

    private sealed record WebhookInfo(long Id, Dictionary<string, string>? Config, List<string>? Events);
    private sealed record CreateHookOption(string Type, bool Active, string[] Events, Dictionary<string, string> Config);

    private sealed record UserSearchResult(List<UserInfo>? Data, bool Ok);
    private sealed record UserInfo(long Id, string Login, string? Email);
    private sealed record TeamInfo(long Id, string Name);
    private sealed record CreateTeamOption(string Name, string Description, string Permission, bool IncludesAllRepositories, string[] Units);
    private sealed record AddCollaboratorOption(
        [property: JsonPropertyName("permission")] string Permission);
}

/// <summary>A single file operation in a <see cref="ForgejoClient.ChangeFilesAsync"/> batch.</summary>
public sealed record FileChange(
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("sha")] string? Sha)
{
    /// <summary>Create/update a text file (content is UTF-8, encoded base64 as the API requires).</summary>
    public static FileChange Put(string path, string content, string? sha) =>
        new(sha is null ? "create" : "update", path,
            Convert.ToBase64String(Encoding.UTF8.GetBytes(content)), sha);

    public static FileChange Delete(string path, string sha) => new("delete", path, null, sha);
}

public sealed class ForgejoApiException(HttpStatusCode status, string body)
    : Exception($"Forgejo API error {(int)status}: {body}")
{
    public HttpStatusCode Status { get; } = status;

    /// <summary>
    /// The branch, or a file of it, is not what the write was worked out on: someone's commit landed
    /// first. Forgejo says it as a 500 (its own push lost the race) or a 4xx (the file's id differs).
    /// </summary>
    public bool BranchMoved { get; } = new[] { "cannot lock ref", "sha does not match", "file already exists", "file does not exist", "fetch first", "non-fast-forward" }
        .Any(said => body.Contains(said, StringComparison.OrdinalIgnoreCase));
}
