extern alias AdminApiApp;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dcms.IntegrationTests.Tenancy;
using Dcms.PluginSdk.Abstractions.Platform;
using Dcms.PluginSdk.Runtime.Hosting;
using Dcms.Shared.Contracts.Events;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Net;
using Npgsql;

namespace Dcms.IntegrationTests.Sites;

/// <summary>
/// A plugin's repository (ADR 0029) end to end against a real Forgejo: <c>dcms.repos@1</c>
/// creates it for a Functions instance, the IDE's repo routes edit, commit and merge it under the
/// binding's own permissions, and a push to it reaches plugins as <c>dcms.repo.pushed</c>.
/// </summary>
[Collection(AdminApiCollection.Name)]
public sealed class PluginRepoTests(AdminApiFixture fixture) : IAsyncLifetime
{
    private const string Secret = "plugin-repo-webhook-secret";

    private TestForgejo? _forgejo;

    public async ValueTask InitializeAsync()
    {
        if (DockerFactAttribute.Available)
        {
            _forgejo = await TestForgejo.StartAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_forgejo is not null)
        {
            await _forgejo.DisposeAsync();
        }
    }

    [DockerFact]
    public async Task A_functions_repository_is_edited_committed_and_merged_through_the_ide_under_its_own_permissions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = host.CreateClient();
        var (tenantId, slug) = await CreateTenantAsync(client, ct);
        var instanceId = await InstallAsync(client, slug, ct);

        // The plugin asks for its repository, bound to its own permissions.
        RepoInfo? repo = null;
        var ran = await host.Services.GetRequiredService<PluginHandlerRunner>().RunAsync(tenantId, "functions", instanceId, async (ctx, _) =>
            repo = await ctx.Contracts.Get<IPluginRepos>().EnsureAsync(
                new RepoSetup("read", "edit", "deploy", new Dictionary<string, string> { ["functions/hello.ts"] = "export const v = 1;\n" }), ct), ct);
        ran.Should().BeTrue();
        repo!.RepoFullName.Should().EndWith("/functions", "an app's repository is named after the app");

        // Renamed, its repository follows: the binding names the new one.
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/plugins/instances/{instanceId}", slug, Guid.Empty,
            new { name = "Payroll jobs" }, superAdmin: true), ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        RepoInfo? renamedRepo = null;
        (await host.Services.GetRequiredService<PluginHandlerRunner>().RunAsync(tenantId, "functions", instanceId, async (ctx, _) =>
            renamedRepo = await ctx.Contracts.Get<IPluginRepos>().GetAsync(new RepoQuery(), ct), ct)).Should().BeTrue();
        renamedRepo!.RepoFullName.Should().EndWith("/payroll-jobs");
        repo = renamedRepo;

        // Binding to another plugin's permission is refused.
        var steal = () => host.Services.GetRequiredService<PluginHandlerRunner>().RunAsync(tenantId, "functions", instanceId, (ctx, _) =>
            ctx.Contracts.Get<IPluginRepos>().EnsureAsync(new RepoSetup("plugin:dynamic-apps:publish", "edit", "deploy"), ct), ct);
        await steal.Should().ThrowAsync<Exception>();

        var owner = await SeedMemberAsync(tenantId, "Owner", ct);
        var member = await SeedMemberAsync(tenantId, "Member", ct);
        var at = $"/api/admin/repos/{repo.Id}";

        // A plain member holds none of the Functions permissions.
        (await client.SendAsync(Req(HttpMethod.Get, $"{at}/ide", slug, member), ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var ide = await Json(await client.SendAsync(Req(HttpMethod.Get, $"{at}/ide", slug, owner), ct), ct);
        ide.GetProperty("branch").GetString().Should().Be("main");
        ide.GetProperty("files").GetProperty("functions/hello.ts").GetString().Should().Be("export const v = 1;\n");

        // Their own git: opening the repository's git panel gives its editor write on it, and its
        // release takes pushes from the platform only (merging into it is a publish).
        var ownerEmail = $"owner-{owner:N}@dcms.test";
        await _forgejo!.CreateUserAsync("owner-git", ownerEmail);
        var panel = await Json(await client.SendAsync(Req(HttpMethod.Get, $"{at}/git", slug, owner, email: ownerEmail), ct), ct);
        panel.GetProperty("access").GetString().Should().Be("write");
        panel.GetProperty("httpUrl").GetString().Should().EndWith($"{repo.RepoFullName}.git");
        (await _forgejo.GetJsonAsync($"/api/v1/repos/{repo.RepoFullName}/collaborators/owner-git/permission"))
            .GetProperty("permission").GetString().Should().Be("write");
        var protection = await _forgejo.GetJsonAsync($"/api/v1/repos/{repo.RepoFullName}/branch_protections/release");
        protection.GetProperty("push_whitelist_usernames").EnumerateArray().Select(u => u.GetString()).Should().Equal("bot");
        protection.GetProperty("enable_merge_whitelist").GetBoolean().Should().BeTrue("a pull request merge is not a push");
        protection.GetProperty("merge_whitelist_usernames").EnumerateArray().Select(u => u.GetString()).Should().Equal("bot");
        var hash = ide.GetProperty("hashes").GetProperty("functions/hello.ts").GetString();
        // `dcms link`: a clone's remote names its tenant, environment and app, for a member only.
        var remote = Uri.EscapeDataString(panel.GetProperty("httpUrl").GetString()!);
        var link = await Json(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/me/repos?remote={remote}", slug, owner), ct), ct);
        link.GetProperty("tenant").GetString().Should().Be(slug);
        link.GetProperty("environment").GetString().Should().Be("production");
        link.GetProperty("plugin").GetString().Should().Be("functions");
        link.GetProperty("app").GetString().Should().NotBeNullOrEmpty();
        (await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/me/repos?remote={remote}", slug, Guid.Empty), ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);


        (await client.SendAsync(Req(HttpMethod.Patch, $"{at}/ide/files", slug, owner, new
        {
            put = new Dictionary<string, object>
            {
                ["functions/hello.ts"] = new { content = "export const v = 2;\n", baseHash = hash },
                ["lib/util.ts"] = new { content = "export {};\n", baseHash = (string?)null },
            },
        }), ct)).EnsureSuccessStatusCode();

        var changes = await Json(await client.SendAsync(Req(HttpMethod.Get, $"{at}/git/changes", slug, owner), ct), ct);
        changes.EnumerateArray().Select(c => $"{c.GetProperty("path").GetString()}:{c.GetProperty("status").GetString()}")
            .Should().BeEquivalentTo("functions/hello.ts:modified", "lib/util.ts:added");

        (await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/commit", slug, owner, new { message = "Second version" }), ct))
            .EnsureSuccessStatusCode();
        var history = await Json(await client.SendAsync(Req(HttpMethod.Get, $"{at}/git/history", slug, owner), ct), ct);
        history.EnumerateArray().First().GetProperty("message").GetString().Should().StartWith("Second version");

        // Committing straight onto release takes the publish permission too, however the request
        // names the branch (an empty newBranch once slipped past a route-level check).
        var editor = await SeedEditorAsync(tenantId, ct);
        (await client.SendAsync(Req(HttpMethod.Get, $"{at}/ide", slug, editor), ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/commit", slug, editor,
            new { message = "Sneak", newBranch = "", targetBranch = "release" }), ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Shipping to release takes the publish permission the plugin named ("deploy").
        var merged = await Json(await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/merge", slug, owner, new { head = "main" }), ct), ct);
        merged.GetProperty("merged").GetBoolean().Should().BeTrue();

        // Where deployments manage the instance, its release takes code from them only.
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", slug, owner, new { name = "staging", empty = true }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{tenantId}/policies", slug, owner,
            new[] { new { kind = "functions", itemKey = (string?)null, mode = "managed" } }), ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var locked = await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/merge", slug, owner, new { head = "main" }), ct);
        locked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await locked.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString().Should().Be("environment_managed");
        (await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/merge", slug, owner, new { head = "release", @base = "main" }), ct))
            .IsSuccessStatusCode.Should().BeTrue("only release is left to deployments");

        // Another tenant cannot see it.
        var (_, otherSlug) = await CreateTenantAsync(client, ct);
        (await client.SendAsync(Req(HttpMethod.Get, $"{at}/git", otherSlug, Guid.Empty, superAdmin: true), ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [DockerFact]
    public async Task An_apps_repository_deleted_at_the_git_server_is_made_again_without_the_starter()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = host.CreateClient();
        var (tenantId, slug) = await CreateTenantAsync(client, ct);
        var instanceId = await InstallAsync(client, slug, ct);
        var setup = new RepoSetup("read", "edit", "deploy", new Dictionary<string, string> { ["functions/hello.ts"] = "export const v = 1;\n" });
        async Task<RepoInfo> EnsureAsync()
        {
            RepoInfo? repo = null;
            (await host.Services.GetRequiredService<PluginHandlerRunner>().RunAsync(tenantId, "functions", instanceId, async (ctx, _) =>
                repo = await ctx.Contracts.Get<IPluginRepos>().EnsureAsync(setup, ct), ct)).Should().BeTrue();
            return repo!;
        }
        var first = await EnsureAsync();
        var (org, name) = (first.RepoFullName.Split('/')[0], first.RepoFullName.Split('/')[1]);
        using var scope = host.Services.CreateScope();
        var forgejo = scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.ForgejoClient>();
        var at = $"/api/admin/repos/{first.Id}";
        var owner = await SeedMemberAsync(tenantId, "Owner", ct);
        var ide = await Json(await client.SendAsync(Req(HttpMethod.Get, $"{at}/ide", slug, owner), ct), ct);
        await forgejo.DeleteRepoAsync(org, name, ct);

        var again = await EnsureAsync();

        (again.Id, again.RepoFullName).Should().Be((first.Id, first.RepoFullName), "it is the same app's repository");
        var git = scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.SiteGitService>();
        (await git.ReadFilesAsync(again.RepoFullName, "release", ct)).Keys.Should().Equal("README.md");
        (await _forgejo!.GetJsonAsync($"/api/v1/repos/{again.RepoFullName}/branch_protections/release"))
            .GetProperty("push_whitelist_usernames").EnumerateArray().Select(u => u.GetString()).Should().Equal("bot");

        // A draft from before stands on a commit the new repository does not have: it still opens, as it
        // was, and committing it asks about what differs and keeps what it does not know.
        await git.CommitTreeAsync(again.RepoFullName, "main",
            new Dictionary<string, string> { ["functions/hello.ts"] = "restored\n", ["lib/new.ts"] = "new\n" }, "Restored", null, null, null, ct);
        ide = await Json(await client.SendAsync(Req(HttpMethod.Get, $"{at}/ide", slug, owner), ct), ct);
        ide.GetProperty("files").GetProperty("functions/hello.ts").GetString().Should().Be("export const v = 1;\n");
        (await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/code-status", slug, owner), ct)).EnsureSuccessStatusCode();
        var asked = await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/commit", slug, owner, new { message = "Mine" }), ct);
        asked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await asked.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("files").EnumerateArray().Single()
            .GetProperty("path").GetString().Should().Be("functions/hello.ts");
        (await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/commit", slug, owner, new { message = "Mine", resolve = "mine" }), ct))
            .EnsureSuccessStatusCode();
        var main = await git.ReadFilesAsync(again.RepoFullName, "main", ct);
        main["functions/hello.ts"].Should().Be("export const v = 1;\n");
        main["lib/new.ts"].Should().Be("new\n");
    }

    [DockerFact]
    public async Task A_push_to_a_plugin_repository_is_announced_to_plugins_not_built_as_a_site()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = host.CreateClient();
        var (tenantId, slug) = await CreateTenantAsync(client, ct);
        var instanceId = await InstallAsync(client, slug, ct);
        RepoInfo? repo = null;
        await host.Services.GetRequiredService<PluginHandlerRunner>().RunAsync(tenantId, "functions", instanceId, async (ctx, _) =>
            repo = await ctx.Contracts.Get<IPluginRepos>().EnsureAsync(new RepoSetup("read", "edit", "deploy"), ct), ct);
        // What a commit holds, by its tree: how the plugin's environment kind tells a copy of the same code from new code.
        (string? Tree, string? Missing) content = default;
        await host.Services.GetRequiredService<PluginHandlerRunner>().RunAsync(tenantId, "functions", instanceId, async (ctx, _) =>
        {
            var repos = ctx.Contracts.Get<IPluginRepos>();
            var head = (await repos.HeadAsync(new RepoHeadQuery(repo!.DefaultBranch), ct)).Sha!;
            content = ((await repos.ContentAsync(new RepoContentQuery(head), ct)).Tree, (await repos.ContentAsync(new RepoContentQuery(new string('a', 40)), ct)).Tree);
        }, ct);
        content.Tree.Should().MatchRegex("^[0-9a-f]{40}$");
        content.Missing.Should().BeNull("no environment has that commit");

        await using var nats = new NatsClient(host.Services.GetRequiredService<IConfiguration>()["Nats:Url"]!);
        var js = nats.CreateJetStreamContext();
        await js.CreateOrUpdateStreamAsync(new StreamConfig("PLUGIN_EVENTS", ["plugins.events.>"]), ct);
        var consumer = await js.CreateOrUpdateConsumerAsync("PLUGIN_EVENTS",
            new ConsumerConfig($"repo-test-{Guid.NewGuid():N}") { FilterSubject = "plugins.events.dcms.dcms.repo.pushed", DeliverPolicy = ConsumerConfigDeliverPolicy.New }, ct);

        var body = JsonSerializer.Serialize(new { @ref = "refs/heads/release", after = "abc123", repository = new { full_name = repo!.RepoFullName } });
        var push = new HttpRequestMessage(HttpMethod.Post, "/api/internal/git/webhook") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        push.Headers.Add("X-Gitea-Signature", Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant());
        var res = await client.SendAsync(push, ct);
        (await res.Content.ReadAsStringAsync(ct)).Should().Contain("functions");
        // Open IDEs are told too (ADR 0031): a push from a desktop clone is otherwise invisible to them.
        _hub.Sent.Should().Contain(m => m.Group == $"site:{tenantId}:{repo.Id}" && m.Method == "CommitPushed"
                                        && JsonSerializer.Serialize(m.Payload, (JsonSerializerOptions?)null).Contains("abc123"));

        var next = await consumer.NextAsync<PluginEventPublished>(opts: new NatsJSNextOpts { Expires = TimeSpan.FromSeconds(10) }, cancellationToken: ct);
        next.Should().NotBeNull();
        var pushed = JsonSerializer.Deserialize<RepoPushed>(next!.Data!.PayloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        pushed.Should().BeEquivalentTo(new { InstanceId = instanceId, PluginId = "functions", Branch = "release", Sha = "abc123" });
        next.Data!.TenantId.Should().Be(tenantId);
    }

    /// <summary>
    /// A commit onto a branch that moved (ADR 0031, D5): a file both sides changed is resolved on
    /// its own, with the content the person chose; resolutions that do not cover exactly the
    /// conflicts there are now are refused, and everything else merges as before.
    /// </summary>
    [DockerFact]
    public async Task A_commit_conflict_is_resolved_per_file()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = host.CreateClient();
        var (tenantId, slug) = await CreateTenantAsync(client, ct);
        var instanceId = await InstallAsync(client, slug, ct);
        RepoInfo? repo = null;
        await host.Services.GetRequiredService<PluginHandlerRunner>().RunAsync(tenantId, "functions", instanceId, async (ctx, _) =>
            repo = await ctx.Contracts.Get<IPluginRepos>().EnsureAsync(
                new RepoSetup("read", "edit", "deploy", new Dictionary<string, string> { ["functions/hello.ts"] = "v1\n" }), ct), ct);
        var at = $"/api/admin/repos/{repo!.Id}";
        var owner = await SeedMemberAsync(tenantId, "Owner", ct);
        var editor = await SeedEditorAsync(tenantId, ct);

        async Task EditAsync(Guid who, Dictionary<string, string> files)
        {
            var hashes = (await Json(await client.SendAsync(Req(HttpMethod.Get, $"{at}/ide", slug, who), ct), ct)).GetProperty("hashes");
            (await client.SendAsync(Req(HttpMethod.Patch, $"{at}/ide/files", slug, who, new
            {
                put = files.ToDictionary(f => f.Key, f => (object)new
                {
                    content = f.Value,
                    baseHash = hashes.TryGetProperty(f.Key, out var h) ? h.GetString() : null,
                }),
            }), ct)).EnsureSuccessStatusCode();
        }
        await EditAsync(owner, new() { ["functions/hello.ts"] = "owner\n", ["lib/a.ts"] = "a\n" });
        await EditAsync(editor, new() { ["functions/hello.ts"] = "editor\n" });
        (await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/commit", slug, editor, new { message = "Editor's" }), ct)).EnsureSuccessStatusCode();

        var moved = await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/commit", slug, owner, new { message = "Owner's" }), ct);
        moved.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var file = (await moved.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("files").EnumerateArray().Single();
        file.GetProperty("path").GetString().Should().Be("functions/hello.ts");
        file.GetProperty("draftContent").GetString().Should().Be("owner\n");
        file.GetProperty("branchContent").GetString().Should().Be("editor\n");

        (await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/commit", slug, owner,
            new { message = "Owner's", resolutions = new Dictionary<string, string?> { ["lib/a.ts"] = "sneaked\n" } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "a resolution must answer the conflicts there are, and only them");
        (await client.SendAsync(Req(HttpMethod.Post, $"{at}/git/commit", slug, owner,
            new { message = "Owner's", resolutions = new Dictionary<string, string?> { ["functions/hello.ts"] = "owner and editor\n" } }), ct))
            .EnsureSuccessStatusCode();

        var files = (await Json(await client.SendAsync(Req(HttpMethod.Get, $"{at}/ide", slug, editor), ct), ct)).GetProperty("files");
        files.GetProperty("functions/hello.ts").GetString().Should().Be("owner and editor\n");
        files.GetProperty("lib/a.ts").GetString().Should().Be("a\n", "what only one side changed merges as before");
        _hub.Sent.Should().Contain(m => m.Group == $"site:{tenantId}:{repo.Id}" && m.Method == "CommitPushed",
            "the repository's open IDEs hear of each commit");
    }

    /// <summary>
    /// A site's repository is named after the site, never takes a name another repository of the
    /// workspace has, and opens to the people who may edit the site the moment it is made.
    /// </summary>
    [DockerFact]
    public async Task A_sites_repository_is_named_after_it_and_opens_to_its_editors_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = host.CreateClient();
        var (tenantId, slug) = await CreateTenantAsync(client, ct);
        var editor = await SeedMemberAsync(tenantId, "Owner", ct);
        await _forgejo!.CreateUserAsync("site-editor", $"member-{editor:N}@dcms.test");
        using var scope = host.Services.CreateScope();
        var org = scope.ServiceProvider.GetRequiredService<global::Dcms.AdminApi.Sites.Git.SiteGitService>().OrgFor(slug);
        var forgejo = scope.ServiceProvider.GetRequiredService<global::Dcms.AdminApi.Sites.Git.ForgejoClient>();
        await forgejo.EnsureOrgAsync(org, ct);
        await forgejo.CreateRepoAsync(org, "blog", "main", ct); // something else's

        async Task<(Guid Id, string Repo)> Site(string name)
        {
            var id = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", slug, Guid.Empty,
                new { name, renderMode = "StaticPrerender" }, superAdmin: true), ct), ct)).GetProperty("id").GetGuid();
            var repo = (await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{id}/git/provision", slug, Guid.Empty, superAdmin: true), ct), ct))
                .GetProperty("repo").GetString()!;
            return (id, repo);
        }
        var careers = await Site("Careers");
        careers.Repo.Should().Be($"{org}/careers");
        (await Site("Careers")).Repo.Should().Be($"{org}/careers-site", "a second site of the same name is another repository");
        (await Site("Blog")).Repo.Should().Be($"{org}/blog-site", "blog is another repository's");
        var appName = $"functions-{Guid.NewGuid()}";
        (await Site(appName)).Repo.Should().Be($"{org}/{appName}-site", "a name ending in an id is an app's, even before the app asks for it");

        // Provisioned again, it keeps its repository.
        (await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{careers.Id}/git/provision", slug, Guid.Empty, superAdmin: true), ct), ct))
            .GetProperty("repo").GetString().Should().Be(careers.Repo);

        // Its editor can push to it already, without opening anything first.
        (await _forgejo.GetJsonAsync($"/api/v1/repos/{careers.Repo}/collaborators/site-editor/permission"))
            .GetProperty("permission").GetString().Should().Be("write");

        // So can somebody who joins now, from the moment they accept.
        var joiner = Guid.NewGuid();
        await _forgejo.CreateUserAsync("joiner", $"member-{joiner:N}@dcms.test");
        var roles = await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", slug, Guid.Empty, superAdmin: true), ct), ct);
        var ownerRole = roles.EnumerateArray().Single(r => r.GetProperty("name").GetString() == "Owner").GetProperty("id").GetString();
        var token = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations", slug, Guid.Empty,
            new { email = $"member-{joiner:N}@dcms.test", roleIds = new[] { ownerRole } }, superAdmin: true), ct), ct)).GetProperty("token").GetString();
        await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", slug, joiner,
            new { token }, email: $"member-{joiner:N}@dcms.test"), ct), ct);
        (await _forgejo.GetJsonAsync($"/api/v1/repos/{careers.Repo}/collaborators/joiner/permission"))
            .GetProperty("permission").GetString().Should().Be("write");

        // Renamed, its repository follows; a name another repository has takes the next one.
        var renamed = await Json(await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/sites/{careers.Id}", slug, Guid.Empty,
            new { name = "Jobs board" }, superAdmin: true), ct), ct);
        renamed.GetProperty("repo").GetString().Should().Be($"{org}/jobs-board");
        (await Json(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/sites/{careers.Id}/git", slug, Guid.Empty, superAdmin: true), ct), ct))
            .GetProperty("repo").GetString().Should().Be($"{org}/jobs-board");
        (await Json(await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/sites/{careers.Id}", slug, Guid.Empty,
            new { name = "Blog" }, superAdmin: true), ct), ct)).GetProperty("repo").GetString().Should().Be($"{org}/blog-site-2",
            "blog is another repository's and blog-site another site's");
        (await Site("Careers")).Repo.Should().Be($"{org}/careers-site-2", "careers still leads old clones to the repository renamed from it");
    }

    private readonly RecordingHub _hub = new();

    /// <summary>What admin-api sent to the IDEs' live channel, instead of sending it.</summary>
    private sealed class RecordingHub : IHubContext<global::Dcms.AdminApi.Sites.SiteHub>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Group, string Method, object? Payload)> Sent { get; } = new();

        public IHubClients Clients => new To(this, "");
        public IGroupManager Groups => throw new NotSupportedException();

        private sealed class To(RecordingHub hub, string group) : IHubClients, IClientProxy
        {
            public IClientProxy All => this;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
            public IClientProxy Client(string connectionId) => this;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;
            public IClientProxy Group(string groupName) => new To(hub, groupName);
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new To(hub, groupName);
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => this;
            public IClientProxy User(string userId) => this;
            public IClientProxy Users(IReadOnlyList<string> userIds) => this;

            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                hub.Sent.Enqueue((group, method, args.FirstOrDefault()));
                return Task.CompletedTask;
            }
        }
    }

    private WebApplicationFactory<AdminApiApp::Program> Host() => fixture.Factory.WithWebHostBuilder(builder =>
    {
        builder.ConfigureServices(services => services.AddSingleton<IHubContext<global::Dcms.AdminApi.Sites.SiteHub>>(_hub));
        builder.UseSetting("Forgejo:BaseUrl", _forgejo!.BaseUrl);
        builder.UseSetting("Forgejo:Token", _forgejo.Token);
        builder.UseSetting("Forgejo:WebhookSecret", Secret);
        // Forgejo cannot reach the test host; the webhook is posted by the test instead.
        builder.UseSetting("Forgejo:WebhookUrl", "http://127.0.0.1:9/hook");
    });

    private static HttpRequestMessage Req(HttpMethod method, string url, string slug, Guid user, object? body = null, bool superAdmin = false, string? email = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", (user == Guid.Empty ? Guid.NewGuid() : user).ToString());
        if (email is not null) req.Headers.Add("X-Test-Email", email);
        if (superAdmin) req.Headers.Add("X-Test-Roles", "SuperAdmin");
        req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage res, CancellationToken ct)
    {
        var text = await res.Content.ReadAsStringAsync(ct);
        res.IsSuccessStatusCode.Should().BeTrue(text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<(Guid TenantId, string Slug)> CreateTenantAsync(HttpClient client, CancellationToken ct)
    {
        var slug = "repo-" + Guid.NewGuid().ToString("N")[..8];
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/tenants")
        {
            Headers = { { "X-Test-Sub", Guid.NewGuid().ToString() }, { "X-Test-Roles", "SuperAdmin" } },
            Content = JsonContent.Create(new { slug, name = slug, ownerUserId = Guid.NewGuid(), ownerEmail = $"{slug}@dcms.test" }),
        };
        var res = await client.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return ((await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid(), slug);
    }

    private static async Task<Guid> InstallAsync(HttpClient client, string slug, CancellationToken ct)
    {
        var res = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", slug, Guid.Empty,
            new { pluginId = "functions", slug = "fn", name = "Functions" }, superAdmin: true), ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        res.IsSuccessStatusCode.Should().BeTrue(text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    /// <summary>A member of a role holding the Functions edit permission and nothing that publishes.</summary>
    private async Task<Guid> SeedEditorAsync(Guid tenantId, CancellationToken ct)
    {
        var userId = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync(ct);
        await using var insert = conn.CreateCommand();
        insert.CommandText = """
            WITH role AS (
                INSERT INTO tenancy.tenant_roles ("Id", "TenantId", "EnvironmentId", "Name", "IsSystem")
                VALUES (gen_random_uuid(), @tenant, @tenant, 'Function editor', false) RETURNING "Id"),
            grant_edit AS (
                INSERT INTO tenancy.tenant_role_permissions ("Id", "TenantId", "EnvironmentId", "TenantRoleId", "Permission")
                SELECT gen_random_uuid(), @tenant, @tenant, "Id", 'plugin:functions:fn:edit' FROM role),
            membership AS (
                INSERT INTO tenancy.tenant_memberships ("Id", "TenantId", "UserId", "Email", "CreatedAt")
                VALUES (gen_random_uuid(), @tenant, @user, @email, now()) RETURNING "Id")
            INSERT INTO tenancy.member_roles ("Id", "TenantId", "EnvironmentId", "MembershipId", "TenantRoleId")
            SELECT gen_random_uuid(), @tenant, @tenant, membership."Id", role."Id" FROM membership, role;
            """;
        insert.Parameters.AddWithValue("tenant", tenantId);
        insert.Parameters.AddWithValue("user", userId);
        insert.Parameters.AddWithValue("email", $"editor-{userId:N}@dcms.test");
        await insert.ExecuteNonQueryAsync(ct);
        return userId;
    }

    /// <summary>A member holding one seeded role, in SQL: membership only comes from an invitation otherwise.</summary>
    private async Task<Guid> SeedMemberAsync(Guid tenantId, string roleName, CancellationToken ct)
    {
        var userId = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync(ct);
        await using var insert = conn.CreateCommand();
        insert.CommandText = """
            INSERT INTO tenancy.tenant_memberships ("Id", "TenantId", "UserId", "Email", "CreatedAt")
            VALUES (@id, @tenant, @user, @email, now());
            INSERT INTO tenancy.member_roles ("Id", "TenantId", "EnvironmentId", "MembershipId", "TenantRoleId")
            SELECT gen_random_uuid(), @tenant, r."EnvironmentId", @id, r."Id" FROM tenancy.tenant_roles r
            WHERE r."TenantId" = @tenant AND r."Name" = @role;
            """;
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("tenant", tenantId);
        insert.Parameters.AddWithValue("user", userId);
        insert.Parameters.AddWithValue("email", $"member-{userId:N}@dcms.test");
        insert.Parameters.AddWithValue("role", roleName);
        await insert.ExecuteNonQueryAsync(ct);
        return userId;
    }
}
