using System.Globalization;
using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.Systems.Chat;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Models.Events;
using SpekkieTwitchBot.Systems.YouTube.Grpc;
using MessageType = SpekkieTwitchBot.Systems.YouTube.Grpc.LiveChatMessageSnippet.Types.TypeWrapper.Types.Type;

namespace SpekkieTwitchBot.Systems.YouTube;

/// <summary>Translates YouTube live chat items into the events the shared features already understand.</summary>
public static class YouTubeMessageMapper
{
    public static string Name(LiveChatMessage m) => m.AuthorDetails.DisplayName.TrimStart('@');

    public static DateTimeOffset PublishedAt(LiveChatMessage m) =>
        DateTimeOffset.TryParse(m.Snippet.PublishedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
            out DateTimeOffset at)
            ? at
            : DateTimeOffset.UtcNow;

    /// <summary>The chat message a viewer typed, including the comment on a Super Chat or milestone.</summary>
    public static ChatMessageReceived? ToChatMessage(LiveChatMessage m)
    {
        string text = m.Snippet.Type switch
        {
            MessageType.TextMessageEvent => m.Snippet.TextMessageDetails?.MessageText ?? "",
            MessageType.SuperChatEvent => m.Snippet.SuperChatDetails?.UserComment ?? "",
            MessageType.MemberMilestoneChatEvent => m.Snippet.MemberMilestoneChatDetails?.UserComment ?? "",
            _ => ""
        };
        if (string.IsNullOrWhiteSpace(text)) return null;

        // Same tokens as Twitch's badges tag, so the overlay styles them without special cases.
        List<string> badges = [];
        if (m.AuthorDetails.IsChatOwner) badges.Add("broadcaster/1");
        if (m.AuthorDetails.IsChatModerator) badges.Add("moderator/1");
        if (m.AuthorDetails.IsChatSponsor) badges.Add("subscriber/1");

        return new ChatMessageReceived(m.Id, m.AuthorDetails.ChannelId, Name(m), text, null)
        {
            Login = m.AuthorDetails.ChannelId,
            Badges = string.Join(',', badges),
            IsHighlighted = m.Snippet.Type == MessageType.SuperChatEvent,
            Platform = ChatPlatform.YouTube
        };
    }

    public static ChatCommandReceived? ToCommand(LiveChatMessage m)
    {
        if (m.Snippet.Type != MessageType.TextMessageEvent) return null;
        string text = m.Snippet.TextMessageDetails?.MessageText ?? "";
        if (!text.StartsWith('!')) return null;

        string[] parts = text[1..].Split(' ', 2);
        return new ChatCommandReceived(m.Id, m.AuthorDetails.ChannelId, Name(m), Role(m.AuthorDetails),
            parts[0], parts.Length > 1 ? parts[1] : "", text)
        {
            Platform = ChatPlatform.YouTube,
            IsSubscriber = m.AuthorDetails.IsChatSponsor
        };
    }

    /// <summary>
    /// Memberships as Tier 1 subs. A gift purchase carries the full count, so the separate
    /// "received a gift" messages are ignored: counting both would double every gift.
    /// Upgrades are ignored because the member was already counted.
    /// </summary>
    public static SubHappened? ToSub(LiveChatMessage m)
    {
        string name = Name(m);
        return m.Snippet.Type switch
        {
            MessageType.NewSponsorEvent when m.Snippet.NewSponsorDetails is not { IsUpgrade: true }
                => Sub(SubKind.New, null, null, 0, null),
            MessageType.MemberMilestoneChatEvent when m.Snippet.MemberMilestoneChatDetails is { } milestone
                => Sub(SubKind.Resub, null, (int)milestone.MemberMonth, 0, milestone.UserComment),
            MessageType.MembershipGiftingEvent when m.Snippet.MembershipGiftingDetails is { GiftMembershipsCount: > 0 } gift
                => Sub(SubKind.CommunityGift, name, null, gift.GiftMembershipsCount, null),
            _ => null
        };

        SubHappened Sub(SubKind kind, string? gifter, int? months, int giftCount, string? message) =>
            new(kind, m.AuthorDetails.ChannelId, name, gifter == null ? null : m.AuthorDetails.ChannelId, gifter,
                "1000", false, months, giftCount, message, PublishedAt(m))
            {
                Platform = ChatPlatform.YouTube
            };
    }

    /// <summary>A Super Chat or Super Sticker, still in the viewer's own currency.</summary>
    public static DonationHappened? ToDonation(LiveChatMessage m) =>
        m.Snippet.Type switch
        {
            MessageType.SuperChatEvent when m.Snippet.SuperChatDetails is { } chat
                => new DonationHappened(Name(m), chat.AmountMicros / 1_000_000m, chat.Currency, chat.UserComment, PublishedAt(m)),
            MessageType.SuperStickerEvent when m.Snippet.SuperStickerDetails is { } sticker
                => new DonationHappened(Name(m), sticker.AmountMicros / 1_000_000m, sticker.Currency, null, PublishedAt(m)),
            _ => null
        };

    private static UserRole Role(LiveChatMessageAuthorDetails author) =>
        author.IsChatOwner ? UserRole.Broadcaster
        : author.IsChatModerator ? UserRole.Moderator
        : author.IsChatSponsor ? UserRole.Subscriber
        : UserRole.Viewer;
}
