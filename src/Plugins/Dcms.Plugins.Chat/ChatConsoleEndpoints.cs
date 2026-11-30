using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.Shared.Data.Community;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Plugins.Chat;

/// <summary>
/// The console's side (ADR 0038, #675), under <c>/api/admin/plugins/{app}/_chat</c>: members with
/// <c>plugin:chat:read</c> see every channel, conversation and report; with <c>manage</c> they run
/// channels, write as the team and moderate. The rules are <see cref="ChatFlow"/>'s, with the
/// caller as the team.
/// </summary>
internal static class ChatConsoleEndpoints
{
    public sealed record PostBody(string? Body, Guid? ParentId);
    public sealed record ParticipantBody(Guid ParticipantId);

    public static void Map(IPluginEndpointBuilder endpoints)
    {
        endpoints.MapGet("/_chat/channels", (IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.ChannelsAsync(ct)), ct))
            .RequirePluginPermission("read")
            .Cli("channels", "The chat's channels and direct conversations.", OpRisk.Read, externalText: true);

        endpoints.MapPost("/_chat/channels", (ChatFlow.ChannelInput body, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.CreateChannelAsync(body, ct)), ct))
            .RequirePluginPermission("manage").AuditAs("channel.created")
            .Cli("channel-create", "Creates a public or private channel.", OpRisk.Safe);

        endpoints.MapPatch("/_chat/channels/{channelId:guid}", (Guid channelId, ChatFlow.ChannelInput body, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.UpdateChannelAsync(channelId, body with { Kind = null }, ct)), ct))
            .RequirePluginPermission("manage").AuditAs("channel.updated")
            .Cli("channel-update", "Changes a channel's name, topic, who posts, guests and slow mode.", OpRisk.Safe);

        endpoints.MapDelete("/_chat/channels/{channelId:guid}", (Guid channelId, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => { await flow.ArchiveChannelAsync(channelId, ct); return Results.NoContent(); }, ct))
            .RequirePluginPermission("manage").AuditAs("channel.archived")
            .Cli("channel-archive", "Archives a channel: it leaves every member's list.", OpRisk.Dangerous, humanOnly: true);

        endpoints.MapGet("/_chat/channels/{channelId:guid}/messages", (Guid channelId, Guid? parentId, DateTimeOffset? before, int? limit,
                IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.MessagesAsync(channelId, parentId, before, limit ?? ChatFlow.PageSize, ct)), ct))
            .RequirePluginPermission("read")
            .Cli("channel-messages", "A channel's latest messages, or one thread's replies.", OpRisk.Read, externalText: true);

        endpoints.MapPost("/_chat/channels/{channelId:guid}/messages", (Guid channelId, PostBody body, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.PostAsync(channelId, body.Body, body.ParentId, null, ct)), ct))
            .RequirePluginPermission("manage").AuditAs("message.posted")
            .Cli("post", "Writes in a channel as the team.", OpRisk.Safe, humanOnly: true);

        endpoints.MapDelete("/_chat/messages/{messageId:guid}", (Guid messageId, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => { await flow.DeleteAsync(messageId, ct); return Results.NoContent(); }, ct))
            .RequirePluginPermission("manage").AuditAs("message.removed")
            .Cli("message-remove", "Removes a message.", OpRisk.Dangerous, humanOnly: true);

        endpoints.MapGet("/_chat/channels/{channelId:guid}/members", (Guid channelId, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.MembersAsync(channelId, ct)), ct))
            .RequirePluginPermission("read")
            .Cli("members", "A channel's members, their roles and mutes.", OpRisk.Read, externalText: true);

        endpoints.MapPost("/_chat/channels/{channelId:guid}/members", (Guid channelId, ParticipantBody body, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.AddMemberAsync(channelId, body.ParticipantId, ct)), ct))
            .RequirePluginPermission("manage").AuditAs("member.added")
            .Cli("member-add", "Adds someone to a channel.", OpRisk.Safe);

        endpoints.MapDelete("/_chat/channels/{channelId:guid}/members/{participantId:guid}", (Guid channelId, Guid participantId, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => { await flow.RemoveMemberAsync(channelId, participantId, ct); return Results.NoContent(); }, ct))
            .RequirePluginPermission("manage").AuditAs("member.removed")
            .Cli("member-remove", "Removes someone from a channel.", OpRisk.Safe);

        endpoints.MapPost("/_chat/channels/{channelId:guid}/members/{participantId:guid}/mute", (Guid channelId, Guid participantId, ChatSiteEndpoints.MuteBody body,
                IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.MuteAsync(channelId, participantId, body.Minutes, ct)), ct))
            .RequirePluginPermission("manage").AuditAs("member.muted")
            .Cli("member-mute", "Mutes a member of a channel for some minutes; 0 lifts it.", OpRisk.Safe);

        endpoints.MapPut("/_chat/channels/{channelId:guid}/members/{participantId:guid}/role", (Guid channelId, Guid participantId, ChatSiteEndpoints.RoleBody body,
                IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.SetRoleAsync(channelId, participantId, body.Role, ct)), ct))
            .RequirePluginPermission("manage").AuditAs("member.role.changed")
            .Cli("member-role", "Makes a member a moderator or owner of a channel, or a member again.", OpRisk.Safe);

        endpoints.MapGet("/_chat/people", (string? q, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.DirectoryAsync(q, ct)), ct))
            .RequirePluginPermission("read")
            .Cli("people", "Everyone who has used the chat, matching a name.", OpRisk.Read, externalText: true);

        endpoints.MapGet("/_chat/files/{attachmentId:guid}", (Guid attachmentId, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, flow => ChatFiles.ServeAsync(flow, attachmentId, http, ct), ct))
            .RequirePluginPermission("read")
            .Cli("file", "A file posted in the chat.", OpRisk.Read, humanOnly: true);

        endpoints.MapGet("/_chat/reports", (bool? resolved, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.ReportsAsync(resolved != true, ct)), ct))
            .RequirePluginPermission("read")
            .Cli("reports", "The reports members filed, open or resolved.", OpRisk.Read, externalText: true);

        endpoints.MapPost("/_chat/reports/{reportId:guid}", (Guid reportId, ChatSiteEndpoints.ResolveBody body, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => { await flow.ResolveAsync(reportId, body.Resolution, ct); return Results.NoContent(); }, ct))
            .RequirePluginPermission("manage").AuditAs("report.resolved")
            .Cli("report-resolve", "Settles a report: dismissed, removed (the message) or banned (its author).", OpRisk.Dangerous, humanOnly: true);

        endpoints.MapGet("/_chat/bans", (IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.BansAsync(ct)), ct))
            .RequirePluginPermission("read")
            .Cli("bans", "Who is banned from the chat, until when and why.", OpRisk.Read, externalText: true);

        endpoints.MapPost("/_chat/participants/{participantId:guid}/ban", (Guid participantId, ChatSiteEndpoints.BanBody body, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => Results.Ok(await flow.BanAsync(participantId, body.Days, body.Reason, ct)), ct))
            .RequirePluginPermission("manage").AuditAs("participant.banned")
            .Cli("ban", "Bans someone from writing in the chat, for some days or for good.", OpRisk.Dangerous, humanOnly: true);

        endpoints.MapDelete("/_chat/participants/{participantId:guid}/ban", (Guid participantId, IPluginContext context, HttpContext http, CancellationToken ct) =>
                Run(context, http, async flow => { await flow.UnbanAsync(participantId, ct); return Results.NoContent(); }, ct))
            .RequirePluginPermission("manage").AuditAs("participant.unbanned")
            .Cli("unban", "Lets a banned person write again.", OpRisk.Safe);
    }

    /// <summary>The team: one participant per console member, named for the tenant rather than the person.</summary>
    private static async Task<ChatFlow> FlowAsync(IPluginContext context, HttpContext http, CancellationToken ct)
    {
        var instance = context.Instance ?? throw new InvalidOperationException("Chat routes are per app.");
        var app = new ChatApp(context.TenantId, instance.EnvironmentId, instance.InstanceId, instance.Slug, ChatSettings.Parse(instance.Config));
        var db = http.RequestServices.GetRequiredService<CommunityDbContext>();
        var member = context.Actor.Id ?? throw new ChatProblem(401, "Sign in to the console.");
        var team = await CommunityParticipants.EnsureAsync(db, app.TenantId, app.EnvironmentId, CommunityParticipantKind.Team, member, "Team", ct);
        return new ChatFlow(app, new ChatCaller(team, CanCreateChannels: true, CanModerate: true), db, http.RequestServices);
    }

    private static async Task<IResult> Run(IPluginContext context, HttpContext http, Func<ChatFlow, Task<IResult>> action, CancellationToken ct)
    {
        try
        {
            return await action(await FlowAsync(context, http, ct));
        }
        catch (ChatProblem problem)
        {
            return Results.Problem(problem.Message, statusCode: problem.Status);
        }
    }
}
