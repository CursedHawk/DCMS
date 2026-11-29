namespace Dcms.Plugins.Chat.Api;

/// <summary>The Chat plugin's console permissions (<c>plugin:chat:{action}</c>).</summary>
public static class ChatPermissions
{
    /// <summary>Read channels, direct messages and reports in the console.</summary>
    public const string Read = "plugin:chat:read";

    /// <summary>Create and change channels, post as the team, and moderate.</summary>
    public const string Manage = "plugin:chat:manage";
}
