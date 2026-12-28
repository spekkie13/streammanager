using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.YouTube;

namespace SpekkieTwitchBot.Systems.Chat;

public sealed class ChatGateway(ITwitchChat twitch, IYouTubeChatSender youTube) : IChatGateway
{
    public Task ReplyAsync(ChatPlatform platform, string messageId, string username, string message, CancellationToken ct = default)
    {
        if (platform == ChatPlatform.Twitch)
            return twitch.ReplyAsync(messageId, message, ct);

        // YouTube has no threaded replies through the API, so name the viewer instead.
        string mention = $"@{username}";
        string text = message.StartsWith(mention, StringComparison.OrdinalIgnoreCase) ? message : $"{mention} {message}";
        return youTube.SendAsync(text, optional: false, ct);
    }

    public Task SendAsync(ChatPlatform platform, string message, CancellationToken ct = default, bool optional = false) =>
        platform == ChatPlatform.Twitch
            ? twitch.SendAsync(message, ct)
            : youTube.SendAsync(message, optional, ct);

    // Neither platform should miss out because the other one failed. The YouTube sender never throws.
    public Task BroadcastAsync(string message, CancellationToken ct = default) =>
        Task.WhenAll(youTube.SendAsync(message, optional: true, ct), twitch.SendAsync(message, ct));
}
