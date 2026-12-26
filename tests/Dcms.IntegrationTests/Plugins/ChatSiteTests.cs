using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.IntegrationTests.Cms;
using Dcms.Shared.Data.Community;
using Dcms.Shared.Data.Rls;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>
/// The Chat plugin's members' API (ADR 0038, #673/#674) end to end on content-api: channels,
/// threads, reactions and unread counts; direct messages as the app's setting allows; guests only
/// where the app and the channel let them in; files and moderation; and the realtime fan-out.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class ChatSiteTests(ContentFlowFixture fixture)
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();
    private const string App = "talk";

    private sealed record Site(string Tenant, Guid TenantId, Guid Owner);

    private sealed record Person(string Token, Guid Id, string Inbox);

    [DockerFact]
    public async Task Members_talk_in_a_channel_with_threads_reactions_and_unread_counts()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await SiteAsync("""{ "guests": "off" }""", ct);
        var general = await ChannelAsync(site, "general", CommunityChannelKind.Public, ct);
        var ada = await PersonAsync(site, "ada", ct);
        var bob = await PersonAsync(site, "bob", ct);

        // The first message joins its writer; several first ones at once are all said.
        var lobby = await ChannelAsync(site, "lobby", CommunityChannelKind.Public, ct);
        var eager = await Task.WhenAll(Enumerable.Range(0, 6).Select(n =>
            Send(site, HttpMethod.Post, $"/chat/channels/{lobby}/messages", ada.Token, new { body = $"hi {n}" }, ct)));
        eager.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);

        var channels = await Ok(await Send(site, HttpMethod.Get, "/chat/channels", ada.Token, ct: ct), ct);
        channels.EnumerateArray().Should().ContainSingle(c => c.GetProperty("id").GetGuid() == general && !c.GetProperty("joined").GetBoolean());

        var hello = await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", ada.Token, new { body = " hello " }, ct), ct);
        hello.GetProperty("body").GetString().Should().Be("hello");
        hello.GetProperty("author").GetProperty("kind").GetString().Should().Be("user");
        var helloId = hello.GetProperty("id").GetGuid();

        (await Send(site, HttpMethod.Put, $"/chat/messages/{helloId}/reactions/{Uri.EscapeDataString("👍")}", bob.Token, ct: ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Send(site, HttpMethod.Put, $"/chat/messages/{helloId}/reactions/nope", bob.Token, ct: ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "a reaction is an emoji, not a word");
        var reply = await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", bob.Token,
            new { body = "in a thread", parentId = helloId }, ct), ct);
        reply.GetProperty("parentId").GetGuid().Should().Be(helloId);

        // Replies at the same moment are all counted.
        var busy = (await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{lobby}/messages", ada.Token, new { body = "busy" }, ct), ct)).GetProperty("id").GetGuid();
        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(n =>
            Send(site, HttpMethod.Post, $"/chat/channels/{lobby}/messages", bob.Token, new { body = $"re {n}", parentId = busy }, ct)));
        replies.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        (await Ok(await Send(site, HttpMethod.Get, $"/chat/channels/{lobby}/messages", ada.Token, ct: ct), ct))
            .EnumerateArray().First(m => m.GetProperty("id").GetGuid() == busy).GetProperty("replyCount").GetInt32().Should().Be(8);

        var page = await Ok(await Send(site, HttpMethod.Get, $"/chat/channels/{general}/messages", ada.Token, ct: ct), ct);
        var first = page.EnumerateArray().Should().ContainSingle().Subject;
        first.GetProperty("replyCount").GetInt32().Should().Be(1);
        var reaction = first.GetProperty("reactions").EnumerateArray().Should().ContainSingle().Subject;
        reaction.GetProperty("emoji").GetString().Should().Be("👍");
        reaction.GetProperty("count").GetInt32().Should().Be(1);
        reaction.GetProperty("mine").GetBoolean().Should().BeFalse();
        var thread = await Ok(await Send(site, HttpMethod.Get, $"/chat/channels/{general}/messages?parentId={helloId}", ada.Token, ct: ct), ct);
        thread.EnumerateArray().Select(m => m.GetProperty("body").GetString()).Should().Equal("in a thread");

        // A thread reply is not unread in the channel; a new message is, until read.
        (await UnreadAsync(site, ada, general, ct)).Should().Be(0);
        await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", bob.Token, new { body = "second" }, ct), ct);
        (await UnreadAsync(site, ada, general, ct)).Should().Be(1);
        (await Send(site, HttpMethod.Post, $"/chat/channels/{general}/read", ada.Token, ct: ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await UnreadAsync(site, ada, general, ct)).Should().Be(0);

        (await Send(site, HttpMethod.Patch, $"/chat/messages/{helloId}", bob.Token, new { body = "mine now" }, ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Ok(await Send(site, HttpMethod.Patch, $"/chat/messages/{helloId}", ada.Token, new { body = "hello all" }, ct), ct))
            .GetProperty("editedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
        (await Send(site, HttpMethod.Delete, $"/chat/messages/{helloId}", bob.Token, ct: ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Send(site, HttpMethod.Delete, $"/chat/messages/{helloId}", ada.Token, ct: ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var removed = (await Ok(await Send(site, HttpMethod.Get, $"/chat/channels/{general}/messages", ada.Token, ct: ct), ct))
            .EnumerateArray().First(m => m.GetProperty("id").GetGuid() == helloId);
        removed.GetProperty("deleted").GetBoolean().Should().BeTrue();
        removed.GetProperty("body").ValueKind.Should().Be(JsonValueKind.Null, "a removed message keeps its thread, not its text");

        (await Send(site, HttpMethod.Get, $"/chat/channels/{general}/messages", null, ct: ct))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "this app lets no guests in");
    }

    [DockerFact]
    public async Task The_client_script_is_served_for_the_app_with_its_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await SiteAsync("{}", ct);
        var res = await Send(site, HttpMethod.Get, "/chat.js", null, ct: ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Content.Headers.ContentType!.MediaType.Should().Be("text/javascript");
        res.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        var script = (await res.Content.ReadAsStringAsync(ct)).TrimEnd();
        script.Should().Contain("[data-dcms-chat]").And.EndWith($"(\"{App}\",{{\"title\":\"{App}\"}});");

        var again = SiteReq(site, HttpMethod.Get, $"/api/{App}/chat.js", null, null);
        again.Headers.TryAddWithoutValidation("If-None-Match", res.Headers.ETag!.Tag);
        (await fixture.Content.CreateClient().SendAsync(again, ct)).StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [DockerFact]
    public async Task Direct_messages_reach_only_people_who_share_a_channel()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await SiteAsync("""{ "guests": "post", "directMessages": "members" }""", ct);
        var general = await ChannelAsync(site, "general", CommunityChannelKind.Public, ct);
        var ada = await PersonAsync(site, "ada", ct);
        var bob = await PersonAsync(site, "bob", ct);
        var cy = await PersonAsync(site, "cy", ct);
        foreach (var who in new[] { ada, bob })
        {
            await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/join", who.Token, ct: ct), ct);
        }

        var people = await Ok(await Send(site, HttpMethod.Get, "/chat/people", ada.Token, ct: ct), ct);
        people.EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).Should().Equal(bob.Id);

        var direct = await Ok(await Send(site, HttpMethod.Post, "/chat/direct", ada.Token, new { people = new[] { bob.Id } }, ct), ct);
        direct.GetProperty("kind").GetString().Should().Be("direct");
        var directId = direct.GetProperty("id").GetGuid();
        (await Ok(await Send(site, HttpMethod.Post, "/chat/direct", bob.Token, new { people = new[] { ada.Id } }, ct), ct))
            .GetProperty("id").GetGuid().Should().Be(directId, "a set of people has one conversation, whoever opens it");

        await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{directId}/messages", ada.Token, new { body = "psst" }, ct), ct);
        (await UnreadAsync(site, bob, directId, ct)).Should().Be(1);
        (await Send(site, HttpMethod.Get, $"/chat/channels/{directId}/messages", cy.Token, ct: ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "a private conversation is not acknowledged to outsiders");
        (await Send(site, HttpMethod.Get, $"/chat/channels/{directId}/messages", null, ct: ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await Send(site, HttpMethod.Post, "/chat/direct", ada.Token, new { people = new[] { cy.Id } }, ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "ada and cy share no channel");
    }

    [DockerFact]
    public async Task Guests_write_only_where_the_app_and_the_channel_let_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await SiteAsync("""{ "guests": "post", "blockedWords": ["spam"] }""", ct);
        var lobby = await ChannelAsync(site, "lobby", CommunityChannelKind.Public, ct, allowGuests: true);
        var staff = await ChannelAsync(site, "staff", CommunityChannelKind.Public, ct);
        await ChannelAsync(site, "secret", CommunityChannelKind.Private, ct);

        var anonymous = await Ok(await Send(site, HttpMethod.Get, "/chat/channels", null, ct: ct), ct);
        anonymous.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Equal(lobby);
        (await Send(site, HttpMethod.Post, $"/chat/channels/{lobby}/messages", null, new { body = "hi" }, ct))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await Send(site, HttpMethod.Post, "/chat/guest", null, new { name = "N" }, ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var joined = await Ok(await Send(site, HttpMethod.Post, "/chat/guest", null, new { name = " Night  Owl " }, ct), ct);
        joined.GetProperty("me").GetProperty("name").GetString().Should().Be("Night Owl");
        var guest = joined.GetProperty("token").GetString()!;

        var said = await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{lobby}/messages", null, new { body = "hoot" }, ct, guest), ct);
        said.GetProperty("author").GetProperty("kind").GetString().Should().Be("guest");
        (await Send(site, HttpMethod.Post, $"/chat/channels/{staff}/messages", null, new { body = "hoot" }, ct, guest))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Send(site, HttpMethod.Post, "/chat/direct", null, new { people = new[] { Guid.NewGuid() } }, ct, guest))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "guests never get direct messages");
        (await Send(site, HttpMethod.Post, $"/chat/channels/{lobby}/messages", null, new { body = "cheap SPAM here" }, ct, guest))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var ada = await PersonAsync(site, "ada", ct);
        (await Send(site, HttpMethod.Post, "/chat/channels", ada.Token, new { name = "mine" }, ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "creating channels is a site permission");
    }

    [DockerFact]
    public async Task Owners_moderate_files_are_sniffed_and_reports_reach_the_console()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await SiteAsync("{}", ct);
        var general = await ChannelAsync(site, "general", CommunityChannelKind.Public, ct);
        var ada = await PersonAsync(site, "ada", ct);
        var bob = await PersonAsync(site, "bob", ct);
        await OwnAsync(site, general, ada, ct);
        await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/join", bob.Token, ct: ct), ct);

        (await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/members/{bob.Id}/mute", ada.Token, new { minutes = 10 }, ct), ct))
            .GetProperty("mutedUntil").ValueKind.Should().NotBe(JsonValueKind.Null);
        (await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", bob.Token, new { body = "let me" }, ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // Leaving, or being removed, does not end a mute.
        foreach (var leave in new[] { ("/leave", HttpMethod.Post, bob), ($"/members/{bob.Id}", HttpMethod.Delete, ada) })
        {
            (await Send(site, leave.Item2, $"/chat/channels/{general}{leave.Item1}", leave.Item3.Token, ct: ct)).IsSuccessStatusCode.Should().BeTrue();
            (await Ok(await Send(site, HttpMethod.Get, $"/chat/channels/{general}/members", ada.Token, ct: ct), ct))
                .EnumerateArray().Select(m => m.GetProperty("id").GetGuid()).Should().NotContain(bob.Id);
            (await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", bob.Token, new { body = "let me" }, ct))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await Send(site, HttpMethod.Post, $"/chat/channels/{general}/join", bob.Token, ct: ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            // Brought back by the owner, they are a member again, muted still.
            (await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/members", ada.Token, new { participantId = bob.Id }, ct), ct))
                .GetProperty("mutedUntil").ValueKind.Should().NotBe(JsonValueKind.Null);
        }
        await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/members/{bob.Id}/mute", ada.Token, new { minutes = 0 }, ct), ct);
        await Ok(await Send(site, HttpMethod.Patch, $"/chat/channels/{general}", ada.Token, new { slowModeSeconds = 60, topic = "Be kind" }, ct), ct);
        await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", bob.Token, new { body = "one" }, ct), ct);
        (await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", bob.Token, new { body = "two" }, ct))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "slow mode");
        await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", ada.Token, new { body = "owners are exempt" }, ct), ct);
        (await Send(site, HttpMethod.Patch, $"/chat/channels/{general}", bob.Token, new { topic = "mine" }, ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // A private channel's owner invites by name; the invited see it, nobody else is told.
        var secret = await ChannelAsync(site, "secret", CommunityChannelKind.Private, ct);
        await OwnAsync(site, secret, ada, ct);
        var stranger = await PersonAsync(site, "cy", ct);
        var candidates = await Ok(await Send(site, HttpMethod.Get, $"/chat/channels/{secret}/candidates?q=Member", ada.Token, ct: ct), ct);
        candidates.EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).Should().Contain(bob.Id).And.NotContain(ada.Id)
            .And.NotContain(stranger.Id, "an owner finds only people they share a channel with, not the site's whole directory");
        (await Send(site, HttpMethod.Get, $"/chat/channels/{secret}/candidates", bob.Token, ct: ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{secret}/members", ada.Token, new { participantId = bob.Id }, ct), ct);
        (await Ok(await Send(site, HttpMethod.Get, "/chat/channels", bob.Token, ct: ct), ct))
            .EnumerateArray().Should().Contain(c => c.GetProperty("id").GetGuid() == secret && c.GetProperty("joined").GetBoolean());

        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        var upload = await Ok(await Upload(site, general, ada, png, "dot.png", "application/octet-stream", ct), ct);
        upload.GetProperty("contentType").GetString().Should().Be("image/png", "the type is sniffed, never the client's word");
        (await Upload(site, general, ada, [(byte)'M', (byte)'Z', 0x90, 0], "tool.exe", "image/png", ct))
            .StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var withFile = await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", ada.Token,
            new { body = "", attachments = new[] { upload.GetProperty("id").GetGuid() } }, ct), ct);
        var url = withFile.GetProperty("attachments")[0].GetProperty("url").GetString()!;
        var served = await Send(site, HttpMethod.Get, url[$"/api/{App}".Length..], bob.Token, ct: ct);
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        served.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        served.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        (await served.Content.ReadAsByteArrayAsync(ct)).Should().Equal(png);

        // The storage cap is the workspace's: another environment's chat files count, here and for the library.
        using (var scope = fixture.Content.Services.CreateScope())
        using (RlsScope.Environment(site.TenantId, Guid.NewGuid()))
        {
            var db = scope.ServiceProvider.GetRequiredService<CommunityDbContext>();
            db.Attachments.Add(new CommunityAttachment
            {
                Id = Guid.NewGuid(), TenantId = site.TenantId, EnvironmentId = RlsScope.EnvironmentOverride!.Value, ChannelId = general, UploaderId = ada.Id,
                FileName = "huge.bin", ContentType = "text/plain", StorageKey = "x",
                // Room for exactly one more dot.png beside the one above.
                Size = Dcms.Shared.Data.Tenancy.Tenant.DefaultStorageQuotaBytes - 2 * png.Length,
            });
            await db.SaveChangesAsync(ct);
        }
        var atOnce = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Upload(site, general, ada, png, "dot.png", "image/png", ct)));
        atOnce.Count(r => r.IsSuccessStatusCode).Should().Be(1, "uploads at once cannot all take the last free space");
        atOnce.Count(r => r.StatusCode == HttpStatusCode.InsufficientStorage).Should().Be(23);
        var library = await Ok(await fixture.Admin.CreateClient().SendAsync(AdminReq(HttpMethod.Get, "/api/admin/media/usage", site.Owner, site.Tenant), ct), ct);
        library.GetProperty("totalBytes").GetInt64().Should().Be(library.GetProperty("quotaBytes").GetInt64());

        var bobs = (await Ok(await Send(site, HttpMethod.Get, $"/chat/channels/{general}/messages", ada.Token, ct: ct), ct))
            .EnumerateArray().First(m => m.GetProperty("body").GetString() == "one").GetProperty("id").GetGuid();
        (await Send(site, HttpMethod.Post, $"/chat/messages/{bobs}/report", ada.Token, new { reason = "Rude." }, ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Send(site, HttpMethod.Get, "/chat/reports", ada.Token, ct: ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "reports are for the app's moderators");

        var admin = fixture.Admin.CreateClient();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var notified = false;
        while (!notified && DateTime.UtcNow < deadline)
        {
            var list = await admin.SendAsync(AdminReq(HttpMethod.Get, "/api/admin/notifications", site.Owner, site.Tenant), ct);
            notified = (await list.Content.ReadAsStringAsync(ct)).Contains("A chat message was reported", StringComparison.Ordinal);
            if (!notified) await Task.Delay(250, ct);
        }
        notified.Should().BeTrue("a report reaches the bell of whoever may read the chat");
    }

    [DockerFact]
    public async Task Realtime_follows_membership()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await SiteAsync("""{ "guests": "read" }""", ct);
        var general = await ChannelAsync(site, "general", CommunityChannelKind.Public, ct);
        var secret = await ChannelAsync(site, "secret", CommunityChannelKind.Private, ct);
        var ada = await PersonAsync(site, "ada", ct);
        var bob = await PersonAsync(site, "bob", ct);
        foreach (var who in new[] { ada, bob })
        {
            await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/join", who.Token, ct: ct), ct);
        }

        await using var hub = await WebSocketsHubTests.Hub.ConnectAsync(fixture, site.Tenant, "chat.example", "https://chat.example", ct, App, ada.Token);
        (await hub.InvokeAsync("Subscribe", ct, "room", general.ToString("N"))).Should().BeNull();
        (await hub.InvokeAsync("Subscribe", ct, "inbox", ada.Inbox)).Should().BeNull();
        (await hub.InvokeAsync("Subscribe", ct, "inbox", bob.Inbox)).Should().NotBeNull("an inbox is its owner's alone");
        (await hub.InvokeAsync("Subscribe", ct, "room", secret.ToString("N"))).Should().NotBeNull("a private channel has no room");

        await Ok(await Send(site, HttpMethod.Post, $"/chat/channels/{general}/messages", bob.Token, new { body = "hi all" }, ct), ct);
        var heard = await NextAsync(hub, "room", ct);
        heard[2]!["kind"]!.GetValue<string>().Should().Be("message");
        heard[2]!["message"]!["body"]!.GetValue<string>().Should().Be("hi all");

        await Ok(await Send(site, HttpMethod.Post, "/chat/direct", bob.Token, new { people = new[] { ada.Id } }, ct), ct);
        var invited = await NextAsync(hub, "inbox", ct);
        invited[2]!["kind"]!.GetValue<string>().Should().Be("channel.added");

        await using var reader = await WebSocketsHubTests.Hub.ConnectAsync(fixture, site.Tenant, "chat.example", "https://chat.example", ct, App);
        (await reader.InvokeAsync("Subscribe", ct, "room", general.ToString("N"))).Should().NotBeNull("general does not allow guests");
        (await reader.InvokeAsync("Subscribe", ct, "typing", general.ToString("N"))).Should().NotBeNull("typing is for members");
    }

    [DockerFact]
    public async Task The_team_runs_channels_from_the_console()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await SiteAsync("{}", ct);
        var admin = fixture.Admin.CreateClient();
        var console = $"/api/admin/plugins/{App}/_chat";

        var news = await Ok(await admin.SendAsync(AdminReq(HttpMethod.Post, $"{console}/channels", site.Owner, site.Tenant,
            body: new { name = "News", topic = "From the team", postPolicy = "moderators" }), ct), ct);
        var newsId = news.GetProperty("id").GetGuid();
        news.GetProperty("joined").GetBoolean().Should().BeFalse("the team runs a channel without joining it");
        (await admin.SendAsync(AdminReq(HttpMethod.Post, $"{console}/channels", site.Owner, site.Tenant, body: new { name = "news" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        var welcome = await Ok(await admin.SendAsync(AdminReq(HttpMethod.Post, $"{console}/channels/{newsId}/messages", site.Owner, site.Tenant,
            body: new { body = "Welcome!" }), ct), ct);
        welcome.GetProperty("author").GetProperty("kind").GetString().Should().Be("team");

        var ada = await PersonAsync(site, "ada", ct);
        var heard = await Ok(await Send(site, HttpMethod.Get, $"/chat/channels/{newsId}/messages", ada.Token, ct: ct), ct);
        heard.EnumerateArray().Select(m => m.GetProperty("body").GetString()).Should().Equal("Welcome!");
        (await Send(site, HttpMethod.Post, $"/chat/channels/{newsId}/messages", ada.Token, new { body = "me too" }, ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "an announcements channel is the moderators'");

        var listed = await Ok(await admin.SendAsync(AdminReq(HttpMethod.Post, "/api/admin/contracts/chat.channels@1/List?plane=admin",
            site.Owner, site.Tenant, body: new { }), ct), ct);
        listed.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().Contain(newsId);

        await Ok(await admin.SendAsync(AdminReq(HttpMethod.Post, $"{console}/participants/{ada.Id}/ban", site.Owner, site.Tenant,
            body: new { days = 1, reason = "Cool off." }), ct), ct);
        (await Ok(await Send(site, HttpMethod.Get, "/chat/me", ada.Token, ct: ct), ct)).GetProperty("me").GetProperty("bannedUntil")
            .ValueKind.Should().NotBe(JsonValueKind.Null);
        var bans = await Ok(await admin.SendAsync(AdminReq(HttpMethod.Get, $"{console}/bans", site.Owner, site.Tenant), ct), ct);
        bans.EnumerateArray().Should().ContainSingle(b => b.GetProperty("person").GetProperty("id").GetGuid() == ada.Id);
    }

    private static async Task<JsonArray> NextAsync(WebSocketsHubTests.Hub hub, string channel, CancellationToken ct)
    {
        for (var i = 0; i < 10; i++)
        {
            var message = await hub.NextMessageAsync(ct);
            message.Should().NotBeNull($"a {channel} message was expected");
            if (message![0]!.GetValue<string>() == channel)
            {
                return message;
            }
        }
        throw new InvalidOperationException($"No {channel} message arrived.");
    }

    // ---- set-up --------------------------------------------------------------------------------

    private async Task<Site> SiteAsync(string config, CancellationToken ct)
    {
        var admin = fixture.Admin.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "cht-" + Guid.NewGuid().ToString("N")[..8];
        var tenant = await admin.SendAsync(AdminReq(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, "", "SuperAdmin",
            new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        tenant.StatusCode.Should().Be(HttpStatusCode.Created);
        var tenantId = (await tenant.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid();
        foreach (var (pluginId, instance, json) in new[] { ("visitor-auth", "members", "{}"), ("chat", App, config) })
        {
            var res = await admin.SendAsync(AdminReq(HttpMethod.Post, "/api/admin/plugins/instances", owner, slug,
                body: new { pluginId, slug = instance, name = instance, config = json }), ct);
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync(ct));
        }
        return new Site(slug, tenantId, owner);
    }

    /// <summary>A channel as the console makes one (C4); here straight into the table.</summary>
    private async Task<Guid> ChannelAsync(Site site, string name, CommunityChannelKind kind, CancellationToken ct, bool allowGuests = false)
    {
        using var scope = fixture.Content.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CommunityDbContext>();
        using var rls = RlsScope.Tenant(site.TenantId);
        var channel = new CommunityChannel
        {
            Id = Guid.NewGuid(), TenantId = site.TenantId, EnvironmentId = site.TenantId,
            Kind = kind, Name = name, AllowGuests = allowGuests,
        };
        db.Channels.Add(channel);
        await db.SaveChangesAsync(ct);
        return channel.Id;
    }

    private async Task OwnAsync(Site site, Guid channelId, Person person, CancellationToken ct)
    {
        using var scope = fixture.Content.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CommunityDbContext>();
        using var rls = RlsScope.Tenant(site.TenantId);
        db.Members.Add(new CommunityMember
        {
            Id = Guid.NewGuid(), TenantId = site.TenantId, EnvironmentId = site.TenantId,
            ChannelId = channelId, ParticipantId = person.Id, Role = CommunityMemberRole.Owner,
        });
        await db.SaveChangesAsync(ct);
    }

    private async Task<Person> PersonAsync(Site site, string name, CancellationToken ct)
    {
        var content = fixture.Content.CreateClient();
        var register = await content.SendAsync(SiteReq(site, HttpMethod.Post, "/api/members/register", null,
            new { email = $"{name}-{Guid.NewGuid():N}@site.test", password = "correct horse battery staple" }), ct);
        var token = (await Ok(register, ct)).GetProperty("accessToken").GetString()!;
        var me = (await Ok(await Send(site, HttpMethod.Get, "/chat/me", token, ct: ct), ct)).GetProperty("me");
        return new Person(token, me.GetProperty("id").GetGuid(), me.GetProperty("inbox").GetString()!);
    }

    private async Task<int> UnreadAsync(Site site, Person person, Guid channelId, CancellationToken ct) =>
        (await Ok(await Send(site, HttpMethod.Get, "/chat/channels", person.Token, ct: ct), ct))
        .EnumerateArray().First(c => c.GetProperty("id").GetGuid() == channelId).GetProperty("unread").GetInt32();

    private Task<HttpResponseMessage> Send(Site site, HttpMethod method, string path, string? token, object? body = null,
        CancellationToken ct = default, string? guest = null)
    {
        var req = SiteReq(site, method, $"/api/{App}{path}", token, body);
        if (guest is not null) req.Headers.Add("X-Dcms-Chat-Guest", guest);
        return fixture.Content.CreateClient().SendAsync(req, ct);
    }

    /// <summary>On Kestrel, since the in-memory test server enforces no request size (F206).</summary>
    [DockerFact]
    public async Task An_upload_over_the_request_limit_is_refused_by_the_real_server()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = await SiteAsync("{}", ct);
        var room = await ChannelAsync(site, "files", CommunityChannelKind.Public, ct);
        var ada = await PersonAsync(site, "ada", ct);
        (await Send(site, HttpMethod.Post, $"/chat/channels/{room}/join", ada.Token, ct: ct)).IsSuccessStatusCode.Should().BeTrue();

        // An address, not only a port: the CI image sets ASPNETCORE_HTTP_PORTS, which wins over a bare port.
        await using var host = fixture.Content.WithWebHostBuilder(b => b.UseSetting("urls", "http://127.0.0.1:0"));
        host.UseKestrel(0);
        using var started = host.CreateClient();
        // The default waits one second for the go-ahead and then sends anyway; on a busy machine the refusal
        // came later than that and closed the connection under the 11 MB.
        using var content = new HttpClient(new SocketsHttpHandler { Expect100ContinueTimeout = TimeSpan.FromMinutes(1) })
        {
            BaseAddress = started.BaseAddress,
        };
        foreach (var (token, bytes, expected) in new[]
        {
            (ada.Token, 11 * 1024 * 1024 + 1, HttpStatusCode.RequestEntityTooLarge),
            (null, 11 * 1024 * 1024 + 1, HttpStatusCode.Unauthorized), // asked who they are before the body is read
            (ada.Token, 1024, HttpStatusCode.OK),
        })
        {
            var req = SiteReq(site, HttpMethod.Post, $"/api/{App}/chat/channels/{room}/files", token, null);
            req.Content = new MultipartFormDataContent { { new ByteArrayContent([.. Enumerable.Repeat((byte)'a', bytes)]), "file", "a.txt" } };
            req.Headers.ExpectContinue = true; // the answer comes instead of the go-ahead to send the body
            (await content.SendAsync(req, ct)).StatusCode.Should().Be(expected, $"{bytes} bytes, signed in: {token is not null}");
        }
    }

    private Task<HttpResponseMessage> Upload(Site site, Guid channelId, Person person, byte[] bytes, string name, string type, CancellationToken ct)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(type);
        form.Add(file, "file", name);
        var req = SiteReq(site, HttpMethod.Post, $"/api/{App}/chat/channels/{channelId}/files", person.Token, null);
        req.Content = form;
        return fixture.Content.CreateClient().SendAsync(req, ct);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage res, CancellationToken ct)
    {
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync(ct));
        return await res.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private static HttpRequestMessage SiteReq(Site site, HttpMethod method, string url, string? token, object? body)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Dcms-Tenant", site.Tenant);
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static HttpRequestMessage AdminReq(HttpMethod method, string url, Guid sub, string slug, string roles = "", object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (roles.Length > 0) req.Headers.Add("X-Test-Roles", roles);
        if (slug.Length > 0) req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }
}
