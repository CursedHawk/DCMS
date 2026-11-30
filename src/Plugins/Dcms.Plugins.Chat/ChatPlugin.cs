using Dcms.Plugins.Chat.Api;
using Dcms.Plugins.UserAuth.Api;
using Dcms.Plugins.VisitorAuth.Api;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Abstractions.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Plugins.Chat;

/// <summary>
/// Chat (ADR 0038): the site's members talking to each other in public and private channels,
/// direct messages and threads, with reactions, files, presence and moderation. Community chat,
/// and independent of Live Chat (<c>live-chat</c>), which is support: a visitor and the team. Its
/// data is the <c>community</c> schema; its realtime is a WebSockets channel set authorized here.
/// </summary>
public sealed class ChatPlugin : IPlugin
{
    public const string PluginId = "chat";

    private const string ConfigSchema = """
        {
          "type": "object",
          "properties": {
            "guests": {
              "type": "string",
              "title": "Guests",
              "description": "Whether people who are not signed in may read, or also write in, the public channels that allow guests.",
              "enum": ["off", "read", "post"],
              "default": "off"
            },
            "directMessages": {
              "type": "string",
              "title": "Direct messages",
              "description": "Who members may message directly: nobody, people they share a channel with, or anyone who uses the chat.",
              "enum": ["off", "members", "everyone"],
              "default": "members"
            },
            "threads": { "type": "boolean", "title": "Threads", "description": "Reply to a message in its own thread.", "default": true },
            "reactions": { "type": "boolean", "title": "Reactions", "description": "React to messages with an emoji.", "default": true },
            "attachments": { "type": "boolean", "title": "Files", "description": "Post images, PDFs and text files.", "default": true },
            "maxAttachmentMb": {
              "type": "integer",
              "title": "Largest file (MB)",
              "minimum": 1,
              "maximum": 10,
              "default": 5
            },
            "presence": {
              "type": "boolean",
              "title": "Online status and typing",
              "description": "Show who is online and who is typing.",
              "default": true
            },
            "blockedWords": {
              "type": "array",
              "title": "Blocked words",
              "description": "Messages containing any of these words are refused.",
              "items": { "type": "string", "maxLength": 64 },
              "maxItems": 500
            }
          },
          "additionalProperties": false
        }
        """;

    public PluginManifest Manifest { get; } = PluginManifest.Create(
        id: PluginId,
        name: "Chat",
        description: "Let your site's members talk to each other: public and private channels, direct messages and threads, "
                     + "with reactions, files, online status and moderation. For support chat with visitors, use Live Chat.",
        allowMultipleInstances: false,
        configJsonSchema: ConfigSchema,
        permissions:
        [
            new PermissionDefinition("read", "View chat",
                "See every channel and direct conversation, and the reports members file."),
            new PermissionDefinition("manage", "Manage channels and moderate",
                "Create and change channels, post as the team, remove messages, mute and ban members."),
        ],
        category: "Engagement",
        summary: "Channels, direct messages and threads for your site's members.",
        iconName: "Hash",
        provides:
        [
            // Creating channels and moderating, granted to site users through User Authentication roles.
            ContractProvision.Of<IUserResources, ChatUserResources>(),
            // The channels and what is said in them, for the assistant, the CLI and other plugins.
            ContractProvision.Of<IChatChannels, ChatChannelsContract>(),
        ],
        consumes:
        [
            // Who is signed in (VisitorAuth visitors and User Authentication users alike) and what
            // their roles grant; nobody is signed in without them.
            ContractRequirement.Of<IVisitorIdentity>(optional: true),
            ContractRequirement.Of<IUserAccess>(optional: true),
            // Reports reach the moderators' bell; open consoles refetch on a hint.
            ContractRequirement.Of<IPluginNotifications>(),
            ContractRequirement.Of<IPluginEvents>(),
        ],
        adminScreens:
        [
            AdminScreen.Settings,
            new AdminScreen("channels", "Channels", AdminScreenScope.Instance, Permission: "read", IconName: "Hash",
                Titles: new Dictionary<string, string> { ["cs"] = "Kanály" },
                Description: "Create and run channels, read along and write as the team."),
            new AdminScreen("moderation", "Moderation", AdminScreenScope.Instance, Permission: "read", IconName: "ShieldAlert",
                Titles: new Dictionary<string, string> { ["cs"] = "Moderace" },
                Description: "Reports members filed, and who is banned."),
        ]);

    public void ConfigureServices(IServiceCollection services, PluginHost host)
    {
        // Every plane: the site plane's hub serves the set to members, and the console's writes
        // push to it over the hub's backplane.
        services.AddSingleton(ChatRealtime.Set);
        if (host.IsSite)
        {
            services.AddSingleton<GuestTokens>();
        }
    }

    /// <summary>The members' routes: <c>/api/{app}/chat/…</c>.</summary>
    public void MapEndpoints(IPluginEndpointBuilder endpoints) => ChatSiteEndpoints.Map(endpoints);

    /// <summary>The console's routes: <c>/api/admin/plugins/{app}/_chat/…</c>.</summary>
    public void MapAdminEndpoints(IPluginEndpointBuilder endpoints) => ChatConsoleEndpoints.Map(endpoints);
}
