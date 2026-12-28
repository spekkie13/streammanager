namespace SpekkieTwitchBot.Systems.Chat;

/// <summary>Outgoing chat for every platform, so features don't need to know where a viewer is.</summary>
public interface IChatGateway
{
    /// <summary>Answers a specific message on the platform it came from.</summary>
    Task ReplyAsync(ChatPlatform platform, string messageId, string username, string message, CancellationToken ct = default);

    /// <summary>Posts to one platform. Optional messages are dropped first when the YouTube quota runs low.</summary>
    Task SendAsync(ChatPlatform platform, string message, CancellationToken ct = default, bool optional = false);

    /// <summary>Posts to every platform.</summary>
    Task BroadcastAsync(string message, CancellationToken ct = default);
}
