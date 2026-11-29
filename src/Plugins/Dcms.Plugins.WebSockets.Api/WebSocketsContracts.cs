using System.Text.Json;
using System.Text.RegularExpressions;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;

namespace Dcms.Plugins.WebSockets.Api;

/// <summary>The WebSockets plugin's permissions, held per instance (<c>plugin:websockets:{slug}:{action}</c>).</summary>
public static class WebSocketsPermissions
{
    /// <summary>Send to a channel or to one user's connections (functions vouch for it through <c>uses</c>).</summary>
    public const string Send = "plugin:websockets:send";

    /// <summary>Run on what browsers publish: the <c>on.websocket</c> function trigger.</summary>
    public const string Read = "plugin:websockets:read";

    /// <summary>Add, change and remove channels.</summary>
    public const string Manage = "plugin:websockets:manage";
}

/// <summary>Who may subscribe to a channel from a browser.</summary>
public static class SubscribeAccess
{
    /// <summary>Anyone, signed in or not.</summary>
    public const string Public = "public";

    /// <summary>A signed-in site user (User Authentication) or visitor (Visitor Authentication).</summary>
    public const string SignedIn = "signedIn";

    /// <summary>
    /// A signed-in site user granted the channel's <c>subscribe</c> site permission
    /// (<c>websockets:{instance}:channel:{name}:subscribe</c>) through a role.
    /// </summary>
    public const string Permission = "permission";

    /// <summary>A keyed channel whose key is the caller's own id: one private stream per user.</summary>
    public const string Self = "self";

    /// <summary>
    /// The declaring plugin decides, through its set's <see cref="WebSocketChannelSet.Authorize"/>.
    /// A plugin's own channel set only: a tenant's channel config cannot name it.
    /// </summary>
    public const string Plugin = "plugin";

    public static readonly string[] All = [Public, SignedIn, Permission, Self];
}

/// <summary>Who may publish to a channel from a browser. Functions and plugins always may.</summary>
public static class PublishAccess
{
    /// <summary>Only the server (functions, plugins) sends.</summary>
    public const string None = "none";

    /// <summary>Whoever may subscribe may also publish.</summary>
    public const string Subscribers = "subscribers";

    /// <summary>
    /// A signed-in site user granted the channel's <c>publish</c> site permission
    /// (<c>websockets:{instance}:channel:{name}:publish</c>) through a role.
    /// </summary>
    public const string Permission = "permission";

    /// <summary>The declaring plugin decides, as for <see cref="SubscribeAccess.Plugin"/>.</summary>
    public const string Plugin = "plugin";

    public static readonly string[] All = [None, Subscribers, Permission];
}

/// <summary>
/// One channel of a WebSockets instance, as its config declares it.
/// </summary>
/// <param name="Name">URL-safe name; a keyed channel is subscribed to as <c>name/key</c>.</param>
/// <param name="Description">What the channel carries; shown in the generated clients' docs.</param>
/// <param name="Keyed">Whether the channel is split by a key (a chat room, an order id).</param>
/// <param name="Subscribe">Who may subscribe: one of <see cref="SubscribeAccess"/>.</param>
/// <param name="Publish">Who may publish from a browser: one of <see cref="PublishAccess"/>.</param>
/// <param name="RaiseEvent">Whether a browser publish is also raised as <see cref="WebSocketMessageReceived"/>.</param>
/// <param name="Schema">JSON Schema of the payload (the restricted subset); any JSON when absent.</param>
public sealed record ChannelDefinition(
    string Name,
    string? Description = null,
    bool Keyed = false,
    string Subscribe = SubscribeAccess.Public,
    string Publish = PublishAccess.None,
    bool RaiseEvent = false,
    JsonElement? Schema = null);

/// <summary>Reads an instance's channels from its config: what the plugin serves and what the Functions SDK types.</summary>
public static partial class ChannelConfig
{
    /// <summary>A channel name, as the config schema allows it.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    public static partial Regex NamePattern();

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The config's channels in order; a repeated name keeps its first definition.</summary>
    public static IReadOnlyList<ChannelDefinition> Read(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object
            || !config.TryGetProperty("channels", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var channels = new List<ChannelDefinition>();
        foreach (var item in list.EnumerateArray())
        {
            var channel = item.ValueKind == JsonValueKind.Object ? item.Deserialize<ChannelDefinition>(Web) : null;
            if (channel is not null && NamePattern().IsMatch(channel.Name) && seen.Add(channel.Name))
            {
                channels.Add(channel);
            }
        }
        return channels;
    }
}

/// <summary>Send a payload to every subscriber of a channel.</summary>
/// <param name="Channel">The channel's name.</param>
/// <param name="Payload">The message; validated against the channel's schema.</param>
/// <param name="Key">The key, for a keyed channel; must be absent otherwise.</param>
public sealed record ChannelMessage(string Channel, JsonElement Payload, string? Key = null);

/// <summary>Send a payload to every connection of one site identity, labelled with a channel.</summary>
/// <param name="To">The site user's or visitor's id.</param>
/// <param name="Channel">The channel it is delivered as (its schema applies; the identity need not subscribe).</param>
/// <param name="Payload">The message; validated against the channel's schema.</param>
public sealed record DirectMessage(Guid To, string Channel, JsonElement Payload);

/// <summary>
/// A browser published on a channel that raises events. Carries the payload, which the channel's
/// schema already validated; the sender is absent for an anonymous connection. The message id is
/// what makes a redelivered event the same event to its handlers.
/// </summary>
[ContractEvent("websockets.message.received")]
public sealed record WebSocketMessageReceived(
    Guid MessageId, Guid InstanceId, string Instance, string Channel, string? Key, JsonElement Payload, Guid? Sender) : IPluginEvent;

/// <summary>
/// Realtime delivery to a site's browsers. Nothing is stored: a message reaches the connections
/// that are open when it is sent.
/// </summary>
[DcmsContract("websockets.channels", 1,
    Description = "Send realtime messages to a site's browsers over a WebSockets instance's channels.",
    Events = [typeof(WebSocketMessageReceived)])]
public interface IWebSocketChannels
{
    // Safe, not Dangerous: delivery is ephemeral — nothing is stored or changed to undo.
    [Operation(OpRisk.Safe, Permission = WebSocketsPermissions.Send, Expose = OpExposure.Admin,
        Description = "Send a message to every subscriber of a channel (of one key, for a keyed channel).")]
    Task SendAsync(ChannelMessage input, CancellationToken ct);

    [Operation(OpRisk.Safe, Permission = WebSocketsPermissions.Send, Expose = OpExposure.Admin,
        Description = "Send a message to every open connection of one signed-in site user or visitor.")]
    Task SendToUserAsync(DirectMessage input, CancellationToken ct);
}

/// <summary>No input.</summary>
public sealed record ChannelListQuery;

/// <summary>A channel by name.</summary>
public sealed record ChannelRef(string Name);

/// <summary>The instance's channels.</summary>
public sealed record ChannelList(IReadOnlyList<ChannelDefinition> Channels);

/// <summary>
/// Editing a WebSockets instance's channels, for the assistant. A contract of its own, not more of
/// <see cref="IWebSocketChannels"/>: functions that send vouch for that contract's permissions, and
/// sending must not start to need — or grant — editing channels.
/// </summary>
[DcmsContract("websockets.channel-admin", 1, Description = "List, add, change and remove a WebSockets instance's channels.")]
public interface IWebSocketChannelAdmin
{
    [Operation(OpRisk.Read, Permission = WebSocketsPermissions.Manage, Expose = OpExposure.Ai,
        Description = "The instance's channels with their access rules and payload JSON Schemas.")]
    Task<ChannelList> ListAsync(ChannelListQuery input, CancellationToken ct);

    [Operation(OpRisk.Safe, Permission = WebSocketsPermissions.Manage, Expose = OpExposure.Ai,
        Description = "Add a channel, or replace the one of the same name. subscribe: public, signedIn, permission or self (keyed by the " +
                      "user's id); publish: none, subscribers or permission. The payload schema may use only type (one of object, array, " +
                      "string, number, integer, boolean), properties, required, additionalProperties (true/false), items, enum, const, " +
                      "description, format (date-time, date, email, uri, uuid) and min/max length, value and item bounds; leave it out for any JSON.")]
    Task<ChannelDefinition> PutAsync(ChannelDefinition input, CancellationToken ct);

    [Operation(OpRisk.Dangerous, Permission = WebSocketsPermissions.Manage, Expose = OpExposure.Ai,
        Description = "Remove a channel. Sites and functions that use it stop compiling against the regenerated client.")]
    Task DeleteAsync(ChannelRef input, CancellationToken ct);
}

/// <summary>
/// Channels a plugin declares in code for each of its own instances (ADR 0037), registered with
/// <c>services.AddSingleton(new WebSocketChannelSet(pluginId, channels))</c>. Browsers reach them
/// at <c>/hub/ws?instance={that instance's slug}</c> while the instance is enabled, with no
/// WebSockets app of the tenant's own: what LiveChat speaks to visitors over.
/// </summary>
/// <param name="Authorize">
/// Decides the set's <see cref="SubscribeAccess.Plugin"/> and <see cref="PublishAccess.Plugin"/>
/// channels (a chat room only its members may hear): null to allow, or the refusal the caller sees.
/// </param>
public sealed record WebSocketChannelSet(string PluginId, IReadOnlyList<ChannelDefinition> Channels, ChannelAuthorizer? Authorize = null);

/// <summary>A browser asking to subscribe to, or publish on, a plugin-authorized channel.</summary>
/// <param name="Instance">The plugin instance the connection is for.</param>
/// <param name="UserId">The signed-in site user or visitor; null when anonymous.</param>
/// <param name="Publish">True for a publish, false for a subscribe.</param>
/// <param name="Query">A query-string value of the connection's upgrade request (a guest token).</param>
/// <param name="Services">A scope already narrowed to the instance's tenant and environment.</param>
public sealed record ChannelAccessRequest(
    PluginInstanceContext Instance, string Channel, string? Key, Guid? UserId, bool Publish,
    Func<string, string?> Query, IServiceProvider Services);

/// <summary>Null to allow; otherwise the refusal the caller sees.</summary>
public delegate Task<string?> ChannelAuthorizer(ChannelAccessRequest request, CancellationToken ct);

/// <summary>
/// Server sends to a plugin's own <see cref="WebSocketChannelSet"/>, from any plane, over the
/// hub's backplane. Registered by the WebSockets plugin; the payload is checked against the
/// channel's schema as any send is.
/// </summary>
public interface IWebSocketPush
{
    Task SendAsync(string pluginId, Guid tenantId, Guid environmentId, string instanceSlug, ChannelMessage message, CancellationToken ct);

    /// <summary>
    /// One payload to many keys of a keyed channel in one backplane call, such as each member's
    /// inbox. Browsers receive it with a null key.
    /// </summary>
    Task SendManyAsync(string pluginId, Guid tenantId, Guid environmentId, string instanceSlug, string channel,
        IReadOnlyCollection<string> keys, JsonElement payload, CancellationToken ct);
}
