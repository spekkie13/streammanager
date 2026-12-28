using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.Systems.Chat;

namespace SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;

public sealed record ChatCommandReceived(
    string MessageId,
    string UserId,
    string Username,
    UserRole Role,
    string? CommandText, // "song"
    string? ArgumentsAsString, // "..."
    string RawMessage
)
{
    public ChatPlatform Platform { get; init; } = ChatPlatform.Twitch;

    /// <summary>YouTube only: channel member. <see cref="Role"/> hides this for moderators.</summary>
    public bool IsSubscriber { get; init; }
}
