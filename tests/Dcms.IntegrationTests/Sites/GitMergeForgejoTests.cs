extern alias AdminApiApp;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ForgejoClient = global::Dcms.AdminApi.Sites.Git.ForgejoClient;
using ForgejoOptions = global::Dcms.AdminApi.Sites.Git.ForgejoOptions;
using SiteGitService = global::Dcms.AdminApi.Sites.Git.SiteGitService;

namespace Dcms.IntegrationTests.Sites;

/// <summary>
/// Merge and publish run the git CLI against Forgejo (a real two-parent merge in a throwaway
/// clone). Every other test fakes Forgejo's REST API, so nothing ran this until a libcurl update
/// broke it on dev (2026-10-15): with the token in the clone URL, git dropped it mid-clone and
/// every merge failed with "could not read Username". This runs the real thing: a private repo in
/// a real Forgejo, the bot token, clone, merge and push.
/// </summary>
public sealed class GitMergeForgejoTests : IAsyncLifetime
{
    /// <summary>Keep in lockstep with the <c>forgejo</c> service in docker-compose.yml.</summary>
    private const string Image = "registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/forgejo:11.0.16";

    private IContainer _forgejo = null!;
    private string _baseUrl = "";
    private string _token = "";

    public async ValueTask InitializeAsync()
    {
        _forgejo = new ContainerBuilder(Image)
            .WithEnvironment("FORGEJO__security__INSTALL_LOCK", "true")
            .WithEnvironment("FORGEJO__database__DB_TYPE", "sqlite3")
            .WithEnvironment("FORGEJO__service__DISABLE_REGISTRATION", "true")
            .WithPortBinding(3000, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(3000).ForPath("/api/healthz")))
            .Build();
        await _forgejo.StartAsync();
        _baseUrl = $"http://{_forgejo.Hostname}:{_forgejo.GetMappedPublicPort(3000)}";

        await ExecAsync("forgejo", "admin", "user", "create", "--username", "bot", "--password", "Bot-passw0rd-1", "--email", "bot@dcms.test",
            "--admin", "--must-change-password=false");
        _token = (await ExecAsync("forgejo", "admin", "user", "generate-access-token", "--username", "bot", "--token-name", "dcms",
            "--scopes", "all", "--raw")).Trim().Split('\n')[^1];
    }

    public async ValueTask DisposeAsync() => await _forgejo.DisposeAsync();

    [DockerFact]
    public async Task A_branch_merges_into_release_of_a_private_repo_with_the_bot_token()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", _token);
        (await http.PostAsJsonAsync("/api/v1/user/repos", new { name = "site", @private = true, auto_init = true, default_branch = "release" }, ct))
            .EnsureSuccessStatusCode();
        // A change on main that release does not have yet: what Publish merges.
        (await http.PostAsJsonAsync("/api/v1/repos/bot/site/contents/hello.txt", new
        {
            content = Convert.ToBase64String(Encoding.UTF8.GetBytes("hello")),
            branch = "release",
            new_branch = "main",
            message = "Add hello",
        }, ct)).EnsureSuccessStatusCode();

        var options = Options.Create(new ForgejoOptions { BaseUrl = _baseUrl, Token = _token });
        // As admin-api's Program.cs configures it.
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl + "/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", _token);
        var forgejo = new ForgejoClient(client, options, NullLogger<ForgejoClient>.Instance);
        var git = new SiteGitService(forgejo, options, NullLogger<SiteGitService>.Instance);

        var outcome = await git.MergeAsync("bot/site", SiteGitService.ReleaseBranch, "main", ct);

        outcome.Merged.Should().BeTrue();
        outcome.Conflicts.Should().BeEmpty();
        var release = JsonDocument.Parse(await http.GetStringAsync("/api/v1/repos/bot/site/branches/release", ct)).RootElement;
        release.GetProperty("commit").GetProperty("id").GetString().Should().Be(outcome.Sha);
        (await http.GetAsync("/api/v1/repos/bot/site/raw/hello.txt?ref=release", ct)).IsSuccessStatusCode.Should().BeTrue();
    }

    [DockerFact]
    public async Task A_settled_conflict_reaches_both_branches_and_its_paths_stay_inside_the_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient { BaseAddress = new Uri(_baseUrl + "/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", _token);
        async Task PutAsync(string branch, string path, string text, string? from = null)
        {
            var at = $"api/v1/repos/bot/two/contents/{path}";
            var have = await http.GetAsync($"{at}?ref={from ?? branch}", ct);
            var sha = have.IsSuccessStatusCode ? (await have.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("sha").GetString() : null;
            object body = from is null
                ? new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), branch, message = path, sha }
                : new { content = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), branch = from, new_branch = branch, message = path, sha };
            (await (sha is null ? http.PostAsJsonAsync(at, body, ct) : http.PutAsJsonAsync(at, body, ct))).EnsureSuccessStatusCode();
        }
        Task<string> ReadAsync(string branch, string path) => http.GetStringAsync($"api/v1/repos/bot/two/raw/{path}?ref={branch}", ct);
        (await http.PostAsJsonAsync("api/v1/user/repos", new { name = "two", @private = true, auto_init = true, default_branch = "release" }, ct)).EnsureSuccessStatusCode();
        await PutAsync("release", "home.html", "first");
        await PutAsync("main", "other.html", "other", from: "release");
        await PutAsync("release", "home.html", "live");
        await PutAsync("main", "home.html", "edited");
        var options = Options.Create(new ForgejoOptions { BaseUrl = _baseUrl, Token = _token });
        var git = new SiteGitService(new ForgejoClient(http, options, NullLogger<ForgejoClient>.Instance), options, NullLogger<SiteGitService>.Instance);
        (await git.MergeAsync("bot/two", "release", "main", ct)).Conflicts.Select(c => c.Path).Should().Equal("home.html");

        // A file nobody decided is not guessed at.
        (await git.ResolveMergeAsync("bot/two", "release", "main", new Dictionary<string, string?> { ["other.html"] = "y" }, null, null, ct)).Should().BeNull();
        (await ReadAsync("release", "home.html")).Should().Be("live");

        // git runs what its config names, so a path into .git is a command on this server.
        var ran = Path.Combine(Path.GetTempPath(), $"dcms-ran-{Guid.NewGuid():N}");
        var sha = await git.ResolveMergeAsync("bot/two", "release", "main", new Dictionary<string, string?>
        {
            ["home.html"] = "settled", [".git/config"] = $"[core]\n\tfsmonitor = \"touch {ran}; false\"\n",
        }, null, null, ct, headFollows: true);
        sha.Should().NotBeNull();
        File.Exists(ran).Should().BeFalse();
        (await ReadAsync("release", "home.html")).Should().Be("settled");
        (await ReadAsync("main", "home.html")).Should().Be("settled");

        // So the next change to that file is no conflict.
        await PutAsync("main", "home.html", "later");
        (await git.MergeAsync("bot/two", "release", "main", ct)).Merged.Should().BeTrue();
        (await ReadAsync("release", "home.html")).Should().Be("later");

        // Live settled into the working branch writes the working branch alone: live is a publish.
        await PutAsync("release", "home.html", "hotfix");
        await PutAsync("main", "home.html", "draft");
        (await git.ResolveMergeAsync("bot/two", "main", "release", new Dictionary<string, string?> { ["home.html"] = "both" }, null, null, ct)).Should().NotBeNull();
        (await ReadAsync("main", "home.html")).Should().Be("both");
        (await ReadAsync("release", "home.html")).Should().Be("hotfix");
    }

    private async Task<string> ExecAsync(params string[] command)
    {
        // The Forgejo CLI refuses to run as root; the image's git user owns its data.
        var result = await _forgejo.ExecAsync(["su-exec", "git", .. command]);
        result.ExitCode.Should().Be(0, result.Stderr + result.Stdout);
        return result.Stdout;
    }
}
