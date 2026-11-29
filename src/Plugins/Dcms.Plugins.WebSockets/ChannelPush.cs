using System.Text.Json;
using Dcms.Plugins.WebSockets.Api;
using Dcms.PluginSdk.Abstractions.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace Dcms.Plugins.WebSockets;

/// <summary>
/// <see cref="IWebSocketPush"/>: a plugin's sends to its own channel set (ADR 0037), on the same
/// groups and backplane as <see cref="ChannelSender"/>, checked against the set's schemas.
/// </summary>
public sealed class ChannelPush(IEnumerable<WebSocketChannelSet> sets, IHubContext<WebSocketsHub> hub) : IWebSocketPush
{
    public Task SendAsync(string pluginId, Guid tenantId, Guid environmentId, string instanceSlug, ChannelMessage message, CancellationToken ct)
    {
        var channel = Checked(pluginId, message.Channel, message.Payload);
        if (Channels.CheckKey(channel, message.Key) is { } keyProblem)
        {
            throw new ContractValidationException(keyProblem);
        }
        var group = ChannelGroups.Channel(tenantId, environmentId, instanceSlug, channel.Name, message.Key);
        return hub.Clients.Group(group).SendAsync(WebSocketsHub.MessageMethod, channel.Name, message.Key, message.Payload, null, ct);
    }

    public Task SendManyAsync(string pluginId, Guid tenantId, Guid environmentId, string instanceSlug, string channelName,
        IReadOnlyCollection<string> keys, JsonElement payload, CancellationToken ct)
    {
        var channel = Checked(pluginId, channelName, payload);
        var groups = new List<string>(keys.Count);
        foreach (var key in keys)
        {
            if (Channels.CheckKey(channel, key) is { } keyProblem)
            {
                throw new ContractValidationException(keyProblem);
            }
            groups.Add(ChannelGroups.Channel(tenantId, environmentId, instanceSlug, channel.Name, key));
        }
        return groups.Count == 0
            ? Task.CompletedTask
            : hub.Clients.Groups(groups).SendAsync(WebSocketsHub.MessageMethod, channel.Name, null, payload, null, ct);
    }

    private ChannelDefinition Checked(string pluginId, string channelName, JsonElement payload)
    {
        var channel = sets.FirstOrDefault(s => s.PluginId == pluginId)?.Channels.FirstOrDefault(c => c.Name == channelName)
            ?? throw new ContractValidationException($"Plugin '{pluginId}' declares no channel '{channelName}'.");
        if (Channels.CheckPayload(channel, payload) is { } problems)
        {
            throw new ContractValidationException($"The payload does not match channel '{channel.Name}': " + string.Join("; ", problems));
        }
        return channel;
    }
}
