using System.Text;
using Dcms.AdminApi.Environments.Config;
using Dcms.AdminApi.Git;

namespace Dcms.UnitTests.Config;

/// <summary>ADR 0044 GC1.1: the configuration repository's git, against a bare repository on disk.</summary>
public sealed class ConfigRepoGitTests : IAsyncLifetime
{
    private static readonly (string, string) Me = ("Ada", "ada@dcms.test");
    private static readonly (string, string) Bot = ("DCMS", "bot@dcms.test");
    private readonly GitCli _git = new(null);
    private readonly string _remote = GitCli.TempDir("dcms-remote");

    public async ValueTask InitializeAsync() => await _git.RunAsync(_remote, null, default, "init", "--bare", "--quiet");

    public ValueTask DisposeAsync()
    {
        GitCli.TryDeleteDir(_remote);
        return ValueTask.CompletedTask;
    }

    private static SortedDictionary<string, byte[]> Files(params (string Path, string Text)[] files) =>
        new(files.ToDictionary(f => f.Path, f => Encoding.UTF8.GetBytes(f.Text)), StringComparer.Ordinal);

    [Fact]
    public async Task A_commit_holds_exactly_its_files_and_reads_back_byte_for_byte()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new ConfigRepoGit(_git, _remote);
        var files = Files(("roles/editor.json", "{\n  \"a\": \"Měření\"\n}\n"), ("dynamic-apps/hr/tables/people.json", "{}\r\n"));
        files["bin/raw.json"] = [0, 1, 2, 255, 10, 13];

        var root = await repo.CommitAsync(files, [], "First", Me, Bot, ct);
        (await repo.PushAsync("development", root, null, ct)).Should().BeTrue();

        await using var fresh = new ConfigRepoGit(_git, _remote);
        var read = await fresh.ReadTreeAsync((await fresh.ResolveAsync("development", ct))!, ct);
        read.Keys.Should().Equal(files.Keys);
        foreach (var (path, bytes) in files) read[path].Should().Equal(bytes, path);
        var log = await fresh.LogAsync("development", ct);
        log.Should().ContainSingle().Which.Should().Match<ConfigRepoGit.LogEntry>(e =>
            e.Subject == "First" && e.AuthorName == "Ada" && e.Parents.Count == 0);
    }

    [Fact]
    public async Task A_mirror_is_kept_between_uses_and_fetched_up_to_date()
    {
        var ct = TestContext.Current.CancellationToken;
        var mirrors = GitCli.TempDir("dcms-mirrors");
        var other = GitCli.TempDir("dcms-other");
        try
        {
            await using (var writer = new ConfigRepoGit(_git, _remote))
            {
                var root = await writer.CommitAsync(Files(("a.json", "1")), [], "root", Me, Bot, ct);
                (await writer.PushAsync("main", root, null, ct)).Should().BeTrue();
            }
            await _git.RunAsync(other, null, ct, "init", "--bare", "--quiet");
            await using (var seeder = new ConfigRepoGit(_git, other))
            {
                var foreign = await seeder.CommitAsync(Files(("b.json", "x")), [], "foreign", Me, Bot, ct);
                (await seeder.PushAsync("feature", foreign, null, ct)).Should().BeTrue();
            }

            string first;
            await using (var mirror = new ConfigRepoGit(_git, _remote, mirrors))
            {
                first = (await mirror.ResolveAsync("main", ct))!;
                await mirror.FetchAsync(other, "elsewhere", ct);
                (await mirror.ListRefsAsync("elsewhere", ct)).Keys.Should().Equal("feature");
                var next = await mirror.CommitAsync(Files(("a.json", "2")), [first], "next", Me, Bot, ct);
                (await mirror.PushAsync("main", next, first, ct)).Should().BeTrue();
            }
            Directory.EnumerateDirectories(mirrors).Should().ContainSingle("the mirror outlives its use");

            await using (var writer = new ConfigRepoGit(_git, _remote))
            {
                var tip = (await writer.ResolveAsync("main", ct))!;
                var third = await writer.CommitAsync(Files(("a.json", "3")), [tip], "third", Me, Bot, ct);
                (await writer.PushAsync("main", third, tip, ct)).Should().BeTrue();
                (await writer.PushAsync("gone", tip, null, ct)).Should().BeTrue();
            }
            await using (var mirror = new ConfigRepoGit(_git, _remote, mirrors))
            {
                (await mirror.LogAsync("main", ct)).Select(e => e.Subject).Should().Equal("root", "next", "third");
                (await mirror.ListRefsAsync("heads", ct)).Keys.Should().BeEquivalentTo(["main", "gone"]);
                (await mirror.ListRefsAsync("elsewhere", ct)).Should().BeEmpty("refs one use fetched from elsewhere leave with it");
            }
        }
        finally
        {
            GitCli.TryDeleteDir(mirrors);
            GitCli.TryDeleteDir(other);
        }
    }

    [Fact]
    public async Task A_push_never_overwrites_a_branch_someone_else_moved()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new ConfigRepoGit(_git, _remote);
        var root = await repo.CommitAsync(Files(("a.json", "1")), [], "root", Me, Bot, ct);
        (await repo.PushAsync("main", root, null, ct)).Should().BeTrue();
        (await repo.PushAsync("main", root, null, ct)).Should().BeTrue("the same commit again changes nothing: a resumed job goes on");
        var other = await repo.CommitAsync(Files(("a.json", "other")), [], "other root", Me, Bot, ct);
        (await repo.PushAsync("main", other, null, ct)).Should().BeFalse("main exists now");

        var mine = await repo.CommitAsync(Files(("a.json", "2")), [root], "mine", Me, Bot, ct);
        var theirs = await repo.CommitAsync(Files(("a.json", "3")), [root], "theirs", Me, Bot, ct);
        (await repo.PushAsync("main", theirs, root, ct)).Should().BeTrue();
        (await repo.PushAsync("main", mine, root, ct)).Should().BeFalse("main is no longer where this job found it");
        (await repo.PushAsync("main", mine, theirs, ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Merge_bases_and_ancestry_follow_history()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new ConfigRepoGit(_git, _remote);
        var fork = await repo.CommitAsync(Files(("a.json", "1")), [], "fork", Me, Bot, ct);
        var dev = await repo.CommitAsync(Files(("a.json", "2")), [fork], "dev", Me, Bot, ct);
        var prod = await repo.CommitAsync(Files(("a.json", "1"), ("b.json", "x")), [fork], "prod", Me, Bot, ct);
        var merged = await repo.CommitAsync(Files(("a.json", "2"), ("b.json", "x")), [prod, dev], "deploy", Me, Bot, ct);
        var stranger = await repo.CommitAsync(Files(("z.json", "z")), [], "unrelated", Me, Bot, ct);

        (await repo.MergeBaseAsync(dev, prod, ct)).Should().Be(fork);
        (await repo.IsAncestorAsync(dev, merged, ct)).Should().BeTrue();
        (await repo.IsAncestorAsync(merged, dev, ct)).Should().BeFalse();
        (await repo.MergeBaseAsync(dev, stranger, ct)).Should().BeNull();
        (await repo.LogAsync($"{prod}..{merged}", ct)).Select(e => e.Subject).Should().Equal("dev", "deploy");
    }

    [Fact]
    public async Task A_path_outside_the_tree_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var repo = new ConfigRepoGit(_git, _remote);
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.CommitAsync(Files(("../evil.json", "{}")), [], "x", Me, Bot, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.CommitAsync(Files((".git/config", "x")), [], "x", Me, Bot, ct));
    }
}
