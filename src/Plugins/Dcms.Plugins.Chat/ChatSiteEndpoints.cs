using Dcms.Plugins.UserAuth.Api;
using Dcms.Plugins.VisitorAuth.Api;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.Shared.Data.Community;
using Dcms.Shared.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Plugins.Chat;

/// <summary>
/// The members' side of the chat, on the site plane under <c>/api/{app}/chat</c> (ADR 0038). Who
/// is asking is the site's sign-in (Visitor Authentication or User Authentication), else a guest
/// token in <c>X-Dcms-Chat-Guest</c>, else nobody. Every rule lives in <see cref="ChatFlow"/>, which
/// the console shares; the routes only say who is asking.
/// </summary>
internal static class ChatSiteEndpoints
{
    private const string Member = "Any member of the site, or a guest where the app allows them; ChatFlow checks each channel.";
    private const string Chatter = "Each message is the chat's own record; a record per line would only copy the conversation.";

    public sealed record GuestBody(string? Name);
    public sealed record PostBody(string? Body, Guid? ParentId, List<Guid>? Attachments);
    public sealed record EditBody(string? Body);
    public sealed record DirectBody(List<Guid>? People);
    public sealed record ParticipantBody(Guid ParticipantId);
    public sealed record MuteBody(int Minutes);
    public sealed record RoleBody(string? Role);
    public sealed record BanBody(int? Days, string? Reason);
    public sealed record ReportBody(string? Reason);
    public sealed record ResolveBody(string? Resolution);

    public static void Map(IPluginEndpointBuilder endpoints)
    {
        endpoints.MapGet("/chat.js", (HttpContext http, IPluginContext context) => Site.ChatClient.Serve(http, context.Instance))
            .PermissionExempt("The chat's script: as public as the page that loads it, and it carries only the app's name.");

        endpoints.MapGet("/chat/me", async (HttpContext http, IPluginContext context, CancellationToken ct) =>
        {
            var flow = await FlowAsync(http, context, ct);
            var s = flow.App.Settings;
            var me = flow.Caller.Me;
            return Results.Ok(new
            {
                app = new
                {
                    slug = flow.App.Slug,
                    guests = s.Guests.Lower(), directMessages = s.DirectMessages.Lower(), threads = s.Threads,
                    reactions = s.Reactions, attachments = s.Attachments, maxAttachmentMb = s.MaxAttachmentMb, presence = s.Presence,
                },
                me = me is null ? null : new
                {
                    id = me.Id, name = me.DisplayName, kind = me.Kind.Lower(),
                    // The key of their inbox on the hub, where private conversations arrive.
                    inbox = me.Kind == CommunityParticipantKind.User ? me.SubjectId.ToString("N") : null,
                    canCreateChannels = flow.Caller.CanCreateChannels || flow.Caller.CanModerate,
                    canModerate = flow.Caller.CanModerate,
                    bannedUntil = CommunityParticipants.IsBanned(me) ? me.BannedUntil : null,
                },
            });
        }).PermissionExempt(Member);

        endpoints.MapPost("/chat/guest", async (GuestBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
            await Guard(async () =>
            {
                var app = App(context);
                if (app.Settings.Guests != GuestAccess.Post)
                {
                    throw new ChatProblem(403, "Sign in to take part in this chat.");
                }
                var (name, problem) = ChatNames.Check(body.Name);
                if (name is null)
                {
                    throw new ChatProblem(400, problem!);
                }
                ChatLimits.Admit($"guest:{ClientAddress.Of(http)}", TimeSpan.FromHours(1), 10, "Too many guests from this address; try again later.");
                var guest = new ChatGuest(Guid.NewGuid(), name);
                var db = http.RequestServices.GetRequiredService<CommunityDbContext>();
                var me = await CommunityParticipants.EnsureAsync(db, app.TenantId, app.EnvironmentId, CommunityParticipantKind.Guest, guest.Id, name, ct);
                var token = http.RequestServices.GetRequiredService<GuestTokens>().Issue(app.InstanceId, guest);
                return Results.Ok(new { token, me = new { id = me.Id, name = me.DisplayName, kind = me.Kind.Lower() } });
            }))
            .PermissionExempt("Where the app lets guests write: a nickname buys a token for its public channels that allow guests; capped per address.")
            .SkipAudit("A guest is a nickname; what they write is the chat's own record.");

        endpoints.MapGet("/chat/channels", (HttpContext http, IPluginContext context, CancellationToken ct) =>
            Run(http, context, async flow => Results.Ok(await flow.ChannelsAsync(ct)), ct)).PermissionExempt(Member);

        endpoints.MapPost("/chat/channels", (ChatFlow.ChannelInput body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.CreateChannelAsync(body, ct)), ct))
            .PermissionExempt("Site users holding chat:{app}:channels:create (or the app's moderators); ChatFlow checks.")
            .AuditAs("channel.created");

        endpoints.MapPatch("/chat/channels/{channelId:guid}", (Guid channelId, ChatFlow.ChannelInput body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.UpdateChannelAsync(channelId, body with { Kind = null }, ct)), ct))
            .PermissionExempt("The channel's moderators; ChatFlow checks.")
            .AuditAs("channel.updated");

        endpoints.MapDelete("/chat/channels/{channelId:guid}", (Guid channelId, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.ArchiveChannelAsync(channelId, ct); return Results.NoContent(); }, ct))
            .PermissionExempt("The channel's moderators; ChatFlow checks.")
            .AuditAs("channel.archived");

        endpoints.MapPost("/chat/channels/{channelId:guid}/join", (Guid channelId, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.JoinAsync(channelId, ct)), ct))
            .PermissionExempt(Member).SkipAudit("Joining a public channel is the member's own business, shown in the channel.");

        endpoints.MapPost("/chat/channels/{channelId:guid}/leave", (Guid channelId, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.RemoveMemberAsync(channelId, flow.Caller.Me?.Id ?? Guid.Empty, ct); return Results.NoContent(); }, ct))
            .PermissionExempt(Member).SkipAudit("Leaving is the member's own business, shown in the channel.");

        endpoints.MapPost("/chat/channels/{channelId:guid}/read", (Guid channelId, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.MarkReadAsync(channelId, ct); return Results.NoContent(); }, ct))
            .PermissionExempt(Member).SkipAudit("A read marker.");

        endpoints.MapGet("/chat/channels/{channelId:guid}/members", (Guid channelId, HttpContext http, IPluginContext context, CancellationToken ct) =>
            Run(http, context, async flow => Results.Ok(await flow.MembersAsync(channelId, ct)), ct)).PermissionExempt(Member);

        endpoints.MapGet("/chat/channels/{channelId:guid}/candidates", (Guid channelId, string? q, HttpContext http, IPluginContext context, CancellationToken ct) =>
            Run(http, context, async flow => Results.Ok(await flow.CandidatesAsync(channelId, q, ct)), ct))
            .PermissionExempt("The channel's moderators; ChatFlow checks.");

        endpoints.MapPost("/chat/channels/{channelId:guid}/members", (Guid channelId, ParticipantBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.AddMemberAsync(channelId, body.ParticipantId, ct)), ct))
            .PermissionExempt("The channel's moderators; ChatFlow checks.")
            .AuditAs("member.added");

        endpoints.MapDelete("/chat/channels/{channelId:guid}/members/{participantId:guid}", (Guid channelId, Guid participantId, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.RemoveMemberAsync(channelId, participantId, ct); return Results.NoContent(); }, ct))
            .PermissionExempt("The channel's moderators, or the member themselves; ChatFlow checks.")
            .AuditAs("member.removed");

        endpoints.MapPost("/chat/channels/{channelId:guid}/members/{participantId:guid}/mute", (Guid channelId, Guid participantId, MuteBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.MuteAsync(channelId, participantId, body.Minutes, ct)), ct))
            .PermissionExempt("The channel's moderators; ChatFlow checks.")
            .AuditAs("member.muted");

        endpoints.MapPut("/chat/channels/{channelId:guid}/members/{participantId:guid}/role", (Guid channelId, Guid participantId, RoleBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.SetRoleAsync(channelId, participantId, body.Role, ct)), ct))
            .PermissionExempt("The channel's owner; ChatFlow checks.")
            .AuditAs("member.role.changed");

        endpoints.MapGet("/chat/channels/{channelId:guid}/messages", (Guid channelId, Guid? parentId, DateTimeOffset? before, int? limit,
                HttpContext http, IPluginContext context, CancellationToken ct) =>
            Run(http, context, async flow => Results.Ok(await flow.MessagesAsync(channelId, parentId, before, limit ?? ChatFlow.PageSize, ct)), ct))
            .PermissionExempt(Member);

        endpoints.MapPost("/chat/channels/{channelId:guid}/messages", (Guid channelId, PostBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.PostAsync(channelId, body.Body, body.ParentId, body.Attachments, ct)), ct))
            .PermissionExempt(Member).SkipAudit(Chatter);

        endpoints.MapPost("/chat/channels/{channelId:guid}/files", (Guid channelId, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await ChatFiles.UploadAsync(flow, channelId, http.Request, ct)), ct))
            // The file is no parameter: it would be received whole before anything asked who sends it.
            .Accepts<IFormFile>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(ChatFiles.MaxRequestBytes))
            .PermissionExempt(Member).SkipAudit("A file only counts once a message carries it, and the message is the chat's own record.");

        endpoints.MapGet("/chat/files/{attachmentId:guid}", (Guid attachmentId, HttpContext http, IPluginContext context, CancellationToken ct) =>
            Run(http, context, flow => ChatFiles.ServeAsync(flow, attachmentId, http, ct), ct)).PermissionExempt(Member);

        endpoints.MapPatch("/chat/messages/{messageId:guid}", (Guid messageId, EditBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.EditAsync(messageId, body.Body, ct)), ct))
            .PermissionExempt("The message's author; ChatFlow checks.").SkipAudit(Chatter);

        endpoints.MapDelete("/chat/messages/{messageId:guid}", (Guid messageId, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.DeleteAsync(messageId, ct); return Results.NoContent(); }, ct))
            .PermissionExempt("The message's author or a moderator; ChatFlow checks.")
            .AuditAs("message.removed");

        endpoints.MapPut("/chat/messages/{messageId:guid}/reactions/{emoji}", (Guid messageId, string emoji, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.ReactAsync(messageId, emoji, on: true, ct); return Results.NoContent(); }, ct))
            .PermissionExempt(Member).SkipAudit(Chatter);

        endpoints.MapDelete("/chat/messages/{messageId:guid}/reactions/{emoji}", (Guid messageId, string emoji, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.ReactAsync(messageId, emoji, on: false, ct); return Results.NoContent(); }, ct))
            .PermissionExempt(Member).SkipAudit(Chatter);

        endpoints.MapPost("/chat/messages/{messageId:guid}/report", (Guid messageId, ReportBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.ReportAsync(messageId, body.Reason, ct); return Results.NoContent(); }, ct))
            .PermissionExempt(Member).AuditAs("message.reported");

        endpoints.MapPost("/chat/direct", (DirectBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.StartDirectAsync(body.People, ct)), ct))
            .PermissionExempt("Signed-in members, as the app's direct-message setting allows; ChatFlow checks.")
            .SkipAudit("Opening a conversation stores nobody's words; its messages are the chat's own record.");

        endpoints.MapGet("/chat/people", (string? q, HttpContext http, IPluginContext context, CancellationToken ct) =>
            Run(http, context, async flow => Results.Ok(await flow.PeopleAsync(q, ct)), ct)).PermissionExempt(Member);

        endpoints.MapPost("/chat/presence", (HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, flow => { flow.Heartbeat(); return Task.FromResult(Results.NoContent()); }, ct))
            .PermissionExempt(Member).SkipAudit("A heartbeat, held in memory.");

        // The app's moderators (chat:{app}:chat:moderate).
        endpoints.MapGet("/chat/reports", (bool? resolved, HttpContext http, IPluginContext context, CancellationToken ct) =>
            Run(http, context, async flow => Results.Ok(await flow.ReportsAsync(resolved != true, ct)), ct))
            .PermissionExempt("The app's moderators; ChatFlow checks.");

        endpoints.MapPost("/chat/reports/{reportId:guid}", (Guid reportId, ResolveBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.ResolveAsync(reportId, body.Resolution, ct); return Results.NoContent(); }, ct))
            .PermissionExempt("The app's moderators; ChatFlow checks.").AuditAs("report.resolved");

        endpoints.MapGet("/chat/bans", (HttpContext http, IPluginContext context, CancellationToken ct) =>
            Run(http, context, async flow => Results.Ok(await flow.BansAsync(ct)), ct))
            .PermissionExempt("The app's moderators; ChatFlow checks.");

        endpoints.MapPost("/chat/participants/{participantId:guid}/ban", (Guid participantId, BanBody body, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => Results.Ok(await flow.BanAsync(participantId, body.Days, body.Reason, ct)), ct))
            .PermissionExempt("The app's moderators; ChatFlow checks.").AuditAs("participant.banned");

        endpoints.MapDelete("/chat/participants/{participantId:guid}/ban", (Guid participantId, HttpContext http, IPluginContext context, CancellationToken ct) =>
                Run(http, context, async flow => { await flow.UnbanAsync(participantId, ct); return Results.NoContent(); }, ct))
            .PermissionExempt("The app's moderators; ChatFlow checks.").AuditAs("participant.unbanned");
    }

    private static ChatApp App(IPluginContext context)
    {
        var instance = context.Instance ?? throw new InvalidOperationException("Chat routes are per app.");
        return new ChatApp(context.TenantId, instance.EnvironmentId, instance.InstanceId, instance.Slug, ChatSettings.Parse(instance.Config));
    }

    /// <summary>Who is asking: the signed-in person, else the guest their token names, else nobody.</summary>
    private static async Task<ChatFlow> FlowAsync(HttpContext http, IPluginContext context, CancellationToken ct)
    {
        var app = App(context);
        var db = http.RequestServices.GetRequiredService<CommunityDbContext>();
        var caller = ChatCaller.Anonymous;
        if (await context.Contracts.CurrentVisitorAsync(ct) is { } visitor)
        {
            var me = await CommunityParticipants.EnsureAsync(db, app.TenantId, app.EnvironmentId, CommunityParticipantKind.User,
                visitor.Id, visitor.DisplayName is { Length: > 0 } name ? name : $"Member {visitor.Id.ToString("N")[..6]}", ct);
            var granted = context.Contracts.TryGet<IUserAccess>() is { } access
                ? (await access.ListPermissionsAsync(ct)).Permissions
                : [];
            caller = new ChatCaller(me,
                granted.Contains(ChatSitePermissions.CreateChannels(app.Slug)),
                granted.Contains(ChatSitePermissions.Moderate(app.Slug)));
        }
        else if (app.Settings.Guests == GuestAccess.Post
                 && http.RequestServices.GetRequiredService<GuestTokens>().Read(app.InstanceId, http.Request.Headers[GuestTokens.Header]) is { } guest)
        {
            var me = await CommunityParticipants.EnsureAsync(db, app.TenantId, app.EnvironmentId, CommunityParticipantKind.Guest,
                guest.Id, guest.Nickname, ct);
            caller = new ChatCaller(me, false, false);
        }
        return new ChatFlow(app, caller, db, http.RequestServices);
    }

    private static Task<IResult> Run(HttpContext http, IPluginContext context, Func<ChatFlow, Task<IResult>> action, CancellationToken ct) =>
        Guard(async () => await action(await FlowAsync(http, context, ct)));

    private static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ChatProblem problem)
        {
            return Results.Problem(problem.Message, statusCode: problem.Status);
        }
    }
}
