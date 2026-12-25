using Dcms.Shared.Data.Tenancy;
using System.Collections.Concurrent;
using System.Text.Json;
using Dcms.Plugins.UserAuth.Api;
using Dcms.Plugins.VisitorAuth.Api;
using Dcms.Plugins.WebSockets.Api;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Abstractions.Platform;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dcms.Plugins.WebSockets;

/// <summary>
/// The site hub (ADR 0037): <c>/hub/ws?instance={slug}</c> on a tenant site's own domain.
///
/// <para>Hub endpoints skip endpoint filters, so <see cref="OnConnectedAsync"/> does what the
/// plugin instance filter does for routes: the tenant is the one <c>SiteHostResolution</c> resolved
/// from the Host (never a query string), the request must come from a tenant site
/// (<c>X-Dcms-Site</c>; the edge's admin-host <c>/hub/**</c> route also reaches content-api), and
/// the instance must be enabled. Who the caller is and which channel permissions they hold are read
/// once, at connect, inside the upgrade request where the identity contracts see its headers.</para>
///
/// <para>Each call re-reads the instance's channels, so an edit applies to open connections and
/// disabling the instance stops them at their next call.</para>
/// </summary>
public sealed class WebSocketsHub(
    IServiceScopeFactory scopes,
    ITenantLimits limits,
    IEnumerable<WebSocketChannelSet> sets,
    ILogger<WebSocketsHub> logger) : Hub
{
    /// <summary>The method a browser receives a message on: (channel, key, payload, sender).</summary>
    public const string MessageMethod = "message";

    private const string StateKey = "dcms.ws";
    private const string SiteHeader = "X-Dcms-Site";
    private const string SiteHostHeader = "X-Dcms-Site-Host";

    public const int MaxSubscriptions = 50;
    public const int PublishesPerWindow = 20;
    public static readonly TimeSpan PublishWindow = TimeSpan.FromSeconds(10);

    // ponytail: per replica, so the real ceiling is cap × replicas; a Redis counter when
    // content-api runs replicas (nothing deploys them yet).
    private static readonly ConcurrentDictionary<Guid, int> ConnectionsPerTenant = new();
    // Upgrades skip the rate limiter, so without this one address could hold the whole tenant cap.
    private static readonly ConcurrentDictionary<(Guid Tenant, string Address), int> ConnectionsPerAddress = new();

    private ConnectionState State => (ConnectionState)Context.Items[StateKey]!;

    public override async Task OnConnectedAsync()
    {
        var http = Context.GetHttpContext();
        var slug = http?.Request.Query["instance"].ToString();
        if (http is null || string.IsNullOrEmpty(slug) || !http.Request.Headers.ContainsKey(SiteHeader)
            || !SameSite(http.Request.Headers.Origin.ToString(), http.Request.Headers[SiteHostHeader].ToString())
            || http.RequestServices.GetRequiredService<ITenantContext>().TenantId is not { } tenantId)
        {
            Context.Abort();
            return;
        }
        var ct = Context.ConnectionAborted;
        var factory = http.RequestServices.GetRequiredService<PluginContextFactory>();
        var instance = (await factory.EnabledInstancesAsync(tenantId, ct))
            .FirstOrDefault(i => i.Slug == slug && Channels.Serves(i, sets));
        if (instance is null)
        {
            Context.Abort();
            return;
        }

        // Per replica: the workspace's limits (ADR 0042). Both read before anything is counted: one
        // that fails must not leave a connection counted that never opened.
        var cap = await limits.GetAsync(tenantId, TenantLimits.WebSocketConnections, ct) ?? long.MaxValue;
        var perAddress = await limits.GetAsync(tenantId, TenantLimits.WebSocketConnectionsPerAddress, ct) ?? long.MaxValue;
        if (ConnectionsPerTenant.AddOrUpdate(tenantId, 1, (_, n) => n + 1) > cap)
        {
            ConnectionsPerTenant.AddOrUpdate(tenantId, 0, (_, n) => n - 1);
            logger.LogWarning("WebSockets connection refused: tenant {TenantId} is at its cap of {Cap} on this replica.", tenantId, cap);
            Context.Abort();
            return;
        }
        var address = Dcms.Shared.Security.ClientAddress.Of(http);
        if (ConnectionsPerAddress.AddOrUpdate((tenantId, address), 1, (_, n) => n + 1) > perAddress)
        {
            ConnectionsPerAddress.AddOrUpdate((tenantId, address), 0, (_, n) => n - 1);
            ConnectionsPerTenant.AddOrUpdate(tenantId, 0, (_, n) => n - 1);
            logger.LogWarning("WebSockets connection refused: an address is at tenant {TenantId}'s cap of {Cap} on this replica.", tenantId, perAddress);
            Context.Abort();
            return;
        }

        var state = new ConnectionState(tenantId, instance.EnvironmentId, instance.InstanceId, instance.Slug) { Address = address };
        Context.Items[StateKey] = state;
        try
        {
            var plugin = await factory.CreateAsync(tenantId, WebSocketsPlugin.PluginId, instance, factory.CurrentActor(), ct);
            state.UserId = (await plugin.Contracts.CurrentVisitorAsync(ct))?.Id;
            if (state.UserId is not null && plugin.Contracts.TryGet<IUserAccess>() is { } access)
            {
                var prefix = ChannelPermissions.Prefix(instance.Slug);
                state.Permissions = (await access.ListPermissionsAsync(ct)).Permissions
                    .Where(p => p.StartsWith(prefix, StringComparison.Ordinal))
                    .ToHashSet(StringComparer.Ordinal);
            }
        }
        catch (Exception ex)
        {
            // Identity is best effort: an identity provider that fails leaves the caller anonymous,
            // which only narrows what they may do.
            logger.LogWarning(ex, "Resolving the WebSockets caller failed; continuing anonymous.");
        }

        if (state.UserId is { } userId)
        {
            try
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, ChannelGroups.User(state.TenantId, state.EnvironmentId, state.Slug, userId), ct);
            }
            catch
            {
                // SignalR does not call OnDisconnectedAsync for a connection that failed here.
                Uncount();
                throw;
            }
        }
        await base.OnConnectedAsync();
    }

    /// <summary>
    /// Whether a browser's connection comes from the site's own pages. The edge turns the site's
    /// session cookie into the realm token on any request to the host, and tenant sites can share a
    /// registrable domain, so without this a page on another site could connect as its visitor
    /// (cross-site WebSocket hijacking). A client with no Origin is not a browser: it carries no
    /// ambient cookie, only credentials of its own.
    /// </summary>
    public static bool SameSite(string origin, string siteHost) =>
        string.IsNullOrEmpty(origin)
        || (Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && siteHost.Length > 0
            && string.Equals(uri.Host, siteHost, StringComparison.OrdinalIgnoreCase));

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        Uncount();
        return base.OnDisconnectedAsync(exception);
    }

    private void Uncount()
    {
        if (Context.Items.Remove(StateKey, out var counted) && counted is ConnectionState state)
        {
            ConnectionsPerTenant.AddOrUpdate(state.TenantId, 0, (_, n) => Math.Max(0, n - 1));
            // Removed at zero, so the map holds only addresses with a socket open.
            if (ConnectionsPerAddress.AddOrUpdate((state.TenantId, state.Address), 0, (_, n) => Math.Max(0, n - 1)) == 0)
            {
                ConnectionsPerAddress.TryRemove(KeyValuePair.Create((state.TenantId, state.Address), 0));
            }
        }
    }

    /// <summary>Start receiving a channel's messages (of one key, for a keyed channel).</summary>
    public async Task Subscribe(string channel, string? key = null)
    {
        var state = State;
        var (instance, definition) = await ChannelAsync(channel);
        Refuse(Channels.CheckKey(definition, key));
        Refuse(definition.Subscribe == SubscribeAccess.Plugin
            ? await PluginAccessAsync(instance, definition, key, publish: false)
            : Access.CheckSubscribe(definition, state, key));
        var group = ChannelGroups.Channel(state.TenantId, state.EnvironmentId, state.Slug, channel, key);
        lock (state)
        {
            if (!state.Subscriptions.Contains(group) && state.Subscriptions.Count >= MaxSubscriptions)
            {
                throw new HubException($"A connection may hold at most {MaxSubscriptions} subscriptions.");
            }
            state.Subscriptions.Add(group);
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, group);
    }

    public async Task Unsubscribe(string channel, string? key = null)
    {
        var state = State;
        var group = ChannelGroups.Channel(state.TenantId, state.EnvironmentId, state.Slug, channel, key);
        lock (state)
        {
            state.Subscriptions.Remove(group);
        }
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
    }

    /// <summary>Publish to a channel's subscribers, where the channel lets browsers publish.</summary>
    public async Task Publish(string channel, string? key, JsonElement payload)
    {
        var state = State;
        var (instance, definition) = await ChannelAsync(channel);
        Refuse(Channels.CheckKey(definition, key));
        Refuse(definition.Publish == PublishAccess.Plugin
            ? await PluginAccessAsync(instance, definition, key, publish: true)
            : Access.CheckPublish(definition, state, key));
        lock (state)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - state.WindowStart > PublishWindow)
            {
                state.WindowStart = now;
                state.WindowCount = 0;
            }
            if (++state.WindowCount > PublishesPerWindow)
            {
                throw new HubException("Too many messages: slow down.");
            }
        }
        if (Channels.CheckPayload(definition, payload) is { } problems)
        {
            throw new HubException("The payload does not match the channel: " + string.Join("; ", problems));
        }

        var group = ChannelGroups.Channel(state.TenantId, state.EnvironmentId, state.Slug, channel, key);
        await Clients.Group(group).SendAsync(MessageMethod, channel, key, payload, state.UserId);

        if (definition.RaiseEvent)
        {
            await RaiseAsync(state, new WebSocketMessageReceived(Guid.NewGuid(), state.InstanceId, state.Slug, channel, key, payload, state.UserId));
        }
    }

    /// <summary>The channel as the instance declares it now; refuses a disabled instance or an unknown channel.</summary>
    private async Task<(PluginInstanceContext Instance, ChannelDefinition Channel)> ChannelAsync(string channel)
    {
        var state = State;
        if (!Channels.NamePattern().IsMatch(channel))
        {
            throw new HubException("Unknown channel.");
        }
        using var scope = scopes.CreateScope();
        using var rls = RlsScope.Environment(state.TenantId, state.EnvironmentId);
        var factory = scope.ServiceProvider.GetRequiredService<PluginContextFactory>();
        var instance = (await factory.EnabledInstancesAsync(state.TenantId, Context.ConnectionAborted))
            .FirstOrDefault(i => i.InstanceId == state.InstanceId);
        if (instance is null)
        {
            Context.Abort();
            throw new HubException("This realtime service is no longer available.");
        }
        return (instance, Channels.Find(instance, sets, channel) ?? throw new HubException("Unknown channel."));
    }

    /// <summary>A plugin-authorized channel: its set's authorizer decides; without one, nobody may.</summary>
    private async Task<string?> PluginAccessAsync(PluginInstanceContext instance, ChannelDefinition definition, string? key, bool publish)
    {
        var authorize = sets.FirstOrDefault(s => s.PluginId == instance.PluginId)?.Authorize;
        if (authorize is null)
        {
            return publish ? "Only the server publishes on this channel." : "You may not subscribe to this channel.";
        }
        var state = State;
        var query = Context.GetHttpContext()?.Request.Query;
        using var scope = scopes.CreateScope();
        using var rls = RlsScope.Environment(state.TenantId, state.EnvironmentId);
        try
        {
            return await authorize(new ChannelAccessRequest(instance, definition.Name, key, state.UserId, publish,
                name => query is not null && query.TryGetValue(name, out var v) ? v.ToString() : null,
                scope.ServiceProvider), Context.ConnectionAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The {Plugin} channel authorizer failed; refusing.", instance.PluginId);
            return "This channel is unavailable right now.";
        }
    }

    /// <summary>Best effort: delivery already happened, and a bus problem must never cost a message.</summary>
    private async Task RaiseAsync(ConnectionState state, WebSocketMessageReceived message)
    {
        try
        {
            using var scope = scopes.CreateScope();
            using var rls = RlsScope.Environment(state.TenantId, state.EnvironmentId);
            var factory = scope.ServiceProvider.GetRequiredService<PluginContextFactory>();
            var instance = (await factory.EnabledInstancesAsync(state.TenantId, CancellationToken.None))
                .FirstOrDefault(i => i.InstanceId == state.InstanceId);
            var plugin = await factory.CreateAsync(state.TenantId, WebSocketsPlugin.PluginId, instance, PluginActor.Anonymous, CancellationToken.None);
            await plugin.PublishAsync(message, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Raising websockets.message.received failed (delivery already sent).");
        }
    }

    private static void Refuse(string? problem)
    {
        if (problem is not null)
        {
            throw new HubException(problem);
        }
    }
}

/// <summary>What one connection is, fixed at connect, plus its subscriptions and publish window.</summary>
public sealed class ConnectionState(Guid tenantId, Guid environmentId, Guid instanceId, string slug)
{
    public Guid TenantId { get; } = tenantId;
    public Guid EnvironmentId { get; } = environmentId;
    public Guid InstanceId { get; } = instanceId;
    public string Slug { get; } = slug;

    /// <summary>The client's address, counted against the per-address connection cap.</summary>
    public string Address { get; init; } = "";

    /// <summary>The signed-in site user or visitor; null when anonymous.</summary>
    public Guid? UserId { get; set; }

    /// <summary>
    /// The caller's channel site permissions, read at connect.
    /// ponytail: a role change applies on the next connect; push a refresh if that ever matters.
    /// </summary>
    public IReadOnlySet<string> Permissions { get; set; } = new HashSet<string>();

    public HashSet<string> Subscriptions { get; } = new(StringComparer.Ordinal);
    public DateTimeOffset WindowStart { get; set; } = DateTimeOffset.MinValue;
    public int WindowCount { get; set; }
}

/// <summary>Whether a connection may subscribe to or publish on a channel. Null means allowed.</summary>
public static class Access
{
    public static string? CheckSubscribe(ChannelDefinition channel, ConnectionState caller, string? key) => channel.Subscribe switch
    {
        SubscribeAccess.Public => null,
        SubscribeAccess.SignedIn => caller.UserId is null ? "Sign in to subscribe to this channel." : null,
        SubscribeAccess.Permission => caller.Permissions.Contains(ChannelPermissions.Subscribe(caller.Slug, channel.Name))
            ? null
            : "You may not subscribe to this channel.",
        SubscribeAccess.Self => caller.UserId is { } id && Guid.TryParse(key, out var k) && k == id
            ? null
            : "This channel is private to each user: subscribe with your own id as the key.",
        _ => "You may not subscribe to this channel.",
    };

    public static string? CheckPublish(ChannelDefinition channel, ConnectionState caller, string? key) => channel.Publish switch
    {
        PublishAccess.Subscribers => CheckSubscribe(channel, caller, key) is null ? null : "You may not publish on this channel.",
        PublishAccess.Permission => caller.Permissions.Contains(ChannelPermissions.Publish(caller.Slug, channel.Name))
            ? null
            : "You may not publish on this channel.",
        _ => "Only the server publishes on this channel.",
    };
}

/// <summary>
/// SignalR group names. Every send is scoped by tenant, environment and instance, so no name a
/// browser picks can reach another tenant's, environment's or instance's subscribers.
/// </summary>
public static class ChannelGroups
{
    public static string Channel(Guid tenant, Guid environment, string slug, string channel, string? key) =>
        key is null ? $"ws:{tenant:N}:{environment:N}:{slug}:c:{channel}" : $"ws:{tenant:N}:{environment:N}:{slug}:c:{channel}/{key}";

    public static string User(Guid tenant, Guid environment, string slug, Guid user) =>
        $"ws:{tenant:N}:{environment:N}:{slug}:u:{user:N}";
}

/// <summary>Site permission keys (users.access@1): <c>websockets:{instance}:channel:{name}:{action}</c>.</summary>
public static class ChannelPermissions
{
    public static string Prefix(string slug) => $"{WebSocketsPlugin.PluginId}:{slug}:channel:";
    public static string Subscribe(string slug, string channel) => $"{Prefix(slug)}{channel}:subscribe";
    public static string Publish(string slug, string channel) => $"{Prefix(slug)}{channel}:publish";
}

