using Dcms.Plugins.UserAuth.Api;
using Dcms.PluginSdk.Abstractions.Contracts;

namespace Dcms.Plugins.Chat;

/// <summary>
/// What a tenant can grant its site users through User Authentication roles (users.access@1):
/// <c>chat:{app}:channels:create</c> and <c>chat:{app}:chat:moderate</c>.
/// </summary>
public static class ChatSitePermissions
{
    public static string CreateChannels(string slug) => $"{ChatPlugin.PluginId}:{slug}:channels:create";

    /// <summary>Moderate every channel of the app: remove messages, mute and ban, see reports.</summary>
    public static string Moderate(string slug) => $"{ChatPlugin.PluginId}:{slug}:chat:moderate";
}

/// <summary>The chat's gateable resources (users.resources@1), offered on the site roles screen.</summary>
public sealed class ChatUserResources(IPluginContext context) : IUserResources
{
    public Task<UserResourceCatalog> ListAsync(CancellationToken ct)
    {
        var instance = context.Instance ?? throw new InvalidOperationException("Chat resources are per instance.");
        return Task.FromResult(new UserResourceCatalog(ChatPlugin.PluginId, instance.Slug, instance.Name,
        [
            new UserResource("channels", "Channels", [new UserResourceAction("create", "Create channels")]),
            new UserResource("chat", "Chat", [new UserResourceAction("moderate", "Moderate every channel")]),
        ]));
    }
}
