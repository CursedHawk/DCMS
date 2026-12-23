extern alias AdminApiApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.AdminApi.Sites.Git;
using Dcms.IntegrationTests.Environments;
using Dcms.IntegrationTests.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Sites;

/// <summary>
/// Several people on one branch at once (vps1 stress run, 2026-12-22): nobody's commit undoes
/// another's, and what someone saves while a commit runs is still in their draft after it.
/// </summary>
[Collection(AdminApiCollection.Name)]
public class ConcurrentCommitTests(AdminApiFixture fixture) : IAsyncLifetime
{
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<AdminApiApp::Program> _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await TestGit.HostAsync(fixture.Factory);
        _client = _host.CreateClient();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, Guid sub, string? tenant = null, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        req.Headers.Add("X-Test-Roles", "SuperAdmin");
        if (tenant is not null) EnvironmentTarget.Apply(req, tenant);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await _client.SendAsync(req, TestContext.Current.CancellationToken);
    }

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> sent)
    {
        using var res = await sent;
        var text = await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        res.IsSuccessStatusCode.Should().BeTrue($"{res.RequestMessage!.RequestUri} {(int)res.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<(string Slug, Guid Site, string Repo)> SiteAsync()
    {
        var (slug, owner) = ("cc-" + Guid.NewGuid().ToString("N")[..8], Guid.NewGuid());
        await OkAsync(SendAsync(HttpMethod.Post, "/api/admin/tenants", owner, body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }));
        var site = (await OkAsync(SendAsync(HttpMethod.Post, "/api/admin/sites", owner, slug, new { name = "Shared", renderMode = "StaticPrerender" }))).GetProperty("id").GetGuid();
        await OkAsync(SendAsync(HttpMethod.Post, $"/api/admin/sites/{site}/git/provision", owner, slug));
        return (slug, site, (await OkAsync(SendAsync(HttpMethod.Get, $"/api/admin/sites/{site}/git", owner, slug))).GetProperty("repo").GetString()!);
    }

    private Task<JsonElement> SaveAsync(string slug, Guid site, Guid user, string path) => OkAsync(SendAsync(HttpMethod.Patch,
        $"/api/admin/sites/{site}/ide/files?branch=main", user, slug, new { put = new Dictionary<string, object> { [path] = new { content = path, baseHash = (string?)null } } }));

    private Task<JsonElement> CommitAsync(string slug, Guid site, Guid user, string message) => OkAsync(SendAsync(HttpMethod.Post,
        $"/api/admin/sites/{site}/git/commit", user, slug, new { branch = "main", message }));

    private async Task<T> GitAsync<T>(Func<SiteGitService, Task<T>> act)
    {
        using var scope = _host.Services.CreateScope();
        return await act(scope.ServiceProvider.GetRequiredService<SiteGitService>());
    }

    [DockerFact]
    public async Task Everyone_committing_to_one_branch_at_once_keeps_everyones_files()
    {
        var (slug, site, repo) = await SiteAsync();
        var people = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        await Task.WhenAll(people.Select(async (person, n) =>
        {
            await OkAsync(SendAsync(HttpMethod.Get, $"/api/admin/sites/{site}/ide?branch=main", person, slug));
            for (var i = 0; i < 3; i++)
            {
                await SaveAsync(slug, site, person, $"notes/{n}-{i}.txt");
                await CommitAsync(slug, site, person, $"{n}-{i}");
            }
        }));
        var files = await GitAsync(g => g.ReadFilesAsync(repo, "main", TestContext.Current.CancellationToken));
        files.Keys.Where(k => k.StartsWith("notes/", StringComparison.Ordinal)).Should().HaveCount(15);
    }

    [DockerFact]
    public async Task What_is_saved_while_a_commit_runs_stays_in_the_draft()
    {
        var (slug, site, repo) = await SiteAsync();
        var person = Guid.NewGuid();
        await OkAsync(SendAsync(HttpMethod.Get, $"/api/admin/sites/{site}/ide?branch=main", person, slug));
        await Task.WhenAll(
            Task.WhenAll(Enumerable.Range(0, 12).Select(i => SaveAsync(slug, site, person, $"typed/{i}.txt"))),
            Task.WhenAll(Enumerable.Range(0, 3).Select(i => CommitAsync(slug, site, person, $"c{i}"))));
        await CommitAsync(slug, site, person, "the rest");
        (await GitAsync(g => g.ReadFilesAsync(repo, "main", TestContext.Current.CancellationToken)))
            .Keys.Count(k => k.StartsWith("typed/", StringComparison.Ordinal)).Should().Be(12);
    }

    [DockerFact]
    public async Task A_commit_worked_out_on_an_older_head_touches_only_what_it_changed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _, repo) = await SiteAsync();
        var (before, head) = (await GitAsync(g => g.ReadFilesAsync(repo, "main", ct)), await GitAsync(g => g.HeadShaAsync(repo, "main", ct)));
        // Someone's commit lands after the draft was compared with the branch and before it is written.
        await GitAsync(g => g.CommitTreeAsync(repo, "main", new Dictionary<string, string>(before) { ["theirs.txt"] = "theirs" }, "theirs", null, null, head, ct));
        var mine = new Dictionary<string, string>(before) { ["mine.txt"] = "mine" };
        var (_, moved) = await GitAsync(g => g.CommitTreeAsync(repo, "main", mine, "mine", null, null, head, ct));
        moved.Should().BeTrue();
        (await GitAsync(g => g.ReadFilesAsync(repo, "main", ct))).Keys.Should().Contain(["mine.txt", "theirs.txt"]);

        // The same file changed by both is refused, for the caller to look again.
        var clash = () => GitAsync(g => g.CommitTreeAsync(repo, "main", new Dictionary<string, string>(before) { ["theirs.txt"] = "also mine" }, "clash", null, null, head, ct));
        (await clash.Should().ThrowAsync<ForgejoApiException>()).Which.BranchMoved.Should().BeTrue();
    }

    [DockerFact]
    public async Task A_draft_on_a_moved_branch_keeps_both_sides_and_names_only_real_clashes()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _, repo) = await SiteAsync();
        Task<(string? Sha, bool)> TreeAsync(string message, params (string Path, string Text)[] files) => GitAsync(g =>
            g.CommitTreeAsync(repo, "main", files.ToDictionary(f => f.Path, f => f.Text), message, null, null, null, ct));
        var (start, _) = await TreeAsync("base", ("same", "0"), ("mine", "0"), ("theirs", "0"), ("both", "0"), ("agreed", "0"), ("i-delete", "0"), ("they-delete", "0"), ("clash-delete", "0"));
        var (head, _) = await TreeAsync("theirs", ("same", "0"), ("mine", "0"), ("theirs", "t"), ("both", "t"), ("agreed", "x"), ("i-delete", "0"), ("clash-delete", "t"), ("they-add", "t"));
        var draft = new Dictionary<string, string>
        {
            ["same"] = "0", ["mine"] = "m", ["theirs"] = "0", ["both"] = "m", ["agreed"] = "x", ["they-delete"] = "0", ["i-add"] = "m",
        };

        var (merged, conflicts) = await GitAsync(g => g.ReconcileAsync(repo, head!, start!, draft, ct));
        conflicts.Select(c => (c.Path, c.ReleaseContent, c.BranchContent, c.BaseContent)).Should().BeEquivalentTo(new[]
        {
            ("both", "t", "m", "0"), ("clash-delete", "t", (string?)null, "0"),
        });
        merged.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["same"] = "0", ["mine"] = "m", ["theirs"] = "t", ["both"] = "t", ["agreed"] = "x", ["clash-delete"] = "t", ["they-add"] = "t", ["i-add"] = "m",
        });
    }
}
