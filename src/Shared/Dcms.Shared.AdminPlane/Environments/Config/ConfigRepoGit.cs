using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Dcms.AdminApi.Git;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// The configuration repository's git (ADR 0044), on a bare mirror: read a commit's whole tree,
/// write a commit from files, find merge bases, read history, and push a branch only if it is
/// still where the job found it. The runtime never reads git.
/// </summary>
/// <remarks>
/// With <paramref name="cacheRoot"/> the mirror is kept per repository and process and brought up
/// to date with one fetch on first use (ADR 0045 part 2); without it (bundles) it is a throwaway
/// clone. Only fetches and the bundle ref are serialised: reads and new objects are safe side by
/// side, and refs this instance fetches from elsewhere live under its own namespace.
/// </remarks>
public sealed class ConfigRepoGit(GitCli git, string remoteUrl, string? cacheRoot = null) : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);
    private static readonly Meter Meter = new("Dcms.Platform");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "dcms.git.duration", unit: "s", description: "Configuration git operations (clone, fetch, read-tree, push).");

    private readonly string _scope = Guid.NewGuid().ToString("N");
    private string? _dir;

    private bool Cached => cacheRoot is not null;

    /// <summary>The mirror: cloned on first use, fetched once per instance afterwards.</summary>
    private async Task<string> DirAsync(CancellationToken ct)
    {
        if (_dir is not null) return _dir;
        if (!Cached)
        {
            var temp = GitCli.TempDir("dcms-config");
            await TimedAsync("clone", () => git.RunAsync(temp, null, ct, "clone", "--bare", "--no-tags", "--quiet", remoteUrl, "."));
            return _dir = temp;
        }
        var dir = Path.Combine(cacheRoot!, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(remoteUrl)))[..32]);
        var gate = Gates.GetOrAdd(dir, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (Directory.Exists(Path.Combine(dir, "objects")))
            {
                var fetched = await TimedAsync("fetch", () => git.RunRawAsync(dir, null, ct, "fetch", "--prune", "--quiet", "origin",
                    "+refs/heads/*:refs/heads/*", "+refs/tags/*:refs/tags/*"));
                if (fetched.ExitCode == 0) return _dir = dir;
            }
            // First use, or a mirror git cannot bring up to date: start it again.
            GitCli.TryDeleteDir(dir);
            Directory.CreateDirectory(dir);
            await TimedAsync("clone", () => git.RunAsync(dir, null, ct, "clone", "--bare", "--quiet", remoteUrl, "."));
            return _dir = dir;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<T> TimedAsync<T>(string operation, Func<Task<T>> run)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await run();
        }
        finally
        {
            Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("operation", operation));
        }
    }

    /// <summary>Where <see cref="FetchAsync"/> keeps <paramref name="prefix"/>: this instance's own namespace, except the mirror's branches.</summary>
    private string RefsOf(string prefix) => prefix == "heads" ? "refs/heads/" : $"refs/dcms/{_scope}/{prefix}/";

    /// <summary>The commit a branch (or any revision) names, or null when there is none.</summary>
    public async Task<string?> ResolveAsync(string revision, CancellationToken ct)
    {
        var run = await git.RunRawAsync(await DirAsync(ct), null, ct, "rev-parse", "--verify", "--quiet", revision + "^{commit}");
        return run.ExitCode == 0 ? run.Stdout.Trim() : null;
    }

    /// <summary>Every file of <paramref name="commit"/>'s tree, by path: one listing and one batched read.</summary>
    public async Task<SortedDictionary<string, byte[]>> ReadTreeAsync(string commit, CancellationToken ct)
    {
        var dir = await DirAsync(ct);
        var started = Stopwatch.GetTimestamp();
        try
        {
            return await ReadTreeAsync(dir, commit, ct);
        }
        finally
        {
            Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("operation", "read-tree"));
        }
    }

    private async Task<SortedDictionary<string, byte[]>> ReadTreeAsync(string dir, string commit, CancellationToken ct)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var listing = await git.RunAsync(dir, null, ct, "ls-tree", "-r", "-z", "--full-tree", commit);
        var blobs = new List<(string Sha, string Path)>();
        foreach (var entry in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // "<mode> <type> <sha>\t<path>"
            var tab = entry.IndexOf('\t');
            var meta = entry[..tab].Split(' ');
            if (meta[1] == "blob") blobs.Add((meta[2], entry[(tab + 1)..]));
        }
        if (blobs.Count == 0) return files;
        var output = await git.RunBytesAsync(dir, null, Encoding.ASCII.GetBytes(string.Join('\n', blobs.Select(b => b.Sha)) + "\n"), ct,
            "cat-file", "--batch");
        // "<sha> blob <size>\n<bytes>\n" per object, in the order asked.
        var at = 0;
        foreach (var (_, path) in blobs)
        {
            var eol = Array.IndexOf(output, (byte)'\n', at);
            var header = Encoding.ASCII.GetString(output, at, eol - at).Split(' ');
            var size = int.Parse(header[2]);
            files[path] = output.AsSpan(eol + 1, size).ToArray();
            at = eol + 1 + size + 1;
        }
        return files;
    }

    /// <summary>
    /// A new commit holding exactly <paramref name="files"/>, on <paramref name="parents"/> (none:
    /// a root). Written into the clone only; <see cref="PushAsync"/> publishes it.
    /// </summary>
    public async Task<string> CommitAsync(IReadOnlyDictionary<string, byte[]> files, IReadOnlyList<string> parents, string message,
        (string Name, string Email) author, (string Name, string Email) committer, CancellationToken ct)
    {
        var dir = await DirAsync(ct);
        var work = GitCli.TempDir("dcms-config-tree");
        var index = Path.Combine(work, ".index");
        var tree = Path.Combine(work, "tree");
        try
        {
            Directory.CreateDirectory(tree);
            foreach (var (path, bytes) in files)
            {
                var full = Path.GetFullPath(Path.Combine(tree, path));
                if (!full.StartsWith(tree + Path.DirectorySeparatorChar, StringComparison.Ordinal) || path.Split('/').Contains(".git"))
                {
                    throw new InvalidOperationException($"'{path}' is not a path inside the repository.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllBytesAsync(full, bytes, ct);
            }
            var env = new Dictionary<string, string>(GitCli.CommitEnv(author.Name, author.Email, committer.Name, committer.Email))
            {
                ["GIT_INDEX_FILE"] = index,
            };
            string[] plain = ["-c", "core.autocrlf=false", "-c", "core.safecrlf=false", "--git-dir", dir, "--work-tree", tree];
            await git.RunAsync(tree, env, ct, [.. plain, "add", "--all", "--force", "."]);
            var treeSha = (await git.RunAsync(tree, env, ct, [.. plain, "write-tree"])).Trim();
            string[] commit = ["--git-dir", dir, "commit-tree", treeSha, .. parents.SelectMany(p => new[] { "-p", p }), "-m", message];
            return (await git.RunAsync(tree, env, ct, commit)).Trim();
        }
        finally
        {
            GitCli.TryDeleteDir(work);
        }
    }

    /// <summary>Every branch of <paramref name="remoteUrl"/> into this mirror, listed by <see cref="ListRefsAsync"/> under <paramref name="prefix"/>.</summary>
    public async Task FetchAsync(string remoteUrl, string prefix, CancellationToken ct) =>
        await git.RunAsync(await DirAsync(ct), null, ct, "fetch", "--no-tags", "--prune", "--quiet", remoteUrl, $"+refs/heads/*:{RefsOf(prefix)}*");

    /// <summary>The refs <see cref="FetchAsync"/> brought in under <paramref name="prefix"/> (<c>heads</c>: the repository's branches), by name, with their commits.</summary>
    public async Task<Dictionary<string, string>> ListRefsAsync(string prefix, CancellationToken ct)
    {
        var refs = RefsOf(prefix);
        var text = await git.RunAsync(await DirAsync(ct), null, ct, "for-each-ref", "--format=%(objectname) %(refname)", refs);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', 2))
            .ToDictionary(p => p[1][refs.Length..], p => p[0], StringComparer.Ordinal);
    }

    /// <summary>The tree <paramref name="revision"/> holds, or null when there is no such revision.</summary>
    public async Task<string?> TreeAsync(string revision, CancellationToken ct)
    {
        var run = await git.RunRawAsync(await DirAsync(ct), null, ct, "rev-parse", "--verify", "--quiet", revision + "^{tree}");
        return run.ExitCode == 0 ? run.Stdout.Trim() : null;
    }

    /// <summary>The best common ancestor of two commits, or null when their histories never meet.</summary>
    public async Task<string?> MergeBaseAsync(string a, string b, CancellationToken ct)
    {
        var run = await git.RunRawAsync(await DirAsync(ct), null, ct, "merge-base", a, b);
        return run.ExitCode == 0 ? run.Stdout.Trim() : null;
    }

    /// <summary>Whether <paramref name="ancestor"/> is in <paramref name="commit"/>'s history (or is it).</summary>
    public async Task<bool> IsAncestorAsync(string ancestor, string commit, CancellationToken ct) =>
        (await git.RunRawAsync(await DirAsync(ct), null, ct, "merge-base", "--is-ancestor", ancestor, commit)).ExitCode == 0;

    public sealed record LogEntry(string Sha, string AuthorName, string AuthorEmail, DateTimeOffset At, string Subject, IReadOnlyList<string> Parents);

    /// <summary>The commits of <paramref name="range"/> (<c>a..b</c>, or one commit and its history), oldest first.</summary>
    public async Task<List<LogEntry>> LogAsync(string range, CancellationToken ct, int max = 500, bool firstParent = false)
    {
        string[] args = ["log", "--reverse", $"--max-count={max}", "--format=%H%x1f%an%x1f%ae%x1f%aI%x1f%P%x1f%s%x1e",
            .. firstParent ? new[] { "--first-parent" } : [], range];
        var text = await git.RunAsync(await DirAsync(ct), null, ct, args);
        return text.Split('\x1e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(r => r.Split('\x1f'))
            .Select(f => new LogEntry(f[0], f[1], f[2], DateTimeOffset.Parse(f[3]), f[5],
                f[4].Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .ToList();
    }

    /// <summary>
    /// Moves <paramref name="branch"/> to <paramref name="commit"/> on the remote, but only while
    /// it still is at <paramref name="expected"/> (null: it must not exist yet). False when someone
    /// moved it first: the caller reads again rather than overwrite them.
    /// </summary>
    public async Task<bool> PushAsync(string branch, string commit, string? expected, CancellationToken ct)
    {
        var dir = await DirAsync(ct);
        var run = await TimedAsync("push", () => git.RunRawAsync(dir, null, ct, "push", "--quiet", "--porcelain",
            $"--force-with-lease=refs/heads/{branch}:{expected ?? ""}", "origin", $"{commit}:refs/heads/{branch}"));
        if (run.ExitCode == 0) return true;
        if (run.Stdout.Contains("[rejected]") || run.Stdout.Contains("stale info") || run.Stderr.Contains("stale info")) return false;
        throw new InvalidOperationException($"git push {branch} failed ({run.ExitCode}): {git.Redact(run.Stderr)}");
    }

    /// <summary>
    /// Deletes <paramref name="branch"/> from the remote by git, not Forgejo's API: a branch pushed
    /// moments ago may not be in Forgejo's branch table yet, and the API then answers 404. A branch
    /// already gone is no error.
    /// </summary>
    public async Task DeleteBranchAsync(string branch, CancellationToken ct)
    {
        var dir = await DirAsync(ct);
        var run = await TimedAsync("push", () => git.RunRawAsync(dir, null, ct, "push", "--quiet", "origin", $":refs/heads/{branch}"));
        if (run.ExitCode != 0 && !run.Stderr.Contains("remote ref does not exist"))
        {
            throw new InvalidOperationException($"git push :{branch} failed ({run.ExitCode}): {git.Redact(run.Stderr)}");
        }
    }

    /// <summary>The branch a package's bundle carries its commit on (ADR 0045 S4).</summary>
    public const string BundleBranch = "dcms-package";

    /// <summary>
    /// <paramref name="commit"/> and its history as a git bundle at <paramref name="path"/>, on
    /// <see cref="BundleBranch"/>: read back with <see cref="ConfigRepository.OpenBundle"/>, or
    /// into a repository with <see cref="FetchAsync"/>.
    /// </summary>
    public async Task BundleAsync(string commit, string path, CancellationToken ct)
    {
        var dir = await DirAsync(ct);
        // The bundle's branch is one name in a shared mirror (and a fetch prunes it): one bundle at a time.
        var gate = Cached ? Gates.GetOrAdd(dir, _ => new SemaphoreSlim(1, 1)) : null;
        if (gate is not null) await gate.WaitAsync(ct);
        try
        {
            await git.RunAsync(dir, null, ct, "update-ref", "refs/heads/" + BundleBranch, commit);
            await git.RunAsync(dir, null, ct, "bundle", "create", "--quiet", path, "refs/heads/" + BundleBranch);
            if (Cached) await git.RunAsync(dir, null, ct, "update-ref", "-d", "refs/heads/" + BundleBranch);
        }
        finally
        {
            gate?.Release();
        }
    }

    /// <summary>The version tags (<c>v…</c>) of the remote, by name, with their commits.</summary>
    public async Task<Dictionary<string, string>> TagsAsync(CancellationToken ct)
    {
        var text = await git.RunAsync(await DirAsync(ct), null, ct, "ls-remote", "--tags", "--refs", "origin", "refs/tags/v*");
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t', 2))
            .ToDictionary(p => p[1]["refs/tags/".Length..], p => p[0], StringComparer.Ordinal);
    }

    /// <summary>Tags <paramref name="commit"/> <paramref name="tag"/> on the remote; refused when the tag is there already.</summary>
    public async Task TagAsync(string tag, string commit, CancellationToken ct) =>
        await git.RunAsync(await DirAsync(ct), null, ct, "push", "--quiet", "origin", $"{commit}:refs/tags/{tag}");

    public async ValueTask DisposeAsync()
    {
        if (_dir is null) return;
        if (!Cached)
        {
            GitCli.TryDeleteDir(_dir);
            return;
        }
        // What this instance fetched from elsewhere goes; the mirror stays for the next one.
        try
        {
            var refs = await git.RunAsync(_dir, null, CancellationToken.None, "for-each-ref", "--format=delete %(refname)", $"refs/dcms/{_scope}/");
            if (refs.Length > 0) await git.RunBytesAsync(_dir, null, Encoding.UTF8.GetBytes(refs), CancellationToken.None, "update-ref", "--stdin");
        }
        catch (InvalidOperationException)
        {
            // Left behind, they only keep objects alive; the next clone of a broken mirror drops them.
        }
    }
}
