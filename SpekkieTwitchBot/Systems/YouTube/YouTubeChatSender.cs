using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat;

namespace SpekkieTwitchBot.Systems.YouTube;

public sealed class YouTubeChatSender(YouTubeApi api, YouTubeQuota quota, Logger log) : IYouTubeChatSender
{
    private const int MaxLength = 200; // YouTube's live chat limit
    private const int MaxChunks = 3;   // every chunk costs quota, so very long replies are cut short

    // Units kept back so the bot can keep reading chat (and answering people) late in a long stream.
    private const int ReplyReserve = 1_000;
    private const int OptionalReserve = 3_000;

    private readonly object _gate = new();
    private readonly List<string> _recentlySent = [];
    private volatile YouTubeBroadcast? _live;

    public void SetLive(YouTubeBroadcast? broadcast) => _live = broadcast;

    public async Task SendAsync(string message, bool optional, CancellationToken ct = default)
    {
        YouTubeBroadcast? live = _live;
        if (live == null || string.IsNullOrWhiteSpace(message)) return;

        foreach (string chunk in ChatMessageSplitter.Split(message, MaxLength).Take(MaxChunks))
        {
            if (!quota.TrySpend(YouTubeQuota.SendCost, optional ? OptionalReserve : ReplyReserve))
            {
                log.LogWarning($"[YouTube] Message skipped to save quota ({quota.Remaining} units left).");
                return;
            }

            // Remembered before sending: the message can come back on the stream before the call returns.
            Remember(chunk);
            try
            {
                await api.InsertChatMessageAsync(live.LiveChatId, chunk, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                IsOwnEcho(chunk);
                log.LogError($"[YouTube] Failed to send message: {ex.Message}");
                return;
            }
        }
    }

    /// <summary>
    /// Whether the text is one of the bot's own messages coming back. The bot posts from the channel
    /// owner's account, so the author alone can't tell it apart from the streamer typing.
    /// </summary>
    public bool IsOwnEcho(string text)
    {
        lock (_gate) return _recentlySent.Remove(text);
    }

    private void Remember(string text)
    {
        lock (_gate)
        {
            _recentlySent.Add(text);
            if (_recentlySent.Count > 50) _recentlySent.RemoveAt(0);
        }
    }
}
