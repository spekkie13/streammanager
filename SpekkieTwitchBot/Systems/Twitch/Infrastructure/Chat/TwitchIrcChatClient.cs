using SpekkieClassLibrary.Health;
using SpekkieClassLibrary.Twitch;
using SpekkieClassLibrary.Twitch.Events.ChannelPoint;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Application.Features;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat.Irc;
using SpekkieTwitchBot.Systems.Twitch.Models.Auth;

namespace SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat;

public sealed class TwitchIrcChatClient : ITwitchChat
{
    private readonly TwitchIrcWebSocketTransport _Transport;
    private readonly ITwitchAuthTokenProvider _Tokens;
    private readonly ChannelPointsFeature _ChannelPoints;
    private readonly Logger _Log;
    private readonly IHealthRegistry _Health;

    private TwitchGeneralFile? _Identity;

    private string _Oauth = "";
    private string _Channel = "";
    private string _Bot = "";

    // The token handed to ConnectAsync is a 15s boot timeout (see TwitchHostedService.WithTimeout),
    // so it cannot govern reconnects that happen hours later. The client owns its own lifetime
    // instead, cancelled only by DisconnectAsync. Never replaced: a reconnect loop's captured token
    // must stay the one DisconnectAsync cancels.
    private readonly CancellationTokenSource _Lifetime = new();
    private readonly ReconnectBackoff _Backoff = new();
    private int _Reconnecting;
    private int _JoinConfirmed;
    private volatile bool _ShuttingDown;

    public event Func<ChatCommandReceived, Task>? OnChatCommandReceived;
    public event Func<ChatMessageReceived, Task>? OnChatMessageReceived;

    public TwitchIrcChatClient(
        TwitchIrcWebSocketTransport transport,
        ChannelPointsFeature channelPoints,
        ITwitchAuthTokenProvider tokens,
        IHealthRegistry health,
        Logger log)
    {
        _Transport = transport;
        _Tokens = tokens;
        _ChannelPoints = channelPoints;
        _Health = health;
        _Log = log;

        _Transport.OnRawLine += HandleRawLineAsync;
        _Transport.OnError += ex =>
        {
            _Log.LogError($"[IRC] {ex}");
            _Health.Report(HealthComponents.TwitchChat, HealthState.Down, $"Connection error: {ex.Message}");
        };
        _Transport.OnDisconnected += reason =>
        {
            _Log.LogWarning($"[IRC] Disconnected: {reason}");
            _Health.Report(HealthComponents.TwitchChat, HealthState.Down, $"Disconnected: {reason}");
            ScheduleReconnect(reason ?? "unknown");
        };
    }


    public async Task ConnectAsync(CancellationToken ct)
    {
        // DisconnectAsync is final (host stop). Reviving here would start a retry loop nothing cancels.
        if (_ShuttingDown) return;

        // Missing credentials are a config error and should still fail the boot.
        await EnsureConfigured(ct).ConfigureAwait(false);

        try
        {
            await ConnectCoreAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A network blip at boot: the transport already fired OnDisconnected, so the reconnect
            // loop owns it from here. Rethrowing would make the host stop the whole app.
            _Log.LogError($"[IRC] Initial connect failed, retrying in the background: {ex.Message}");
            ScheduleReconnect("initial connect failed");
        }
    }

    /// <summary>
    /// Sends the login. Backoff reset and health Ok wait for Twitch to echo our JOIN (see
    /// HandleRawLineAsync): an open socket says nothing about whether the token was accepted.
    /// </summary>
    private async Task ConnectCoreAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _JoinConfirmed, 0);
        await _Transport.ConnectAsync(ct).ConfigureAwait(false);
        try
        {
            await _Transport.SendRawAsync($"PASS {_Oauth}", ct).ConfigureAwait(false);
            await _Transport.SendRawAsync($"NICK {_Bot}", ct).ConfigureAwait(false);
            await _Transport.SendRawAsync("CAP REQ :twitch.tv/tags twitch.tv/commands twitch.tv/membership", ct)
                .ConfigureAwait(false);
            await _Transport.SendRawAsync($"JOIN #{_Channel}", ct).ConfigureAwait(false);
        }
        catch
        {
            // A cancelled send (e.g. the 15s boot timeout) leaves the socket open. Close it, or the
            // retry finds it "already connected" and sends PASS/NICK twice on one session.
            await _Transport.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The socket dropping used to be terminal: the receive loop ended, one warning was logged, and
    /// the bot sat there silent until someone restarted it mid-stream. Retry until we are back in
    /// the room, or until DisconnectAsync says we are shutting down on purpose.
    /// </summary>
    private void ScheduleReconnect(string reason)
    {
        if (_ShuttingDown || _Lifetime.IsCancellationRequested) return;

        // A failed attempt fires OnDisconnected again from inside the loop; don't start a second one.
        if (Interlocked.Exchange(ref _Reconnecting, 1) == 1) return;

        _ = Task.Run(() => ReconnectLoopAsync(reason));
    }

    private async Task ReconnectLoopAsync(string reason)
    {
        CancellationToken ct = _Lifetime.Token;

        try
        {
            while (!_ShuttingDown && !ct.IsCancellationRequested)
            {
                TimeSpan delay = _Backoff.Next();
                _Log.LogWarning(
                    $"[IRC] Reconnect scheduled in {delay.TotalMilliseconds:0}ms (attempt {_Backoff.Attempt}, reason={reason})");
                _Health.Report(HealthComponents.TwitchChat, HealthState.Degraded,
                    $"Reconnecting (attempt {_Backoff.Attempt}) — commands and greetings go unanswered until this clears.");

                try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                if (_ShuttingDown || ct.IsCancellationRequested) return;

                try
                {
                    // Re-read the identity each time: the token may have been refreshed on disk.
                    await EnsureConfigured(ct).ConfigureAwait(false);
                    await ConnectCoreAsync(ct).ConfigureAwait(false);
                    _Log.LogInfo($"[IRC] Reconnected to #{_Channel}.");
                    return;
                }
                catch (Exception ex)
                {
                    // The transport swallows its own connect failures, so this is usually the PASS
                    // that follows finding the socket still closed.
                    _Log.LogError($"[IRC] Reconnect attempt {_Backoff.Attempt} failed: {ex.Message}");
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _Reconnecting, 0);

            // A drop while this loop was still running was swallowed by the guard in
            // ScheduleReconnect; catch it here or chat stays dead for the rest of the stream.
            if (!_ShuttingDown && !ct.IsCancellationRequested && !_Transport.IsConnected)
                ScheduleReconnect("dropped while reconnecting");
        }
    }


    public async Task DisconnectAsync(CancellationToken ct)
    {
        _ShuttingDown = true;
        try { await _Lifetime.CancelAsync().ConfigureAwait(false); } catch { /* already cancelled */ }

        await _Transport.DisconnectAsync(ct).ConfigureAwait(false);
    }

    public async Task SendAsync(string message, CancellationToken ct = default)
    {
        foreach (string chunk in ChatMessageSplitter.Split(message))
            await _Transport.SendRawAsync($"PRIVMSG #{_Channel} :{chunk}", ct).ConfigureAwait(false);
    }

    public async Task ReplyAsync(string replyToMessageId, string message, CancellationToken ct)
    {
        foreach (string chunk in ChatMessageSplitter.Split(message))
            await _Transport.SendRawAsync($"@reply-parent-msg-id={replyToMessageId} PRIVMSG #{_Channel} :{chunk}", ct)
                .ConfigureAwait(false);
    }

    internal async Task EnsureConfigured(CancellationToken ct)
    {
        TwitchGeneralFile identity = await _Tokens.ReadIdentityAsync(ct);

        // Built in locals: SendAsync and the ROOMSTATE check read the fields from other threads
        // during a reconnect, and must never see a half-normalised value like "#channel".
        string channel = (identity.BroadcasterName ?? identity.BotName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(channel))
            throw new InvalidOperationException("No Channel Name found. Expected BroadcasterName or BotName");
        if (channel.StartsWith("#")) channel = channel[1..];

        string bot = (identity.BotName ?? identity.BroadcasterName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(bot))
            throw new InvalidOperationException("No BotName/BroadcasterName found for IRC NICK");

        string oauth = (identity.ImplicitOAuth ?? "").Trim();
        if (string.IsNullOrWhiteSpace(oauth))
            throw new InvalidOperationException("No OAuth Token found. Expected ImplicitOAuth Token");
        if (!oauth.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase))
            oauth = "oauth:" + oauth;

        _Identity = identity;
        _Channel = channel;
        _Bot = bot;
        _Oauth = oauth;

        _Log.LogInfo($"[IRC] Configured bot='{_Bot}', channel='#{_Channel}', oauthPrefixOk={_Oauth.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase)}");
    }

    internal async Task HandleRawLineAsync(string line)
    {
        // 1) PING/PONG
        if (line.StartsWith("PING", StringComparison.Ordinal))
        {
            try
            {
                await _Transport.SendRawAsync("PONG :tmi.twitch.tv", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Log.LogError($"[IRC] Failed PONG: {ex.Message}");
            }
            return;
        }

        // ROOMSTATE arrives only after the login was accepted and the JOIN succeeded: the real
        // "connected". Not our JOIN echo: Twitch names us by the token's owner, not by NICK.
        // Parsed, not a substring match, so a chat message containing "ROOMSTATE #x" can't spoof it.
        // Only the first ROOMSTATE per connection counts: later ones are mod setting changes (slow
        // mode, emote-only) and must not flip a Down health back to Ok.
        IrcMessage parsed = IrcMessage.Parse(line);
        if (parsed.Command == "ROOMSTATE" &&
            string.Equals(parsed.Channel, $"#{_Channel}", StringComparison.OrdinalIgnoreCase))
        {
            if (Interlocked.Exchange(ref _JoinConfirmed, 1) == 0)
            {
                _Backoff.Reset();
                _Health.Report(HealthComponents.TwitchChat, HealthState.Ok, $"Joined #{_Channel} as {_Bot}.");
            }
            return;
        }

        // 2) Alleen PRIVMSG voor MVP
        if (!line.Contains("PRIVMSG", StringComparison.Ordinal))
            return;

        // 3) Parse IRC ⇾ domein event
        IrcMessage msg = parsed;

        ChatMessageReceived chat = new ChatMessageReceived(
            MessageId: msg.Tags.GetValueOrDefault("id", ""),
            UserId: msg.Tags.GetValueOrDefault("user-id", ""),
            Username: msg.Tags.GetValueOrDefault("display-name", msg.Username),
            Text: msg.Message,
            CustomRewardId: msg.Tags.GetValueOrDefault("custom-reward-id", ""))
        {
            Login = msg.Username,
            Color = msg.Tags.GetValueOrDefault("color", ""),
            Badges = msg.Tags.GetValueOrDefault("badges", ""),
            Emotes = msg.Tags.GetValueOrDefault("emotes", ""),
            Bits = int.TryParse(msg.Tags.GetValueOrDefault("bits", ""), out int bits) ? bits : 0,
            IsFirstMessage = msg.Tags.GetValueOrDefault("first-msg", "0") == "1",
            IsHighlighted = msg.Tags.GetValueOrDefault("msg-id", "") == "highlighted-message",
            ReplyParentDisplayName = IrcTags.Unescape(msg.Tags.GetValueOrDefault("reply-parent-display-name", "")),
            ReplyParentBody = IrcTags.Unescape(msg.Tags.GetValueOrDefault("reply-parent-msg-body", ""))
        };

        if (!string.IsNullOrWhiteSpace(chat.CustomRewardId))
        {
            List<ChannelPointData> redemptions = await _ChannelPoints.GetCustomRedemptions(CancellationToken.None).ConfigureAwait(false);
            ChannelPointData? redemption = redemptions.FirstOrDefault(r => r.Id == chat.CustomRewardId);
            if (redemption == null) return;
        }
        else
        {
            if (OnChatMessageReceived is not null)
                _ = SafeRaise(() => OnChatMessageReceived(chat));
        }


        // 4) Command detectie
        if (!string.IsNullOrWhiteSpace(chat.Text) && chat.Text.StartsWith('!'))
        {
            string[] parts = chat.Text[1..].Split(' ', 2);
            ChatCommandReceived cmd = new ChatCommandReceived(
                MessageId: chat.MessageId,
                UserId: chat.UserId,
                Username: chat.Username,
                Role: ParseRole(msg.Tags),
                RawMessage: chat.Text,
                CommandText: parts[0],
                ArgumentsAsString: parts.Length > 1 ? parts[1] : ""
            );

            if (OnChatCommandReceived is not null)
                _ = SafeRaise(() => OnChatCommandReceived(cmd));
        }

    }

    private static UserRole ParseRole(Dictionary<string, string> tags)
    {
        string badges = tags.GetValueOrDefault("badges", "");
        if (badges.Contains("broadcaster")) return UserRole.Broadcaster;
        if (tags.GetValueOrDefault("mod", "0") == "1") return UserRole.Moderator;
        if (badges.Contains("vip")) return UserRole.VIP;
        if (tags.GetValueOrDefault("subscriber", "0") == "1") return UserRole.Subscriber;
        return UserRole.Viewer;
    }

    private async Task SafeRaise(Func<Task> handler)
    {
        try { await handler().ConfigureAwait(false); }
        catch (Exception ex) { _Log.LogError($"[IRC] Handler error: {ex.Message}"); }
    }
}
