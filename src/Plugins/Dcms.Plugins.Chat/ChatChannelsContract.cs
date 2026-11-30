using Dcms.Plugins.Chat.Api;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.Shared.Data.Community;
using Dcms.Shared.Data.Rls;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Plugins.Chat;

/// <summary><see cref="IChatChannels"/> over the community schema, in the app's own environment.</summary>
internal sealed class ChatChannelsContract(IPluginContext context, CommunityDbContext db) : IChatChannels
{
    private ChatApp App => context.Instance is { } i
        ? new ChatApp(context.TenantId, i.EnvironmentId, i.InstanceId, i.Slug, ChatSettings.Parse(i.Config))
        : throw new ContractValidationException("Name the chat app.");

    public async Task<ChannelList> ListAsync(ChannelQuery input, CancellationToken ct)
    {
        var app = App;
        using var rls = RlsScope.Environment(app.TenantId, app.EnvironmentId);
        var rows = await db.Channels.In(app).AsNoTracking()
            .Where(c => c.ArchivedAt == null && (input.IncludeDirect || c.Kind != CommunityChannelKind.Direct))
            .OrderByDescending(c => c.LastMessageAt).Take(Math.Clamp(input.Limit, 1, 500))
            .ToListAsync(ct);
        return new ChannelList(rows.Select(c => new ChannelSummary(c.Id, c.Kind.Lower(), c.Name, c.Topic, c.AllowGuests, c.LastMessageAt)).ToList());
    }

    public async Task<ChannelMessages> GetMessagesAsync(ChannelMessagesQuery input, CancellationToken ct)
    {
        var app = App;
        using var rls = RlsScope.Environment(app.TenantId, app.EnvironmentId);
        if (!await db.Channels.In(app).AnyAsync(c => c.Id == input.ChannelId, ct))
        {
            throw new ContractValidationException("No such channel.");
        }
        var page = await db.Messages.In(app).AsNoTracking()
            .Where(m => m.ChannelId == input.ChannelId && m.ParentId == null)
            .OrderByDescending(m => m.CreatedAt).Take(Math.Clamp(input.Limit, 1, 200))
            .ToListAsync(ct);
        page.Reverse();
        var lines = await ChatDtos.MessagesAsync(db, app, page, null, ct);
        return new ChannelMessages(input.ChannelId, lines
            .Select(m => new ChannelLine(m.Id, m.Author.Name, m.Author.Kind, m.Body, m.CreatedAt, m.ParentId, m.ReplyCount)).ToList());
    }
}
