using System.Text.Json;
using Dcms.Plugins.WebSockets.Api;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Community;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Plugins.Chat;

/// <summary>
/// The Chat plugin's WebSockets channel set (ADR 0038). A public channel's events go to
/// <c>room/{channelId}</c>; a private channel's and a direct conversation's go to each member's
/// <c>inbox/{subjectId}</c>, so removing someone takes effect at once with no group to evict them
/// from. <c>typing/{channelId}</c> is the one channel browsers publish on.
/// </summary>
public static class ChatRealtime
{
    public const string Room = "room";
    public const string Typing = "typing";
    public const string Inbox = "inbox";

    public static readonly WebSocketChannelSet Set = new(ChatPlugin.PluginId,
    [
        new ChannelDefinition(Room,
            Description: "A public channel's new, edited and removed messages, reactions and member changes, keyed by the channel id.",
            Keyed: true, Subscribe: SubscribeAccess.Plugin, Publish: PublishAccess.None),
        new ChannelDefinition(Typing,
            Description: "Who is typing in a channel, keyed by the channel id. Browsers publish; the hub adds the sender.",
            Keyed: true, Subscribe: SubscribeAccess.Plugin, Publish: PublishAccess.Plugin,
            Schema: JsonDocument.Parse("""{"type":"object","properties":{"stop":{"type":"boolean"}}}""").RootElement.Clone()),
        new ChannelDefinition(Inbox,
            Description: "One person's private stream: their private channels' and direct conversations' events, invitations and bans.",
            Keyed: true, Subscribe: SubscribeAccess.Self, Publish: PublishAccess.None),
    ], AuthorizeAsync);

    /// <summary>Who may hear a public channel, and who may see and send typing in any channel.</summary>
    public static async Task<string?> AuthorizeAsync(ChannelAccessRequest request, CancellationToken ct)
    {
        if (!Guid.TryParseExact(request.Key, "N", out var channelId))
        {
            return "Unknown channel.";
        }
        var settings = ChatSettings.Parse(request.Instance.Config);
        var (tenantId, environmentId) = (request.Instance.TenantId, request.Instance.EnvironmentId);
        var db = request.Services.GetRequiredService<CommunityDbContext>();
        // rls: the hub's RlsScope.Environment block for the connection's tenant and environment,
        // which are also named here.
        var channel = await db.Channels.IgnoreTenantFilter().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == channelId && c.TenantId == tenantId && c.EnvironmentId == environmentId
                                      && c.ArchivedAt == null, ct);
        if (channel is null)
        {
            return "Unknown channel.";
        }

        switch (request.Channel)
        {
            case Room:
                if (channel.Kind != CommunityChannelKind.Public)
                {
                    return "Private conversations arrive in your inbox.";
                }
                if (request.UserId is not null)
                {
                    return null;
                }
                // Not signed in: only where the app lets guests in, on channels that allow them;
                // a guest who may write proves who they are with their token.
                var guestRead = settings.Guests == GuestAccess.Read
                    || (settings.Guests == GuestAccess.Post
                        && request.Services.GetRequiredService<GuestTokens>()
                            .Read(request.Instance.InstanceId, request.Query(GuestTokens.QueryName)) is not null);
                return channel.AllowGuests && guestRead ? null : "Sign in to read this channel.";

            case Typing:
                if (!settings.Presence)
                {
                    return "Typing indicators are off in this chat.";
                }
                var me = request.UserId is { } subject
                    ? await CommunityParticipants.FindUserAsync(db, tenantId, environmentId, subject, ct)
                    : null;
                if (me is null)
                {
                    return "Sign in to see who is typing.";
                }
                if (request.Publish && CommunityParticipants.IsBanned(me))
                {
                    return "You are banned from this chat.";
                }
                if (channel.Kind == CommunityChannelKind.Public && !request.Publish)
                {
                    return null;
                }
                var member = await db.Members.IgnoreTenantFilter()
                    .AnyAsync(m => m.ChannelId == channelId && m.ParticipantId == me.Id && m.TenantId == tenantId, ct);
                return member ? null : "Join the channel first.";

            default:
                return "Unknown channel.";
        }
    }
}
