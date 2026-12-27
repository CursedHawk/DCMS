using System.Text.Json;
using Dcms.Plugins.Chat.Api;
using Dcms.Plugins.WebSockets.Api;
using Dcms.Shared.Audit;
using Dcms.Shared.Data.Community;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dcms.Plugins.Chat;

/// <summary>
/// Everything that reads or changes the chat, for both planes: the members' routes on the site
/// and the console's (as the team). Each change is stored, then pushed (ADR 0038): a public
/// channel's events to <c>room/{channelId}</c>, a private channel's and a direct conversation's to
/// each member's <c>inbox/{subjectId}</c>. Delivery is best effort; the store is not.
/// </summary>
public sealed partial class ChatFlow(ChatApp app, ChatCaller caller, CommunityDbContext db, IServiceProvider services)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public ChatApp App => app;
    public ChatCaller Caller => caller;
    public CommunityDbContext Db => db;
    public IServiceProvider Services => services;

    /// <summary>A channel the caller may read, their membership of it, and the mute they are under (which leaving does not end).</summary>
    public sealed record Access(CommunityChannel Channel, CommunityMember? Member, DateTimeOffset? MutedUntil = null);

    private CommunityParticipant Me => caller.Me ?? throw new ChatProblem(401, "Sign in to take part.");

    // ---- reading -------------------------------------------------------------------------------

    public async Task<Access> ReadableAsync(Guid channelId, CancellationToken ct)
    {
        var channel = await db.Channels.In(app).FirstOrDefaultAsync(c => c.Id == channelId && c.ArchivedAt == null, ct)
                      ?? throw ChatProblem.NotFound();
        var row = caller.Me is { } me ? await MemberRowAsync(channelId, me.Id, ct) : null;
        var member = row is { LeftAt: null } ? row : null;
        if (channel.Kind == CommunityChannelKind.Public)
        {
            if (!caller.IsUser && !caller.IsTeam && !(channel.AllowGuests && app.Settings.Guests != GuestAccess.Off))
            {
                throw new ChatProblem(caller.Me is null ? 401 : 403, "Sign in to read this channel.");
            }
        }
        else if (member is null && !caller.IsTeam)
        {
            // A private conversation is not acknowledged to anyone outside it.
            throw ChatProblem.NotFound();
        }
        return new Access(channel, member, row?.MutedUntil);
    }

    /// <summary>Someone's row in a channel, also when they left it muted.</summary>
    private Task<CommunityMember?> MemberRowAsync(Guid channelId, Guid participantId, CancellationToken ct) =>
        db.Members.IgnoreQueryFilters([CommunityDbContext.LeftFilter]).In(app)
            .FirstOrDefaultAsync(m => m.ChannelId == channelId && m.ParticipantId == participantId, ct);

    public bool Moderates(Access access) =>
        caller.IsTeam || caller.CanModerate || access.Member?.Role is CommunityMemberRole.Moderator or CommunityMemberRole.Owner;

    /// <summary>The channels the caller sees: every public one they may read, and those they belong to.</summary>
    public async Task<List<ChannelDto>> ChannelsAsync(CancellationToken ct)
    {
        var meId = caller.Me?.Id;
        var memberships = meId is { } id
            ? await db.Members.In(app).AsNoTracking().Where(m => m.ParticipantId == id).ToDictionaryAsync(m => m.ChannelId, ct)
            : [];
        var mine = memberships.Keys.ToList();
        var guestsOnly = !caller.IsUser && !caller.IsTeam;
        if (guestsOnly && app.Settings.Guests == GuestAccess.Off)
        {
            return [];
        }
        var channels = await db.Channels.In(app).AsNoTracking()
            .Where(c => c.ArchivedAt == null
                        && (caller.IsTeam || (c.Kind == CommunityChannelKind.Public && (!guestsOnly || c.AllowGuests)) || mine.Contains(c.Id)))
            .OrderBy(c => c.Kind).ThenBy(c => c.Name).ThenByDescending(c => c.LastMessageAt)
            .Take(500)
            .ToListAsync(ct);

        var unread = new Dictionary<Guid, int>();
        if (meId is { } me && mine.Count > 0)
        {
            unread = await db.Messages.In(app)
                .Where(x => mine.Contains(x.ChannelId) && x.ParentId == null && x.DeletedAt == null && x.AuthorId != me)
                .Join(db.Members.In(app).Where(m => m.ParticipantId == me), x => x.ChannelId, m => m.ChannelId, (x, m) => new { x.ChannelId, x.CreatedAt, m.LastReadAt })
                .Where(j => j.CreatedAt > j.LastReadAt)
                .GroupBy(j => j.ChannelId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        }

        var directIds = channels.Where(c => c.Kind == CommunityChannelKind.Direct).Select(c => c.Id).ToList();
        var people = directIds.Count == 0
            ? new Dictionary<Guid, List<AuthorDto>>()
            : (await db.Members.In(app).AsNoTracking()
                    .Where(m => directIds.Contains(m.ChannelId) && m.ParticipantId != meId)
                    .Join(db.Participants.In(app), m => m.ParticipantId, p => p.Id, (m, p) => new { m.ChannelId, Person = p })
                    .ToListAsync(ct))
                .GroupBy(x => x.ChannelId)
                .ToDictionary(g => g.Key, g => g.Select(x => ChatDtos.Author(x.Person)).ToList());

        return channels.Select(c => ChatDtos.Channel(c, memberships.GetValueOrDefault(c.Id), unread.GetValueOrDefault(c.Id),
            c.Kind == CommunityChannelKind.Direct ? people.GetValueOrDefault(c.Id) ?? [] : null)).ToList();
    }

    public const int PageSize = 50;

    /// <summary>A channel's latest messages before a point, oldest first; or one thread's replies.</summary>
    public async Task<List<MessageDto>> MessagesAsync(Guid channelId, Guid? parentId, DateTimeOffset? before, int limit, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        limit = Math.Clamp(limit, 1, 100);
        var query = db.Messages.In(app).AsNoTracking().Where(m => m.ChannelId == access.Channel.Id && m.ParentId == parentId);
        if (before is { } b)
        {
            query = query.Where(m => m.CreatedAt < b);
        }
        var page = await query.OrderByDescending(m => m.CreatedAt).Take(limit).ToListAsync(ct);
        page.Reverse();
        return await ChatDtos.MessagesAsync(db, app, page, caller.Me?.Id, ct);
    }

    public async Task<List<MemberDto>> MembersAsync(Guid channelId, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        var rows = await db.Members.In(app).AsNoTracking()
            .Where(m => m.ChannelId == access.Channel.Id)
            .Join(db.Participants.In(app), m => m.ParticipantId, p => p.Id, (m, p) => new { Member = m, Person = p })
            .OrderByDescending(x => x.Member.Role).ThenBy(x => x.Person.DisplayName)
            .Take(1000)
            .ToListAsync(ct);
        return rows.Select(x => Member(x.Member, x.Person)).ToList();
    }

    internal MemberDto Member(CommunityMember m, CommunityParticipant p) =>
        new(p.Id, p.DisplayName, p.Kind.Lower(), m.Role.Lower(),
            app.Settings.Presence && ChatPresence.IsOnline(p.Id),
            // The hub tags typing with the sender's subject; the client maps it back to a name.
            p.Kind == CommunityParticipantKind.User ? p.SubjectId.ToString("N") : null,
            m.MutedUntil > DateTimeOffset.UtcNow ? m.MutedUntil : null);

    /// <summary>People the caller may start a direct conversation with, matching a name.</summary>
    public async Task<List<AuthorDto>> PeopleAsync(string? q, CancellationToken ct)
    {
        var me = DirectCapable();
        var query = db.Participants.In(app).AsNoTracking().Where(p => p.Kind == CommunityParticipantKind.User && p.Id != me.Id);
        if (q?.Trim() is { Length: > 0 } term)
        {
            query = query.Where(p => EF.Functions.ILike(p.DisplayName, Like(term), "\\"));
        }
        if (app.Settings.DirectMessages == DirectAccess.Members)
        {
            var shared = SharedChannelMembers(me.Id);
            query = query.Where(p => shared.Contains(p.Id));
        }
        return (await query.OrderBy(p => p.DisplayName).Take(20).ToListAsync(ct)).Select(ChatDtos.Author).ToList();
    }

    /// <summary>Everyone who has used the chat, for the team adding people to channels and moderating.</summary>
    public async Task<List<AuthorDto>> DirectoryAsync(string? q, CancellationToken ct)
    {
        EnsureAppModerator();
        var query = db.Participants.In(app).AsNoTracking().Where(p => p.Kind != CommunityParticipantKind.Team);
        if (q?.Trim() is { Length: > 0 } term)
        {
            query = query.Where(p => EF.Functions.ILike(p.DisplayName, Like(term), "\\"));
        }
        return (await query.OrderBy(p => p.DisplayName).Take(50).ToListAsync(ct)).Select(ChatDtos.Author).ToList();
    }

    /// <summary>Signed-in people not yet in a channel, for its moderators to add: those they share a channel with, or anyone for the app's moderators.</summary>
    public async Task<List<AuthorDto>> CandidatesAsync(Guid channelId, string? q, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        if (!Moderates(access) || access.Channel.Kind == CommunityChannelKind.Direct)
        {
            throw new ChatProblem(403, "Only the channel's moderators add people.");
        }
        var term = q?.Trim() ?? "";
        if (term.Length < 2)
        {
            return [];
        }
        var inside = db.Members.In(app).Where(m => m.ChannelId == channelId).Select(m => m.ParticipantId);
        var query = db.Participants.In(app).AsNoTracking()
            .Where(p => p.Kind == CommunityParticipantKind.User && !inside.Contains(p.Id) && EF.Functions.ILike(p.DisplayName, Like(term), "\\"));
        if (!caller.IsTeam && !caller.CanModerate)
        {
            // A channel's owner finds only people they already meet: no directory of the whole site.
            var shared = SharedChannelMembers(caller.Me!.Id);
            query = query.Where(p => shared.Contains(p.Id));
        }
        return (await query.OrderBy(p => p.DisplayName).Take(20).ToListAsync(ct)).Select(ChatDtos.Author).ToList();
    }

    /// <summary>A name containing the term, its wildcards escaped.</summary>
    private static string Like(string term) => "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    /// <summary>Participants who share a channel (not a direct conversation) with this one.</summary>
    private IQueryable<Guid> SharedChannelMembers(Guid participantId)
    {
        var channelsOf = db.Members.In(app).Where(m => m.ParticipantId == participantId)
            .Join(db.Channels.In(app).Where(c => c.Kind != CommunityChannelKind.Direct && c.ArchivedAt == null),
                m => m.ChannelId, c => c.Id, (m, c) => c.Id);
        return db.Members.In(app).Where(m => channelsOf.Contains(m.ChannelId)).Select(m => m.ParticipantId);
    }

    private CommunityParticipant DirectCapable()
    {
        if (app.Settings.DirectMessages == DirectAccess.Off)
        {
            throw new ChatProblem(403, "Direct messages are off in this chat.");
        }
        if (!caller.IsUser)
        {
            throw new ChatProblem(caller.Me is null ? 401 : 403, "Sign in to message people directly.");
        }
        NotBanned();
        return Me;
    }

    // ---- writing -------------------------------------------------------------------------------

    private void NotBanned()
    {
        if (caller.Me is { } me && CommunityParticipants.IsBanned(me))
        {
            throw new ChatProblem(403, "You are banned from this chat.");
        }
    }

    /// <summary>Whether the caller may write here at all; posting also checks the channel's post policy.</summary>
    public void EnsureCanWrite(Access access, bool posting)
    {
        if (caller.Me is null)
        {
            throw new ChatProblem(401, app.Settings.Guests == GuestAccess.Post && access.Channel.AllowGuests
                ? "Pick a name to join the conversation."
                : "Sign in to write.");
        }
        NotBanned();
        if (caller.IsGuest && (app.Settings.Guests != GuestAccess.Post || !access.Channel.AllowGuests
                               || access.Channel.Kind != CommunityChannelKind.Public))
        {
            throw new ChatProblem(403, "Guests cannot write here. Sign in to take part.");
        }
        if (access.MutedUntil is { } muted && muted > DateTimeOffset.UtcNow && !caller.IsTeam)
        {
            throw new ChatProblem(403, $"You are muted in this channel until {muted:u}.");
        }
        if (posting && access.Channel.PostPolicy == CommunityPostPolicy.Moderators && !Moderates(access))
        {
            throw new ChatProblem(403, "Only moderators post in this channel.");
        }
    }

    private string CheckBody(string? body, bool allowEmpty)
    {
        body = body?.Trim() ?? "";
        if (body.Length == 0 && !allowEmpty)
        {
            throw new ChatProblem(400, "Write something first.");
        }
        if (body.Length > CommunityDbContext.MaxMessage)
        {
            throw new ChatProblem(400, $"A message has at most {CommunityDbContext.MaxMessage} characters.");
        }
        if (app.Settings.BlockedWordIn(body) is not null)
        {
            throw new ChatProblem(400, "Your message contains a word this chat does not allow.");
        }
        return body;
    }

    public async Task<MessageDto> PostAsync(Guid channelId, string? body, Guid? parentId, IReadOnlyList<Guid>? attachmentIds, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        EnsureCanWrite(access, posting: true);
        var me = Me;
        var files = attachmentIds is { Count: > 0 } ? await ChatFiles.ClaimAsync(this, access.Channel.Id, attachmentIds, ct) : [];
        body = CheckBody(body, allowEmpty: files.Count > 0);
        if (!caller.IsTeam)
        {
            ChatLimits.Admit($"post:{me.Id:N}", TimeSpan.FromMinutes(1), 30, "You're sending messages too quickly. Please wait a moment.");
        }
        var now = DateTimeOffset.UtcNow;
        if (access.Channel.SlowModeSeconds > 0 && !Moderates(access))
        {
            var last = await db.Messages.In(app)
                .Where(m => m.ChannelId == access.Channel.Id && m.AuthorId == me.Id)
                .MaxAsync(m => (DateTimeOffset?)m.CreatedAt, ct);
            if (last is { } at && at.AddSeconds(access.Channel.SlowModeSeconds) > now)
            {
                var wait = (int)Math.Ceiling((at.AddSeconds(access.Channel.SlowModeSeconds) - now).TotalSeconds);
                throw new ChatProblem(429, $"Slow mode is on: you can write again in {wait} s.");
            }
        }

        CommunityMessage? parent = null;
        if (parentId is { } pid)
        {
            if (!app.Settings.Threads)
            {
                throw new ChatProblem(400, "Threads are off in this chat.");
            }
            parent = await db.Messages.In(app).FirstOrDefaultAsync(m => m.Id == pid && m.ChannelId == access.Channel.Id
                                                                        && m.ParentId == null && m.DeletedAt == null, ct)
                     ?? throw ChatProblem.NotFound("That message is gone.");
        }

        // Writing in a public channel joins it; the team writes without joining.
        var joined = access.Member is null && !caller.IsTeam ? await JoinedAsync(access.Channel, me, ct) : null;
        if ((joined ?? access.Member) is { } mine)
        {
            mine.LastReadAt = now;
        }

        var message = new CommunityMessage
        {
            Id = Guid.NewGuid(),
            TenantId = app.TenantId,
            EnvironmentId = app.EnvironmentId,
            ChannelId = access.Channel.Id,
            AuthorId = me.Id,
            Body = body,
            ParentId = parent?.Id,
            CreatedAt = now,
        };
        db.Messages.Add(message);
        foreach (var file in files)
        {
            file.MessageId = message.Id;
        }
        if (parent is null)
        {
            access.Channel.LastMessageAt = now;
        }
        // Added in the database, not to the number read above: two replies at once would count as one.
        await using var thread = parent is null ? null : await db.Database.BeginTransactionAsync(ct);
        if (parent is not null)
        {
            using var _ = services.GetRequiredService<AuditScope>().SuppressBulkCapture();
            await db.Messages.In(app).Where(m => m.Id == parent.Id).ExecuteUpdateAsync(
                u => u.SetProperty(m => m.ReplyCount, m => m.ReplyCount + 1).SetProperty(m => m.LastReplyAt, now), ct);
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (joined is not null && ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Two first messages at once: the other one joined them.
            db.Entry(joined).State = EntityState.Detached;
            joined = null;
            await db.SaveChangesAsync(ct);
        }
        if (thread is not null)
        {
            await thread.CommitAsync(ct);
        }

        var dto = ChatDtos.Message(message, me, [], files.Select(f => ChatDtos.Attachment(app, f)).ToList());
        if (joined is not null)
        {
            await PushAsync(access.Channel, new { kind = "member.joined", channelId = access.Channel.Id, member = Member(joined, me) }, ct);
        }
        await PushAsync(access.Channel, new { kind = "message", channelId = access.Channel.Id, message = dto }, ct);
        await PublishAsync(new ChatMessagePosted(access.Channel.Id, message.Id, me.Id, me.Kind.Lower(), message.ParentId), ct);
        return dto;
    }

    private async Task<(CommunityMessage Message, Access Access)> MessageAsync(Guid messageId, CancellationToken ct)
    {
        var message = await db.Messages.In(app).FirstOrDefaultAsync(m => m.Id == messageId, ct) ?? throw ChatProblem.NotFound();
        var access = await ReadableAsync(message.ChannelId, ct);
        return (message, access);
    }

    public async Task<MessageDto> EditAsync(Guid messageId, string? body, CancellationToken ct)
    {
        var (message, access) = await MessageAsync(messageId, ct);
        EnsureCanWrite(access, posting: false);
        if (message.AuthorId != Me.Id)
        {
            throw new ChatProblem(403, "You can only edit your own messages.");
        }
        if (message.DeletedAt is not null)
        {
            throw ChatProblem.NotFound("That message is gone.");
        }
        var hasFiles = await db.Attachments.In(app).AnyAsync(a => a.MessageId == message.Id, ct);
        message.Body = CheckBody(body, allowEmpty: hasFiles);
        message.EditedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        var dto = (await ChatDtos.MessagesAsync(db, app, [message], Me.Id, ct))[0];
        await PushAsync(access.Channel, new { kind = "message.updated", channelId = access.Channel.Id, message = dto }, ct);
        return dto;
    }

    /// <summary>By its author or a moderator. The row stays so a thread keeps its start; the text and files go.</summary>
    public async Task DeleteAsync(Guid messageId, CancellationToken ct)
    {
        var (message, access) = await MessageAsync(messageId, ct);
        if (caller.Me is null || (message.AuthorId != caller.Me.Id && !Moderates(access)))
        {
            throw new ChatProblem(403, "You can only remove your own messages.");
        }
        if (message.DeletedAt is not null)
        {
            return;
        }
        message.Body = "";
        message.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await ChatFiles.DiscardAsync(this, message.Id, ct);
        await PushAsync(access.Channel, new { kind = "message.deleted", channelId = access.Channel.Id, messageId = message.Id, parentId = message.ParentId }, ct);
    }

    public const int MaxEmojiPerMessage = 20;

    public async Task ReactAsync(Guid messageId, string? emoji, bool on, CancellationToken ct)
    {
        if (!app.Settings.Reactions)
        {
            throw new ChatProblem(400, "Reactions are off in this chat.");
        }
        emoji = emoji?.Trim() ?? "";
        if (!IsEmoji(emoji))
        {
            throw new ChatProblem(400, "React with an emoji.");
        }
        var (message, access) = await MessageAsync(messageId, ct);
        EnsureCanWrite(access, posting: false);
        if (message.DeletedAt is not null)
        {
            throw ChatProblem.NotFound("That message is gone.");
        }
        var me = Me;
        ChatLimits.Admit($"react:{me.Id:N}", TimeSpan.FromMinutes(1), 120, "Slow down a little.");
        if (on)
        {
            var existing = await db.Reactions.In(app).Where(r => r.MessageId == message.Id).Select(r => new { r.Emoji, r.ParticipantId }).ToListAsync(ct);
            if (existing.Any(r => r.Emoji == emoji && r.ParticipantId == me.Id))
            {
                return;
            }
            if (existing.All(r => r.Emoji != emoji) && existing.Select(r => r.Emoji).Distinct().Count() >= MaxEmojiPerMessage)
            {
                throw new ChatProblem(400, $"A message takes at most {MaxEmojiPerMessage} different reactions.");
            }
            var reaction = new CommunityReaction
            {
                Id = Guid.NewGuid(), TenantId = app.TenantId, EnvironmentId = app.EnvironmentId,
                MessageId = message.Id, ChannelId = message.ChannelId, ParticipantId = me.Id, Emoji = emoji,
            };
            db.Reactions.Add(reaction);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // The same reaction twice at once: the unique index kept one.
                db.Entry(reaction).State = EntityState.Detached;
                return;
            }
        }
        else
        {
            var mine = await db.Reactions.In(app).FirstOrDefaultAsync(r => r.MessageId == message.Id && r.ParticipantId == me.Id && r.Emoji == emoji, ct);
            if (mine is null)
            {
                return;
            }
            db.Reactions.Remove(mine);
            await db.SaveChangesAsync(ct);
        }
        await PushAsync(access.Channel, new { kind = "reaction", channelId = access.Channel.Id, messageId = message.Id, emoji, participantId = me.Id, on }, ct);
    }

    /// <summary>One emoji, possibly with modifiers and joiners: no letters, digits alone, spaces or control characters.</summary>
    public static bool IsEmoji(string text) =>
        text.Length is > 0 and <= 32
        && !text.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || (ch < 128 && char.IsLetter(ch)))
        && text.Any(ch => ch >= 128);

    public async Task MarkReadAsync(Guid channelId, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        if (access.Member is { } member)
        {
            member.LastReadAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }
    }

    public void Heartbeat()
    {
        if (app.Settings.Presence && caller.Me is { } me)
        {
            ChatPresence.Beat(me.Id);
        }
    }

    // ---- channels and members ------------------------------------------------------------------

    /// <summary>Adds someone, or brings back the row they left behind, its mute with it.</summary>
    private async Task<CommunityMember> JoinedAsync(CommunityChannel channel, CommunityParticipant who, CancellationToken ct)
    {
        if (await MemberRowAsync(channel.Id, who.Id, ct) is not { } row)
        {
            return AddMember(channel, who, CommunityMemberRole.Member);
        }
        row.LeftAt = null;
        row.JoinedAt = row.LastReadAt = DateTimeOffset.UtcNow;
        return row;
    }

    private CommunityMember AddMember(CommunityChannel channel, CommunityParticipant who, CommunityMemberRole role)
    {
        var member = new CommunityMember
        {
            Id = Guid.NewGuid(), TenantId = app.TenantId, EnvironmentId = app.EnvironmentId,
            ChannelId = channel.Id, ParticipantId = who.Id, Role = role,
        };
        db.Members.Add(member);
        return member;
    }

    public async Task<ChannelDto> JoinAsync(Guid channelId, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        EnsureCanWrite(access, posting: false);
        if (access.Member is { } already)
        {
            return ChatDtos.Channel(access.Channel, already);
        }
        if (caller.IsTeam)
        {
            throw new ChatProblem(400, "The team takes part without joining.");
        }
        var member = await JoinedAsync(access.Channel, Me, ct);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Joined twice at once.
            db.Entry(member).State = EntityState.Detached;
            return ChatDtos.Channel(access.Channel, member);
        }
        await PushAsync(access.Channel, new { kind = "member.joined", channelId, member = Member(member, Me) }, ct);
        return ChatDtos.Channel(access.Channel, member);
    }

    /// <summary>Removes a member: the caller themselves (leaving), or someone else as a moderator.</summary>
    public async Task RemoveMemberAsync(Guid channelId, Guid participantId, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        var self = caller.Me?.Id == participantId;
        if (!self)
        {
            if (!Moderates(access) || access.Channel.Kind == CommunityChannelKind.Direct)
            {
                throw new ChatProblem(403, "Only the channel's moderators remove people.");
            }
        }
        var member = await db.Members.In(app).FirstOrDefaultAsync(m => m.ChannelId == channelId && m.ParticipantId == participantId, ct);
        if (member is null)
        {
            return;
        }
        if (!self && member.Role == CommunityMemberRole.Owner && !caller.IsTeam && !caller.CanModerate)
        {
            throw new ChatProblem(403, "The channel's owner cannot be removed.");
        }
        var person = await db.Participants.In(app).AsNoTracking().FirstAsync(p => p.Id == participantId, ct);
        if (member.MutedUntil > DateTimeOffset.UtcNow)
        {
            // Deleting the row would end the mute: they could leave, write again and be heard.
            (member.LeftAt, member.Role) = (DateTimeOffset.UtcNow, CommunityMemberRole.Member);
        }
        else
        {
            db.Members.Remove(member);
        }
        await db.SaveChangesAsync(ct);
        var subjects = person.Kind == CommunityParticipantKind.User ? new[] { person.SubjectId } : [];
        await PushAsync(access.Channel, new { kind = "member.left", channelId, participantId }, ct, alsoTo: subjects);
        await PushInboxAsync(subjects, new { kind = "channel.removed", channelId }, ct);
    }

    /// <summary>Adds someone to a channel: an invitation to a private one, or a moderator's add to a public one.</summary>
    public async Task<MemberDto> AddMemberAsync(Guid channelId, Guid participantId, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        if (!Moderates(access))
        {
            throw new ChatProblem(403, "Only the channel's moderators add people.");
        }
        if (access.Channel.Kind == CommunityChannelKind.Direct)
        {
            throw new ChatProblem(400, "Start a new direct conversation to include someone else.");
        }
        var person = await db.Participants.In(app).AsNoTracking().FirstOrDefaultAsync(p => p.Id == participantId, ct)
                     ?? throw ChatProblem.NotFound("That person has not used this chat yet.");
        if (person.Kind != CommunityParticipantKind.User && access.Channel.Kind != CommunityChannelKind.Public)
        {
            throw new ChatProblem(400, "Only signed-in people join private channels.");
        }
        var existing = await db.Members.In(app).FirstOrDefaultAsync(m => m.ChannelId == channelId && m.ParticipantId == participantId, ct);
        if (existing is not null)
        {
            return Member(existing, person);
        }
        var member = await JoinedAsync(access.Channel, person, ct);
        await db.SaveChangesAsync(ct);
        var dto = Member(member, person);
        await PushAsync(access.Channel, new { kind = "member.joined", channelId, member = dto }, ct);
        if (person.Kind == CommunityParticipantKind.User)
        {
            await PushInboxAsync([person.SubjectId], new { kind = "channel.added", channel = ChatDtos.Channel(access.Channel, member) }, ct);
        }
        return dto;
    }

    public sealed record ChannelInput(string? Name, string? Topic, string? Kind, bool? AllowGuests, string? PostPolicy, int? SlowModeSeconds);

    public const int MaxSlowModeSeconds = 3600;

    public async Task<ChannelDto> CreateChannelAsync(ChannelInput input, CancellationToken ct)
    {
        if (!caller.IsTeam && !caller.CanCreateChannels && !caller.CanModerate)
        {
            throw new ChatProblem(caller.Me is null ? 401 : 403, "You may not create channels in this chat.");
        }
        NotBanned();
        var me = Me;
        if (!caller.IsTeam)
        {
            ChatLimits.Admit($"channel:{me.Id:N}", TimeSpan.FromHours(1), 10, "You have created many channels; try again later.");
        }
        var kind = input.Kind switch
        {
            null or "public" => CommunityChannelKind.Public,
            "private" => CommunityChannelKind.Private,
            _ => throw new ChatProblem(400, "A channel is public or private."),
        };
        var channel = new CommunityChannel
        {
            Id = Guid.NewGuid(), TenantId = app.TenantId, EnvironmentId = app.EnvironmentId,
            Kind = kind, CreatedById = me.Id,
        };
        await ApplyAsync(channel, input with { Name = input.Name ?? "" }, ct);
        db.Channels.Add(channel);
        // The team runs a channel from the console without being in it.
        var member = caller.IsTeam ? null : AddMember(channel, me, CommunityMemberRole.Owner);
        await db.SaveChangesAsync(ct);
        await SignalConsolesAsync(ChannelsTag, ct);
        return ChatDtos.Channel(channel, member);
    }

    /// <summary>A channel's name, topic and rules, by its moderators.</summary>
    public async Task<ChannelDto> UpdateChannelAsync(Guid channelId, ChannelInput input, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        if (!Moderates(access) || access.Channel.Kind == CommunityChannelKind.Direct)
        {
            throw new ChatProblem(403, "Only the channel's moderators change it.");
        }
        await ApplyAsync(access.Channel, input, ct);
        await db.SaveChangesAsync(ct);
        var dto = ChatDtos.Channel(access.Channel, access.Member);
        await PushAsync(access.Channel, new { kind = "channel.updated", channel = dto with { Joined = false, Role = null } }, ct);
        return dto;
    }

    public async Task ArchiveChannelAsync(Guid channelId, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        if (!Moderates(access) || access.Channel.Kind == CommunityChannelKind.Direct)
        {
            throw new ChatProblem(403, "Only the channel's moderators archive it.");
        }
        access.Channel.ArchivedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await PushAsync(access.Channel, new { kind = "channel.removed", channelId }, ct);
    }

    private async Task ApplyAsync(CommunityChannel channel, ChannelInput input, CancellationToken ct)
    {
        if (input.Name is not null)
        {
            var name = string.Join(' ', input.Name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (name.Length is < 2 or > 80 || name.Any(char.IsControl))
            {
                throw new ChatProblem(400, "A channel's name has 2 to 80 characters.");
            }
            var lower = name.ToLowerInvariant();
            if (await db.Channels.In(app).AnyAsync(c => c.Id != channel.Id && c.Kind != CommunityChannelKind.Direct
                                                        && c.ArchivedAt == null && c.Name.ToLower() == lower, ct))
            {
                throw new ChatProblem(409, "A channel with that name already exists.");
            }
            channel.Name = name;
        }
        if (input.Topic is not null)
        {
            var topic = input.Topic.Trim();
            if (topic.Length > 500)
            {
                throw new ChatProblem(400, "A topic has at most 500 characters.");
            }
            channel.Topic = topic.Length == 0 ? null : topic;
        }
        if (input.AllowGuests is { } guests)
        {
            channel.AllowGuests = guests && channel.Kind == CommunityChannelKind.Public;
        }
        if (input.PostPolicy is { } policy)
        {
            channel.PostPolicy = policy switch
            {
                "everyone" => CommunityPostPolicy.Everyone,
                "moderators" => CommunityPostPolicy.Moderators,
                _ => throw new ChatProblem(400, "Who posts is everyone or moderators."),
            };
        }
        if (input.SlowModeSeconds is { } slow)
        {
            channel.SlowModeSeconds = Math.Clamp(slow, 0, MaxSlowModeSeconds);
        }
    }

    /// <summary>The one conversation of the caller and these people, opened or reopened.</summary>
    public async Task<ChannelDto> StartDirectAsync(IReadOnlyList<Guid>? participantIds, CancellationToken ct)
    {
        var me = DirectCapable();
        var ids = (participantIds ?? []).Distinct().Where(id => id != me.Id).ToList();
        if (ids.Count is 0 or >= CommunityDirectKey.MaxMembers)
        {
            throw new ChatProblem(400, $"Pick 1 to {CommunityDirectKey.MaxMembers - 1} people.");
        }
        ChatLimits.Admit($"direct:{me.Id:N}", TimeSpan.FromHours(1), 60, "You have started many conversations; try again later.");
        var people = await db.Participants.In(app).AsNoTracking()
            .Where(p => ids.Contains(p.Id) && p.Kind == CommunityParticipantKind.User).ToListAsync(ct);
        if (people.Count != ids.Count)
        {
            throw ChatProblem.NotFound("Someone you picked is not in this chat.");
        }
        if (app.Settings.DirectMessages == DirectAccess.Members)
        {
            var shared = SharedChannelMembers(me.Id);
            var reachable = await db.Participants.In(app).Where(p => ids.Contains(p.Id) && shared.Contains(p.Id)).CountAsync(ct);
            if (reachable != ids.Count)
            {
                throw new ChatProblem(403, "You can message only people you share a channel with.");
            }
        }

        var key = CommunityDirectKey.Of([.. ids, me.Id]);
        var channel = await db.Channels.In(app).FirstOrDefaultAsync(c => c.DirectKey == key, ct);
        if (channel is null)
        {
            channel = new CommunityChannel
            {
                Id = Guid.NewGuid(), TenantId = app.TenantId, EnvironmentId = app.EnvironmentId,
                Kind = CommunityChannelKind.Direct, DirectKey = key, CreatedById = me.Id,
            };
            db.Channels.Add(channel);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // The same people opened it at once: the unique key kept the other one.
                db.Entry(channel).State = EntityState.Detached;
                channel = await db.Channels.In(app).FirstAsync(c => c.DirectKey == key, ct);
            }
        }
        channel.ArchivedAt = null;

        var everyone = people.Append(me).ToList();
        var present = await db.Members.In(app).Where(m => m.ChannelId == channel.Id).ToListAsync(ct);
        var added = everyone.Where(p => present.All(m => m.ParticipantId != p.Id))
            .Select(p => AddMember(channel, p, CommunityMemberRole.Member)).ToList();
        await db.SaveChangesAsync(ct);

        var mine = present.Concat(added).First(m => m.ParticipantId == me.Id);
        if (added.Count > 0)
        {
            // Each member's copy is named after the others.
            foreach (var person in everyone.Where(p => added.Any(m => m.ParticipantId == p.Id)))
            {
                var others = everyone.Where(p => p.Id != person.Id).Select(ChatDtos.Author).ToList();
                await PushInboxAsync([person.SubjectId], new { kind = "channel.added", channel = ChatDtos.Channel(channel, mine, 0, others) with { Joined = true } }, ct);
            }
        }
        return ChatDtos.Channel(channel, mine, 0, people.Select(ChatDtos.Author).ToList());
    }

    // ---- delivery ------------------------------------------------------------------------------

    /// <summary>To whoever hears the channel: its room when public, else each member's inbox; and a hint to open consoles.</summary>
    public async Task PushAsync(CommunityChannel channel, object payload, CancellationToken ct, IReadOnlyCollection<Guid>? alsoTo = null)
    {
        await SignalConsolesAsync(ChannelsTag, ct);
        try
        {
            var push = services.GetRequiredService<IWebSocketPush>();
            var json = JsonSerializer.SerializeToElement(payload, Web);
            if (channel.Kind == CommunityChannelKind.Public)
            {
                await push.SendAsync(ChatPlugin.PluginId, app.TenantId, app.EnvironmentId, app.Slug,
                    new ChannelMessage(ChatRealtime.Room, json, channel.Id.ToString("N")), ct);
                return;
            }
            var subjects = await db.Members.In(app).AsNoTracking()
                .Where(m => m.ChannelId == channel.Id)
                .Join(db.Participants.In(app).Where(p => p.Kind == CommunityParticipantKind.User), m => m.ParticipantId, p => p.Id, (m, p) => p.SubjectId)
                .ToListAsync(ct);
            await SendInboxAsync(push, subjects.Concat(alsoTo ?? []).Distinct().ToList(), json, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(ex, channel.Id);
        }
    }

    public async Task PushInboxAsync(IReadOnlyCollection<Guid> subjects, object payload, CancellationToken ct)
    {
        try
        {
            await SendInboxAsync(services.GetRequiredService<IWebSocketPush>(), subjects, JsonSerializer.SerializeToElement(payload, Web), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(ex, null);
        }
    }

    private Task SendInboxAsync(IWebSocketPush push, IReadOnlyCollection<Guid> subjects, JsonElement json, CancellationToken ct) =>
        subjects.Count == 0
            ? Task.CompletedTask
            : push.SendManyAsync(ChatPlugin.PluginId, app.TenantId, app.EnvironmentId, app.Slug, ChatRealtime.Inbox,
                subjects.Select(s => s.ToString("N")).ToList(), json, ct);

    private void Log(Exception ex, Guid? channelId) =>
        services.GetRequiredService<ILoggerFactory>().CreateLogger<ChatFlow>()
            .LogWarning(ex, "Pushing a chat event for channel {ChannelId} failed (the change is stored).", channelId);
}
