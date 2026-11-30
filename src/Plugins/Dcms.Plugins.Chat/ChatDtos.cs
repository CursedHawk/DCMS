using Dcms.Shared.Data.Community;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Plugins.Chat;

// What the site client and the console see. Enums travel as lowercase words.

public sealed record AuthorDto(Guid Id, string Name, string Kind);

public sealed record ReactionDto(string Emoji, int Count, bool Mine);

public sealed record AttachmentDto(Guid Id, string Name, string ContentType, long Size, string Url);

public sealed record MessageDto(
    Guid Id, Guid ChannelId, Guid? ParentId, AuthorDto Author, string? Body, DateTimeOffset CreatedAt,
    DateTimeOffset? EditedAt, bool Deleted, int ReplyCount, DateTimeOffset? LastReplyAt,
    IReadOnlyList<ReactionDto> Reactions, IReadOnlyList<AttachmentDto> Attachments);

public sealed record MemberDto(Guid Id, string Name, string Kind, string Role, bool Online, string? Subject, DateTimeOffset? MutedUntil);

public sealed record ChannelDto(
    Guid Id, string Kind, string Name, string? Topic, string PostPolicy, bool AllowGuests, int SlowModeSeconds,
    DateTimeOffset LastMessageAt, bool Joined, string? Role, int Unread, IReadOnlyList<AuthorDto>? People);

internal static class ChatDtos
{
    public static AuthorDto Author(CommunityParticipant p) => new(p.Id, p.DisplayName, p.Kind.Lower());

    public static ChannelDto Channel(CommunityChannel c, CommunityMember? member, int unread = 0, IReadOnlyList<AuthorDto>? people = null) =>
        new(c.Id, c.Kind.Lower(), c.Name, c.Topic, c.PostPolicy.Lower(), c.AllowGuests, c.SlowModeSeconds, c.LastMessageAt,
            member is not null, member?.Role.Lower(), unread, people);

    /// <summary>Messages as a reader sees them: author names, reaction counts with their own marked, files.</summary>
    public static async Task<List<MessageDto>> MessagesAsync(CommunityDbContext db, ChatApp app, IReadOnlyList<CommunityMessage> messages,
        Guid? readerId, CancellationToken ct)
    {
        if (messages.Count == 0)
        {
            return [];
        }
        var ids = messages.Select(m => m.Id).ToList();
        var authorIds = messages.Select(m => m.AuthorId).Distinct().ToList();
        var authors = await db.Participants.In(app).AsNoTracking()
            .Where(p => authorIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var reactions = (await db.Reactions.In(app).AsNoTracking()
                .Where(r => ids.Contains(r.MessageId))
                .GroupBy(r => new { r.MessageId, r.Emoji })
                .Select(g => new { g.Key.MessageId, g.Key.Emoji, Count = g.Count(), Mine = g.Any(r => r.ParticipantId == readerId), First = g.Min(r => r.CreatedAt) })
                .ToListAsync(ct))
            .OrderBy(r => r.First)
            .ToLookup(r => r.MessageId, r => new ReactionDto(r.Emoji, r.Count, r.Mine));
        var files = (await db.Attachments.In(app).AsNoTracking()
                .Where(a => a.MessageId != null && ids.Contains(a.MessageId.Value))
                .OrderBy(a => a.CreatedAt)
                .ToListAsync(ct))
            .ToLookup(a => a.MessageId!.Value);

        return messages.Select(m => Message(m,
            authors.TryGetValue(m.AuthorId, out var a) ? a : null,
            reactions[m.Id].ToList(), m.DeletedAt is null ? files[m.Id].Select(f => Attachment(app, f)).ToList() : [])).ToList();
    }

    public static MessageDto Message(CommunityMessage m, CommunityParticipant? author, IReadOnlyList<ReactionDto> reactions, IReadOnlyList<AttachmentDto> files) =>
        new(m.Id, m.ChannelId, m.ParentId,
            author is null ? new AuthorDto(m.AuthorId, "Someone", "user") : Author(author),
            m.DeletedAt is null ? m.Body : null, m.CreatedAt, m.EditedAt, m.DeletedAt is not null, m.ReplyCount, m.LastReplyAt,
            reactions, files);

    /// <summary>Same-origin on the site; the console proxies it under its own path.</summary>
    public static AttachmentDto Attachment(ChatApp app, CommunityAttachment a) =>
        new(a.Id, a.FileName, a.ContentType, a.Size, $"/api/{app.Slug}/chat/files/{a.Id:N}");
}
