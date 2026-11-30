using System.Text.Json;
using Dcms.Plugins.Chat;
using Dcms.Plugins.WebSockets.Api;
using Dcms.Shared.Data.Community;
using Microsoft.AspNetCore.DataProtection;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>
/// The pure rules under the Chat plugin (ADR 0038): what the app's settings mean, which names
/// guests may pick, that a guest token is bound to its app, that a set of people has one direct
/// conversation whoever opens it, and that the hub may only hand plugin channels to the plugin.
/// </summary>
public sealed class ChatFoundationTests
{
    [Fact]
    public void An_empty_config_takes_the_defaults()
    {
        using var config = JsonDocument.Parse("{}");
        // Structurally: the blocked-word lists are different (empty) instances.
        ChatSettings.Parse(config).Should().BeEquivalentTo(ChatSettings.Default);
        ChatSettings.Default.Guests.Should().Be(GuestAccess.Off, "only signed-in members chat until the tenant says otherwise");
    }

    [Fact]
    public void Settings_read_every_switch_and_clamp_the_file_size()
    {
        using var config = JsonDocument.Parse("""
            { "guests": "post", "directMessages": "everyone", "threads": false, "reactions": false,
              "attachments": false, "maxAttachmentMb": 99, "presence": false,
              "blockedWords": [" spam ", "SPAM", "", 3, "scam"] }
            """);
        var settings = ChatSettings.Parse(config);

        settings.Guests.Should().Be(GuestAccess.Post);
        settings.DirectMessages.Should().Be(DirectAccess.Everyone);
        settings.Threads.Should().BeFalse();
        settings.Reactions.Should().BeFalse();
        settings.Attachments.Should().BeFalse();
        settings.MaxAttachmentMb.Should().Be(ChatSettings.AttachmentCeilingMb);
        settings.Presence.Should().BeFalse();
        settings.BlockedWords.Should().Equal("spam", "scam");
    }

    [Theory]
    [InlineData("Buy SPAM now", "spam")]
    [InlineData("spam", "spam")]
    [InlineData("that's spam.", "spam")]
    [InlineData("spammer here", null)]
    [InlineData("antispam", null)]
    [InlineData("nothing to see", null)]
    public void A_blocked_word_matches_only_as_a_whole_word(string text, string? expected)
    {
        var settings = ChatSettings.Default with { BlockedWords = ["spam"] };
        settings.BlockedWordIn(text).Should().Be(expected);
    }

    [Theory]
    [InlineData("  Ada   Lovelace ", "Ada Lovelace", null)]
    [InlineData("A", null, "Pick a name of at least 2 characters.")]
    [InlineData("   ", null, "Pick a name of at least 2 characters.")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789", null, "A name has at most 32 characters.")]
    public void Names_are_trimmed_and_bounded(string raw, string? name, string? problem)
    {
        ChatNames.Check(raw).Should().Be((name, problem));
    }

    [Fact]
    public void A_name_with_control_characters_is_refused()
    {
        ChatNames.Check("Ada\u0007").Problem.Should().NotBeNull();
    }

    [Fact]
    public void A_guest_token_reads_back_only_in_its_own_app()
    {
        var tokens = new GuestTokens(new EphemeralDataProtectionProvider());
        var app = Guid.NewGuid();
        var guest = new ChatGuest(Guid.NewGuid(), "Night | Owl");

        var token = tokens.Issue(app, guest);

        tokens.Read(app, token).Should().Be(guest);
        tokens.Read(Guid.NewGuid(), token).Should().BeNull("a token from one tenant's chat is worthless on another's");
        tokens.Read(app, token[..^4] + "AAAA").Should().BeNull();
        tokens.Read(app, null).Should().BeNull();
        tokens.Read(app, "").Should().BeNull();
    }

    [Fact]
    public void A_set_of_people_has_one_direct_conversation_whoever_opens_it()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();

        CommunityDirectKey.Of([a, b, c]).Should().Be(CommunityDirectKey.Of([c, a, b, a]));
        CommunityDirectKey.Of([a, b]).Should().NotBe(CommunityDirectKey.Of([a, c]));
        (CommunityDirectKey.MaxMembers * 33).Should().BeLessThanOrEqualTo(800, "the key must fit its column");
    }

    [Fact]
    public void A_copied_direct_conversation_is_keyed_by_its_copied_members()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), a2 = Guid.NewGuid(), b2 = Guid.NewGuid();
        var map = new Dictionary<Guid, Guid> { [a] = a2, [b] = b2 };

        CommunityDirectKey.Remap(CommunityDirectKey.Of([a, b]), id => map[id]).Should().Be(CommunityDirectKey.Of([b2, a2]));
    }

    [Fact]
    public void Plugin_access_is_for_plugin_channel_sets_only()
    {
        // A tenant's WebSockets app validates its channel config against these lists.
        SubscribeAccess.All.Should().NotContain(SubscribeAccess.Plugin);
        PublishAccess.All.Should().NotContain(PublishAccess.Plugin);
        ChatRealtime.Set.Authorize.Should().NotBeNull();
        ChatRealtime.Set.Channels.Select(c => c.Name).Should().Equal(ChatRealtime.Room, ChatRealtime.Typing, ChatRealtime.Inbox);
    }

    [Theory]
    [InlineData("👍", true)]
    [InlineData("👩‍💻", true)]
    [InlineData("1️⃣", true)]
    [InlineData("❤️", true)]
    [InlineData("ok", false)]
    [InlineData("👍 👍", false)]
    [InlineData("1", false)]
    [InlineData("", false)]
    public void A_reaction_is_an_emoji(string text, bool expected)
    {
        ChatFlow.IsEmoji(text).Should().Be(expected);
    }

    [Fact]
    public void A_file_is_what_its_bytes_say()
    {
        ChatFiles.Sniff([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]).Should().Be("image/png");
        ChatFiles.Sniff("%PDF-1.7"u8).Should().Be("application/pdf");
        ChatFiles.Sniff("plain words, ünïcode\n"u8).Should().Be("text/plain; charset=utf-8");
        ChatFiles.Sniff("cut \u00fc"u8[..^1]).Should().Be("text/plain; charset=utf-8", "a character the window cuts in two is still text");
        ChatFiles.Sniff([(byte)'M', (byte)'Z', 0x90, 0]).Should().BeNull();
        ChatFiles.Sniff([0xFF, 0xFE, 0xFD]).Should().BeNull("not UTF-8");
        ChatFiles.Sniff("<svg onload=alert(1)>"u8).Should().Be("text/plain; charset=utf-8", "markup is only ever served as text");
    }
}
