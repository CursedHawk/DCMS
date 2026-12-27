using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Media;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Dcms.IntegrationTests.Media;

/// <summary>The library as a file manager: the folder tree keeps its shape, and the list comes in pages.</summary>
[Collection(AdminApiCollection.Name)]
public class MediaFoldersTests(AdminApiFixture fixture)
{
    [DockerFact]
    public async Task Renaming_a_nested_folder_leaves_it_where_it_is()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorkspaceAsync(ct);
        var brand = await w.FolderAsync("Brand", null);
        var logos = await w.FolderAsync("Logos", brand);

        (await w.SendAsync(HttpMethod.Patch, $"/api/admin/media/folders/{logos}", new { name = "Marks" })).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        (await w.FoldersAsync()).Should().BeEquivalentTo(new Dictionary<string, Guid?> { ["Brand"] = null, ["Marks"] = brand });
    }

    [DockerFact]
    public async Task A_folder_moves_with_all_it_holds_but_never_into_itself()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorkspaceAsync(ct);
        var a = await w.FolderAsync("A", null);
        var b = await w.FolderAsync("B", a);
        var c = await w.FolderAsync("C", b);
        Task<HttpResponseMessage> Move(Guid id, Guid? parentId) => w.SendAsync(HttpMethod.Post, $"/api/admin/media/folders/{id}/move", new { parentId });

        foreach (var inside in new[] { a, b, c })
        {
            (await Move(a, inside)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        (await Move(a, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Move(Guid.NewGuid(), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await Move(b, null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await w.FoldersAsync()).Should().BeEquivalentTo(new Dictionary<string, Guid?> { ["A"] = null, ["B"] = null, ["C"] = b });

        // Each into the other at once: one of them has to lose.
        var both = await Task.WhenAll(Move(a, b), Move(b, a));
        both.Count(r => r.StatusCode == HttpStatusCode.NoContent).Should().Be(1);
        both.Count(r => r.StatusCode == HttpStatusCode.BadRequest).Should().Be(1);
    }

    [DockerFact]
    public async Task Another_workspaces_folder_is_no_place_to_move_to()
    {
        var ct = TestContext.Current.CancellationToken;
        var mine = await WorkspaceAsync(ct);
        var theirs = await WorkspaceAsync(ct);
        var folder = await mine.FolderAsync("Mine", null);
        var other = await theirs.FolderAsync("Theirs", null);

        (await mine.SendAsync(HttpMethod.Post, $"/api/admin/media/folders/{folder}/move", new { parentId = other })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        (await mine.SendAsync(HttpMethod.Post, $"/api/admin/media/folders/{other}/move", new { parentId = folder })).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [DockerFact]
    public async Task Deleting_a_folder_moves_what_it_holds_up_one_level()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorkspaceAsync(ct);
        var brand = await w.FolderAsync("Brand", null);
        var logos = await w.FolderAsync("Logos", brand);
        await w.FolderAsync("Old", logos);
        await w.FilesAsync(logos, ("mark.png", 1));

        (await w.SendAsync(HttpMethod.Delete, $"/api/admin/media/folders/{logos}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await w.FoldersAsync()).Should().BeEquivalentTo(new Dictionary<string, Guid?> { ["Brand"] = null, ["Old"] = brand });
        (await w.NamesAsync($"folderId={brand}")).Should().Equal("mark.png");
    }

    [DockerFact]
    public async Task The_pages_of_every_order_together_are_the_whole_list_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorkspaceAsync(ct);
        // Ties in size and in lowered name, so every order has to break them the same way on both sides of a page.
        await w.FilesAsync(null, ("b.png", 20), ("A.png", 20), ("a.png", 20), ("c|d.png", 5), ("50%.png", 7), ("505.png", 7), ("Zed.png", 1));

        foreach (var order in new[] { "", "sort=created&dir=asc", "sort=name", "sort=name&dir=desc", "sort=size", "sort=size&dir=asc" })
        {
            var whole = await w.NamesAsync(order);
            whole.Should().HaveCount(7).And.OnlyHaveUniqueItems();
            (await w.NamesAsync($"{order}&limit=2")).Should().Equal(whole, $"'{order}' in pages of two is the same list");
        }
        (await w.NamesAsync("sort=name")).Select(n => n.ToLowerInvariant()).Should().ContainInOrder("a.png", "a.png", "b.png", "c|d.png", "zed.png");
        (await w.NamesAsync("sort=size")).Last().Should().Be("Zed.png");

        // What is searched for is text, not a pattern.
        (await w.NamesAsync("search=50%25")).Should().Equal("50%.png");
        (await w.NamesAsync("search=ZED")).Should().Equal("Zed.png");
        (await w.NamesAsync("category=Video")).Should().BeEmpty();
    }

    [DockerFact]
    public async Task A_cursor_of_another_order_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var w = await WorkspaceAsync(ct);
        await w.FilesAsync(null, ("a.png", 1), ("b.png", 2));

        var first = await w.JsonAsync("/api/admin/media/page?sort=name&limit=1");
        first.GetProperty("total").GetInt32().Should().Be(2);
        var cursor = Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!);

        (await w.SendAsync(HttpMethod.Get, $"/api/admin/media/page?sort=size&cursor={cursor}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await w.SendAsync(HttpMethod.Get, "/api/admin/media/page?cursor=nonsense")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await w.SendAsync(HttpMethod.Get, "/api/admin/media/page?sort=colour")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<Workspace> WorkspaceAsync(CancellationToken ct)
    {
        var client = fixture.Factory.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "media-" + Guid.NewGuid().ToString("N")[..8];
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/tenants")
        {
            Content = JsonContent.Create(new { slug, name = slug, ownerUserId = owner, ownerEmail = "o@dcms.test" }),
        };
        req.Headers.Add("X-Test-Sub", owner.ToString());
        req.Headers.Add("X-Test-Email", $"{owner:N}@dcms.test");
        req.Headers.Add("X-Test-Roles", "SuperAdmin");
        var res = await client.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var tenantId = (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid();
        return new Workspace(client, fixture.PostgresConnectionString, tenantId, owner, slug, ct);
    }

    private sealed record Workspace(HttpClient Client, string Postgres, Guid TenantId, Guid Owner, string Slug, CancellationToken Ct)
    {
        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.Add("X-Test-Sub", Owner.ToString());
            req.Headers.Add("X-Test-Email", $"{Owner:N}@dcms.test");
            req.Headers.Add("X-Dcms-Tenant", Slug);
            if (body is not null) req.Content = JsonContent.Create(body);
            return Client.SendAsync(req, Ct);
        }

        public async Task<JsonElement> JsonAsync(string url)
        {
            var res = await SendAsync(HttpMethod.Get, url);
            res.EnsureSuccessStatusCode();
            return await res.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }

        public async Task<Guid> FolderAsync(string name, Guid? parentId)
        {
            var res = await SendAsync(HttpMethod.Post, "/api/admin/media/folders", new { name, parentId });
            res.EnsureSuccessStatusCode();
            return (await res.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }

        /// <summary>Every folder's parent, by name.</summary>
        public async Task<Dictionary<string, Guid?>> FoldersAsync() =>
            (await JsonAsync("/api/admin/media/folders")).EnumerateArray().ToDictionary(
                f => f.GetProperty("name").GetString()!,
                f => f.GetProperty("parentId").ValueKind == JsonValueKind.Null ? (Guid?)null : f.GetProperty("parentId").GetGuid());

        /// <summary>The names on every page of a list, in order.</summary>
        public async Task<List<string>> NamesAsync(string query)
        {
            var names = new List<string>();
            string? cursor = null;
            do
            {
                var page = await JsonAsync($"/api/admin/media/page?{query}{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}");
                names.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("fileName").GetString()!));
                cursor = page.GetProperty("nextCursor").GetString();
            }
            while (cursor is not null && names.Count < 100);
            return names;
        }

        /// <summary>Rows without their bytes: only the list is under test.</summary>
        public async Task FilesAsync(Guid? folderId, params (string Name, long Size)[] files)
        {
            await using var db = new MediaDbContext(new DbContextOptionsBuilder<MediaDbContext>().UseNpgsql(Postgres).Options)
                .WithTenant(new Tenant(TenantId));
            foreach (var (name, size) in files)
            {
                db.Assets.Add(new MediaAsset
                {
                    Id = Guid.NewGuid(), TenantId = TenantId, Category = MediaCategory.Image, Status = MediaStatus.Ready,
                    FileName = name, SizeBytes = size, FolderId = folderId, ContentType = "image/png", OriginalKey = name,
                });
            }
            await db.SaveChangesAsync(Ct);
        }
    }

    private sealed class Tenant(Guid id) : ITenantContext
    {
        public Guid? TenantId => id;
        public string? TenantSlug => null;
    }
}
