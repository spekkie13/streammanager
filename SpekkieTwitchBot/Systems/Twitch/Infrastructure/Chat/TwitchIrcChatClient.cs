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
    private bool _Configured;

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
        };
    }


    public async Task ConnectAsync(CancellationToken ct)
    {
        await EnsureConfigured(ct);
        await _Transport.ConnectAsync(ct).ConfigureAwait(false);
        await _Transport.SendRawAsync($"PASS {_Oauth}", ct).ConfigureAwait(false);
        await _Transport.SendRawAsync($"NICK {_Bot}", ct).ConfigureAwait(false);
        await _Transport.SendRawAsync("CAP REQ :twitch.tv/tags twitch.tv/commands twitch.tv/membership", ct)
            .ConfigureAwait(false);
        await _Transport.SendRawAsync($"JOIN #{_Channel}", ct).ConfigureAwait(false);
        _Health.Report(HealthComponents.TwitchChat, HealthState.Ok, $"Joined #{_Channel} as {_Bot}.");
    }


    public Task DisconnectAsync(CancellationToken ct) => _Transport.DisconnectAsync(ct);

    public Task SendAsync(string message, CancellationToken ct = default)
        => _Transport.SendRawAsync($"PRIVMSG #{_Identity?.BroadcasterName} :{message}", ct);

    public Task ReplyAsync(string replyToMessageId, string message, CancellationToken ct)
        => _Transport.SendRawAsync($"@reply-parent-msg-id={replyToMessageId} PRIVMSG #{_Identity?.BroadcasterName} :{message}", ct);

    private async Task EnsureConfigured(CancellationToken ct)
    {
        if (_Configured) return;

        _Identity = await _Tokens.ReadIdentityAsync(ct);

        _Channel = (_Identity.BroadcasterName ?? _Identity.BotName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(_Channel))
            throw new InvalidOperationException("No Channel Name found. Expected BroadcasterName or BotName");
        if (_Channel.StartsWith("#")) _Channel = _Channel[1..];

        _Bot = (_Identity.BotName ?? _Identity.BroadcasterName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(_Bot))
            throw new InvalidOperationException("No BotName/BroadcasterName found for IRC NICK");

        _Oauth = (_Identity.ImplicitOAuth ?? "").Trim();
        if (string.IsNullOrWhiteSpace(_Oauth))
            throw new InvalidOperationException("No OAuth Token found. Expected ImplicitOAuth Token");
        if (!_Oauth.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase))
            _Oauth = "oauth:" + _Oauth;

        _Log.LogInfo($"[IRC] Configured bot='{_Bot}', channel='#{_Channel}', oauthPrefixOk={_Oauth.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase)}");

        _Configured = true;
    }

    private async Task HandleRawLineAsync(string line)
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

        // 2) Alleen PRIVMSG voor MVP
        if (!line.Contains("PRIVMSG", StringComparison.Ordinal))
            return;

        // 3) Parse IRC ⇾ domein event
        IrcMessage msg = IrcMessage.Parse(line);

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
