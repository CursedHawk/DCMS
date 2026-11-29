using System.Text.Json;

namespace Dcms.Plugins.Chat;

/// <summary>Who besides signed-in people may take part, as the app's <c>guests</c> setting says.</summary>
public enum GuestAccess
{
    /// <summary>Signed-in site users and visitors only.</summary>
    Off,

    /// <summary>Anyone may read the public channels that allow guests; writing needs sign-in.</summary>
    Read,

    /// <summary>Anyone with a nickname may also write in those channels.</summary>
    Post,
}

/// <summary>Who a member may start a direct conversation with.</summary>
public enum DirectAccess
{
    Off,

    /// <summary>People they share a channel with.</summary>
    Members,

    /// <summary>Anyone who has used the chat.</summary>
    Everyone,
}

/// <summary>The app's switches (ADR 0038), read from the instance config the settings screen edits.</summary>
public sealed record ChatSettings(
    GuestAccess Guests,
    DirectAccess DirectMessages,
    bool Threads,
    bool Reactions,
    bool Attachments,
    int MaxAttachmentMb,
    bool Presence,
    IReadOnlyList<string> BlockedWords)
{
    public const int AttachmentCeilingMb = 10;

    public static readonly ChatSettings Default = new(
        Guests: GuestAccess.Off, DirectMessages: DirectAccess.Members, Threads: true, Reactions: true,
        Attachments: true, MaxAttachmentMb: 5, Presence: true, BlockedWords: []);

    public static ChatSettings Parse(JsonDocument config) => Parse(config.RootElement);

    /// <summary>Missing or unknown values take the defaults.</summary>
    public static ChatSettings Parse(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object)
        {
            return Default;
        }
        var d = Default;
        return new ChatSettings(
            Guests: Text(config, "guests") switch { "read" => GuestAccess.Read, "post" => GuestAccess.Post, _ => GuestAccess.Off },
            DirectMessages: Text(config, "directMessages") switch
            {
                "off" => DirectAccess.Off,
                "everyone" => DirectAccess.Everyone,
                _ => DirectAccess.Members,
            },
            Threads: Bool(config, "threads", d.Threads),
            Reactions: Bool(config, "reactions", d.Reactions),
            Attachments: Bool(config, "attachments", d.Attachments),
            MaxAttachmentMb: config.TryGetProperty("maxAttachmentMb", out var mb) && mb.TryGetInt32(out var n)
                ? Math.Clamp(n, 1, AttachmentCeilingMb)
                : d.MaxAttachmentMb,
            Presence: Bool(config, "presence", d.Presence),
            BlockedWords: config.TryGetProperty("blockedWords", out var words) && words.ValueKind == JsonValueKind.Array
                ? words.EnumerateArray()
                    .Where(w => w.ValueKind == JsonValueKind.String)
                    .Select(w => w.GetString()!.Trim())
                    .Where(w => w.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(500)
                    .ToList()
                : []);
    }

    /// <summary>The first blocked word the text contains as a whole word, or null.</summary>
    public string? BlockedWordIn(string text)
    {
        foreach (var word in BlockedWords)
        {
            var at = 0;
            while ((at = text.IndexOf(word, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var before = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
                var after = at + word.Length >= text.Length || !char.IsLetterOrDigit(text[at + word.Length]);
                if (before && after)
                {
                    return word;
                }
                at += word.Length;
            }
        }
        return null;
    }

    private static bool Bool(JsonElement config, string name, bool fallback) =>
        config.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

    private static string? Text(JsonElement config, string name) =>
        config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
