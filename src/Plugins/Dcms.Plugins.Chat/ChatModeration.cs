using Dcms.Plugins.Chat.Api;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Abstractions.Platform;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Data.Community;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dcms.Plugins.Chat;

public sealed record ReportDto(
    Guid Id, Guid MessageId, Guid ChannelId, string ChannelName, AuthorDto Reporter, AuthorDto? Author, string? Body,
    string Reason, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt, string? Resolution);

public sealed record BanDto(AuthorDto Person, DateTimeOffset Until, string? Reason);

/// <summary>
/// Moderation (ADR 0038): channel moderators mute and set roles in their channel; the app's
/// moderators (the <c>chat:{app}:chat:moderate</c> site permission) and the team ban people from
/// the whole chat and work through the reports members file.
/// </summary>
public sealed partial class ChatFlow
{
    /// <summary>The console's change hints: <c>plugin:chat:{tag}</c>.</summary>
    public const string ReportsTag = "reports";
    public const string ChannelsTag = "channels";

    /// <summary>A banned person is banned for good, as far as anyone will notice.</summary>
    public static readonly DateTimeOffset Forever = new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task<MemberDto> MuteAsync(Guid channelId, Guid participantId, int minutes, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        if (!Moderates(access) || access.Channel.Kind == CommunityChannelKind.Direct)
        {
            throw new ChatProblem(403, "Only the channel's moderators mute people.");
        }
        var (member, person) = await MemberOfAsync(channelId, participantId, ct);
        if (member.Role != CommunityMemberRole.Member && !caller.IsTeam && !caller.CanModerate)
        {
            throw new ChatProblem(403, "Moderators cannot be muted.");
        }
        member.MutedUntil = minutes <= 0 ? null : DateTimeOffset.UtcNow.AddMinutes(Math.Min(minutes, 60 * 24 * 30));
        await db.SaveChangesAsync(ct);
        var dto = Member(member, person);
        await PushAsync(access.Channel, new { kind = "member.updated", channelId, member = dto }, ct);
        return dto;
    }

    /// <summary>Owners make moderators; the team and the app's moderators make anyone anything.</summary>
    public async Task<MemberDto> SetRoleAsync(Guid channelId, Guid participantId, string? role, CancellationToken ct)
    {
        var access = await ReadableAsync(channelId, ct);
        var wanted = role switch
        {
            "member" => CommunityMemberRole.Member,
            "moderator" => CommunityMemberRole.Moderator,
            "owner" => CommunityMemberRole.Owner,
            _ => throw new ChatProblem(400, "A role is member, moderator or owner."),
        };
        var owner = caller.IsTeam || caller.CanModerate || access.Member?.Role == CommunityMemberRole.Owner;
        if (!owner || access.Channel.Kind == CommunityChannelKind.Direct)
        {
            throw new ChatProblem(403, "Only the channel's owner changes roles.");
        }
        var (member, person) = await MemberOfAsync(channelId, participantId, ct);
        if (person.Kind != CommunityParticipantKind.User && wanted != CommunityMemberRole.Member)
        {
            throw new ChatProblem(400, "Only signed-in people moderate.");
        }
        member.Role = wanted;
        await db.SaveChangesAsync(ct);
        var dto = Member(member, person);
        await PushAsync(access.Channel, new { kind = "member.updated", channelId, member = dto }, ct);
        return dto;
    }

    private async Task<(CommunityMember Member, CommunityParticipant Person)> MemberOfAsync(Guid channelId, Guid participantId, CancellationToken ct)
    {
        var member = await db.Members.In(app).FirstOrDefaultAsync(m => m.ChannelId == channelId && m.ParticipantId == participantId, ct)
                     ?? throw ChatProblem.NotFound("That person is not in the channel.");
        var person = await db.Participants.In(app).AsNoTracking().FirstAsync(p => p.Id == participantId, ct);
        return (member, person);
    }

    private void EnsureAppModerator()
    {
        if (!caller.IsTeam && !caller.CanModerate)
        {
            throw new ChatProblem(caller.Me is null ? 401 : 403, "Only the chat's moderators do this.");
        }
    }

    /// <summary>Bans someone from the whole chat: they read on, but write nothing. Null days is for good.</summary>
    public async Task<BanDto> BanAsync(Guid participantId, int? days, string? reason, CancellationToken ct)
    {
        EnsureAppModerator();
        var person = await db.Participants.In(app).FirstOrDefaultAsync(p => p.Id == participantId, ct)
                     ?? throw ChatProblem.NotFound("That person has not used this chat.");
        if (person.Id == caller.Me?.Id || person.Kind == CommunityParticipantKind.Team)
        {
            throw new ChatProblem(400, "You cannot ban yourself or the team.");
        }
        person.BannedUntil = days is > 0 ? DateTimeOffset.UtcNow.AddDays(Math.Min(days.Value, 3650)) : Forever;
        person.BanReason = reason?.Trim() is { Length: > 0 } r ? r[..Math.Min(r.Length, 500)] : null;
        await db.SaveChangesAsync(ct);
        if (person.Kind == CommunityParticipantKind.User)
        {
            await PushInboxAsync([person.SubjectId], new { kind = "banned", until = person.BannedUntil, reason = person.BanReason }, ct);
        }
        await SignalConsolesAsync(ReportsTag, ct);
        return new BanDto(ChatDtos.Author(person), person.BannedUntil.Value, person.BanReason);
    }

    public async Task UnbanAsync(Guid participantId, CancellationToken ct)
    {
        EnsureAppModerator();
        var person = await db.Participants.In(app).FirstOrDefaultAsync(p => p.Id == participantId, ct) ?? throw ChatProblem.NotFound();
        person.BannedUntil = null;
        person.BanReason = null;
        await db.SaveChangesAsync(ct);
        await SignalConsolesAsync(ReportsTag, ct);
    }

    public async Task<List<BanDto>> BansAsync(CancellationToken ct)
    {
        EnsureAppModerator();
        var now = DateTimeOffset.UtcNow;
        return (await db.Participants.In(app).AsNoTracking()
                .Where(p => p.BannedUntil != null && p.BannedUntil > now)
                .OrderBy(p => p.DisplayName).Take(500).ToListAsync(ct))
            .Select(p => new BanDto(ChatDtos.Author(p), p.BannedUntil!.Value, p.BanReason)).ToList();
    }

    public async Task ReportAsync(Guid messageId, string? reason, CancellationToken ct)
    {
        var (message, access) = await MessageAsync(messageId, ct);
        var me = Me;
        if (message.AuthorId == me.Id)
        {
            throw new ChatProblem(400, "You cannot report your own message.");
        }
        reason = reason?.Trim() ?? "";
        if (reason.Length is 0 or > 500)
        {
            throw new ChatProblem(400, "Say in up to 500 characters what is wrong.");
        }
        ChatLimits.Admit($"report:{me.Id:N}", TimeSpan.FromHours(1), 20, "You have filed many reports; the moderators will get to them.");
        if (await db.Reports.In(app).AnyAsync(r => r.MessageId == message.Id && r.ReporterId == me.Id && r.ResolvedAt == null, ct))
        {
            return;
        }
        var report = new CommunityReport
        {
            Id = Guid.NewGuid(), TenantId = app.TenantId, EnvironmentId = app.EnvironmentId,
            MessageId = message.Id, ChannelId = access.Channel.Id, ReporterId = me.Id, Reason = reason,
        };
        db.Reports.Add(report);
        await db.SaveChangesAsync(ct);
        await PublishAsync(new ChatMessageReported(access.Channel.Id, message.Id, report.Id), ct);
        await NotifyAsync(new NotificationRaise(
            Title: "A chat message was reported",
            Body: "A member reported a message in the chat. Review it under Chat → Moderation.",
            RequiredPermission: ChatPermissions.Read,
            // One bell entry per message, however many people report it.
            DedupeKey: $"chat.report:{message.Id:N}",
            Severity: NotificationSeverity.Warning,
            LinkPath: $"/apps/{app.Slug}/moderation"), ct);
        await SignalConsolesAsync(ReportsTag, ct);
    }

    public async Task<List<ReportDto>> ReportsAsync(bool open, CancellationToken ct)
    {
        EnsureAppModerator();
        var query = db.Reports.In(app).AsNoTracking().Where(r => open ? r.ResolvedAt == null : r.ResolvedAt != null);
        if (!caller.IsTeam)
        {
            // The app's moderators see public channels only; private conversations stay with the team.
            var publicIds = db.Channels.In(app).Where(c => c.Kind == CommunityChannelKind.Public).Select(c => c.Id);
            query = query.Where(r => publicIds.Contains(r.ChannelId));
        }
        var reports = await query
            .OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync(ct);
        var messageIds = reports.Select(r => r.MessageId).Distinct().ToList();
        var messages = await db.Messages.In(app).AsNoTracking().Where(m => messageIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var channelIds = reports.Select(r => r.ChannelId).Distinct().ToList();
        var channels = await db.Channels.In(app).AsNoTracking().Where(c => channelIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var peopleIds = reports.Select(r => r.ReporterId).Concat(messages.Values.Select(m => m.AuthorId)).Distinct().ToList();
        var people = await db.Participants.In(app).AsNoTracking().Where(p => peopleIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        AuthorDto Who(Guid id) => people.TryGetValue(id, out var p) ? ChatDtos.Author(p) : new AuthorDto(id, "Someone", "user");
        return reports.Select(r =>
        {
            var m = messages.GetValueOrDefault(r.MessageId);
            return new ReportDto(r.Id, r.MessageId, r.ChannelId, channels.GetValueOrDefault(r.ChannelId) ?? "", Who(r.ReporterId),
                m is null ? null : Who(m.AuthorId), m?.DeletedAt is null ? m?.Body : null, r.Reason, r.CreatedAt, r.ResolvedAt, r.Resolution);
        }).ToList();
    }

    /// <summary>Settles every open report on the message: dismissed, the message removed, or its author banned (and it removed).</summary>
    public async Task ResolveAsync(Guid reportId, string? resolution, CancellationToken ct)
    {
        EnsureAppModerator();
        if (resolution is not ("dismissed" or "removed" or "banned"))
        {
            throw new ChatProblem(400, "A report is dismissed, removed or banned.");
        }
        var report = await db.Reports.In(app).FirstOrDefaultAsync(r => r.Id == reportId, ct) ?? throw ChatProblem.NotFound();
        // As in ReportsAsync: the app's moderators settle public channels' reports only.
        if (!caller.IsTeam && !await db.Channels.In(app).AnyAsync(c => c.Id == report.ChannelId && c.Kind == CommunityChannelKind.Public, ct))
        {
            throw ChatProblem.NotFound();
        }
        if (resolution != "dismissed")
        {
            var author = await db.Messages.In(app).Where(m => m.Id == report.MessageId).Select(m => (Guid?)m.AuthorId).FirstOrDefaultAsync(ct);
            await DeleteAsync(report.MessageId, ct);
            if (resolution == "banned" && author is { } id)
            {
                await BanAsync(id, null, "Reported: " + report.Reason, ct);
            }
        }
        var now = DateTimeOffset.UtcNow;
        foreach (var open in await db.Reports.In(app).Where(r => r.MessageId == report.MessageId && r.ResolvedAt == null).ToListAsync(ct))
        {
            open.ResolvedAt = now;
            open.Resolution = resolution;
        }
        await db.SaveChangesAsync(ct);
        await SignalConsolesAsync(ReportsTag, ct);
    }

    // ---- the console ---------------------------------------------------------------------------

    private async Task NotifyAsync(NotificationRaise raise, CancellationToken ct)
    {
        try
        {
            var plugin = await services.GetRequiredService<PluginContextFactory>()
                .CreateAsync(app.TenantId, ChatPlugin.PluginId, null, PluginActor.Anonymous, ct);
            await plugin.Contracts.Get<IPluginNotifications>().RaiseAsync(raise, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger<ChatFlow>().LogWarning(ex, "Raising a chat notification failed.");
        }
    }

    /// <summary>The plugin's events, after the store. Best effort, like the push.</summary>
    private async Task PublishAsync(IPluginEvent e, CancellationToken ct)
    {
        try
        {
            var plugin = await services.GetRequiredService<PluginContextFactory>()
                .CreateAsync(app.TenantId, ChatPlugin.PluginId, null, PluginActor.Anonymous, ct);
            await plugin.PublishAsync(e, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger<ChatFlow>().LogWarning(ex, "Publishing a chat event failed (the change is stored).");
        }
    }

    /// <summary>Open consoles refetch. The hint carries no data: it reaches every console of the tenant.</summary>
    public async Task SignalConsolesAsync(string tag, CancellationToken ct)
    {
        try
        {
            var plugin = await services.GetRequiredService<PluginContextFactory>()
                .CreateAsync(app.TenantId, ChatPlugin.PluginId, null, PluginActor.Anonymous, ct);
            await plugin.Contracts.Get<IPluginNotifications>().SignalChangeAsync(new ConsoleChange(tag), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger<ChatFlow>().LogDebug(ex, "Hinting consoles about chat {Tag} failed.", tag);
        }
    }
}
