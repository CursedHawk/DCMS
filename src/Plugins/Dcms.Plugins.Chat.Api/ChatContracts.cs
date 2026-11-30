using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;

namespace Dcms.Plugins.Chat.Api;

/// <summary>The Chat plugin's console permissions (<c>plugin:chat:{action}</c>).</summary>
public static class ChatPermissions
{
    /// <summary>Read channels, direct messages and reports in the console.</summary>
    public const string Read = "plugin:chat:read";

    /// <summary>Create and change channels, post as the team, and moderate.</summary>
    public const string Manage = "plugin:chat:manage";
}

/// <param name="IncludeDirect">Also people's direct conversations, which are private to them.</param>
public sealed record ChannelQuery(bool IncludeDirect = false, int Limit = 100);

/// <param name="Kind">"public", "private" or "direct".</param>
public sealed record ChannelSummary(Guid Id, string Kind, string Name, string? Topic, bool AllowGuests, DateTimeOffset LastMessageAt);

public sealed record ChannelList(IReadOnlyList<ChannelSummary> Items);

public sealed record ChannelMessagesQuery(Guid ChannelId, int Limit = 50);

/// <param name="AuthorKind">"user", "guest" or "team".</param>
/// <param name="Body">Null for a removed message.</param>
public sealed record ChannelLine(Guid Id, string Author, string AuthorKind, string? Body, DateTimeOffset CreatedAt, Guid? ParentId, int ReplyCount);

public sealed record ChannelMessages(Guid ChannelId, IReadOnlyList<ChannelLine> Messages);

/// <summary>Someone wrote in the chat: a channel, a thread or a direct conversation.</summary>
[ContractEvent("chat.message.posted")]
public sealed record ChatMessagePosted(Guid ChannelId, Guid MessageId, Guid AuthorId, string AuthorKind, Guid? ParentId) : IPluginEvent;

/// <summary>A member reported a message to the moderators.</summary>
[ContractEvent("chat.message.reported")]
public sealed record ChatMessageReported(Guid ChannelId, Guid MessageId, Guid ReportId) : IPluginEvent;

/// <summary>The site's community chat (ADR 0038): its channels and what is said in them.</summary>
[DcmsContract("chat.channels", 1,
    Description = "The site's community chat: channels, direct conversations and their messages.",
    Events = [typeof(ChatMessagePosted), typeof(ChatMessageReported)])]
public interface IChatChannels
{
    [Operation(OpRisk.Read, Permission = ChatPermissions.Read, Expose = OpExposure.Admin | OpExposure.Ai,
        ReturnsExternalText = true, Description = "The chat's channels, most recently active first; direct conversations only when asked for.")]
    Task<ChannelList> ListAsync(ChannelQuery input, CancellationToken ct);

    [Operation(OpRisk.Read, Permission = ChatPermissions.Read, Expose = OpExposure.Admin | OpExposure.Ai,
        ReturnsExternalText = true, Description = "A channel's latest messages, oldest first.")]
    Task<ChannelMessages> GetMessagesAsync(ChannelMessagesQuery input, CancellationToken ct);
}
