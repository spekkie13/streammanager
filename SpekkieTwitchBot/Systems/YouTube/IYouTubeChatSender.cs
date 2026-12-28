namespace SpekkieTwitchBot.Systems.YouTube;

public interface IYouTubeChatSender
{
    /// <summary>
    /// Posts to the live chat. Does nothing when YouTube isn't live, and logs instead of throwing.
    /// Optional messages are the first to be dropped when the daily API quota runs low.
    /// </summary>
    Task SendAsync(string message, bool optional, CancellationToken ct = default);
}
