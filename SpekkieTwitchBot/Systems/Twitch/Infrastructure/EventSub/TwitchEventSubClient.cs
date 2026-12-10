using SpekkieClassLibrary.Health;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SpekkieClassLibrary.Constants;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Models.Events;

namespace SpekkieTwitchBot.Systems.Twitch.Infrastructure.EventSub;

public class TwitchEventSubClient : ITwitchEvents
{
    private readonly Logger _Log;
    private readonly ITwitchAuthTokenProvider _Tokens;
    private readonly ICustomTwitchHttpClient _Http;
    private volatile EventSubWebSocketClient _Ws;

    // The pre-session_reconnect socket. Kept open (still delivering events) until the new socket's
    // session_welcome arrives, per Twitch's reconnect protocol.
    private EventSubWebSocketClient? _Retiring;
    private readonly IHealthRegistry _Health;
    private readonly Uri _DefaultUri;

    private string? _ChannelId;
    private CancellationToken _RunCt;

    // Long-lived work must not ride the token ConnectAsync is handed: that is a 15s boot timeout
    // (TwitchHostedService.WithTimeout) whose source is disposed as soon as the call returns, so
    // anything registering on it later — Task.Delay, Task.Run — throws ObjectDisposedException and
    // silently kills the retry. The client owns its own lifetime, cancelled only by DisconnectAsync,
    // and never replaced: a reconnect loop's captured token must stay the one DisconnectAsync cancels.
    private readonly CancellationTokenSource _Lifetime = new();
    private readonly ReconnectBackoff _Backoff = new();
    private int _Reconnecting;
    private volatile bool _ShuttingDown;

    public event Func<FollowHappened, CancellationToken, Task>? OnFollow;
    public event Func<SubHappened, CancellationToken, Task>? OnSub;
    public event Func<BitsHappened, CancellationToken, Task>? OnBits;
    public event Func<ChannelPointRedeemed, CancellationToken, Task>? OnChannelPointRedeemed;

    public TwitchEventSubClient(
        Logger log,
        ITwitchAuthTokenProvider tokens,
        ICustomTwitchHttpClient http,
        EventSubWebSocketClient ws,
        IHealthRegistry health,
        IConfiguration configuration)
    {
        _Log = log;
        _Tokens = tokens;
        _Http = http;
        _Ws = ws;
        _Health = health;

        string url = configuration["EventSub:WebSocketUrl"] ?? "wss://eventsub.wss.twitch.tv/ws";
        _DefaultUri = new Uri(url);

        _Log.LogInfo($"[EventSub] WebSocket URL: {url}");

        _Ws = Wire(ws);
    }

    private EventSubWebSocketClient Wire(EventSubWebSocketClient ws)
    {
        ws.OnConnected += HandleConnected;
        ws.OnMessage += HandleMessage;
        ws.OnDisconnected += HandleDisconnected;
        ws.OnError += ex => _Log.LogError($"[EventSub] WS error: {ex}");
        return ws;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        // DisconnectAsync is final (host stop). If chat's boot swallowed the stop, RunAsync still
        // lands here, and reviving would start a retry loop nothing cancels.
        if (_ShuttingDown) return;
        _RunCt = _Lifetime.Token;

        var identity = await _Tokens.ReadIdentityAsync(cancellationToken);
        _ChannelId = identity.ChannelId;

        _Log.LogInfo("[EventSub] ConnectAsync starting");
        await _Ws.ConnectAsync(_DefaultUri, cancellationToken);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _Log.LogInfo("[EventSub] DisconnectAsync");

        _ShuttingDown = true;
        try { await _Lifetime.CancelAsync().ConfigureAwait(false); } catch { /* already cancelled */ }

        await CloseRetiringAsync();
        await _Ws.CloseAsync(cancellationToken);
    }

    private async Task CloseRetiringAsync()
    {
        EventSubWebSocketClient? old = Interlocked.Exchange(ref _Retiring, null);
        if (old is not null) await old.CloseAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void HandleConnected()
    {
        _Log.LogInfo("[EventSub] Connected — awaiting session_welcome");
    }

    private void HandleDisconnected(string? reason)
    {
        _Log.LogWarning($"[EventSub] Disconnected. Reason={reason ?? "unknown"}");
        // The reconnect_url handover failed: the loop starts a fresh session, so the old one goes.
        _ = CloseRetiringAsync();
        ScheduleReconnect(reason ?? "unknown");
    }

    /// <summary>
    /// One attempt used to be the whole of it: a fire-and-forget task with no catch, so the first
    /// attempt that threw ended EventSub for the rest of the session — no follows, subs or cheers,
    /// and nothing in the log after the single "Reconnect scheduled" line. Retry until we are back.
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
                    $"[EventSub] Reconnect scheduled in {delay.TotalMilliseconds:0}ms (attempt {_Backoff.Attempt}, reason={reason})");
                _Health.Report(HealthComponents.EventSub, HealthState.Degraded,
                    $"Reconnecting (attempt {_Backoff.Attempt}) — follows, subs and cheers may be missed.");

                try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                if (_ShuttingDown || ct.IsCancellationRequested) return;

                try
                {
                    await _Ws.ConnectAsync(_DefaultUri, ct).ConfigureAwait(false);

                    if (_Ws.IsConnected)
                    {
                        // session_welcome does the rest: it resets the backoff, reports Ok and
                        // resubscribes, because a new session means new subscriptions.
                        _Log.LogInfo("[EventSub] Reconnected — awaiting session_welcome");
                        return;
                    }

                    _Log.LogError($"[EventSub] Reconnect attempt {_Backoff.Attempt} did not come up.");
                }
                catch (Exception ex)
                {
                    _Log.LogError($"[EventSub] Reconnect attempt {_Backoff.Attempt} failed: {ex.Message}");
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _Reconnecting, 0);

            // A drop while this loop was still running was swallowed by the guard in
            // ScheduleReconnect; catch it here or EventSub stays silent for the rest of the stream.
            if (!_ShuttingDown && !ct.IsCancellationRequested && !_Ws.IsConnected)
                ScheduleReconnect("dropped while reconnecting");
        }
    }

    private void HandleMessage(string raw)
    {
        _ = Task.Run(() => ProcessMessageAsync(raw, _RunCt), _RunCt)
            .ContinueWith(
                t => { if (t.Exception != null) _Log.LogError(t.Exception.ToString()); },
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task ProcessMessageAsync(string raw, CancellationToken ct)
    {
        using JsonDocument doc = JsonDocument.Parse(raw);
        JsonElement root = doc.RootElement;

        string? messageType = root
            .GetProperty("metadata")
            .GetProperty("message_type")
            .GetString();

        switch (messageType)
        {
            case "session_welcome":
            {
                string sessionId = root
                    .GetProperty("payload")
                    .GetProperty("session")
                    .GetProperty("id")
                    .GetString()!;

                _Log.LogInfo($"[EventSub] session_welcome session_id={sessionId}");
                _Health.Report(HealthComponents.EventSub, HealthState.Ok, "Connected — subscriptions active.");
                _Backoff.Reset();

                // A welcome after session_reconnect carries the existing subscriptions over;
                // subscribing again would only earn a 409 per type.
                // Don't close the old socket here: that cancels its read and drops any notification
                // still in its buffer. Twitch closes it, and the handler wired in
                // FollowReconnectUrlAsync disposes it then.
                if (Interlocked.Exchange(ref _Retiring, null) is not null)
                {
                    _Log.LogInfo("[EventSub] Moved to reconnect_url; subscriptions carried over.");
                    break;
                }

                await SubscribeToEventsAsync(sessionId, ct);
                break;
            }

            case "session_keepalive":
                break;

            case "notification":
            {
                JsonElement payload = root.GetProperty("payload");
                string? subType = payload
                    .GetProperty("subscription")
                    .GetProperty("type")
                    .GetString();
                JsonElement evt = payload.GetProperty("event");
                await DispatchEventAsync(subType, evt, ct);
                break;
            }

            case "session_reconnect":
            {
                string reconnectUrl = root
                    .GetProperty("payload")
                    .GetProperty("session")
                    .GetProperty("reconnect_url")
                    .GetString()!;

                _Log.LogInfo($"[EventSub] session_reconnect to {reconnectUrl}");
                await FollowReconnectUrlAsync(new Uri(reconnectUrl), ct);
                break;
            }

            case "revocation":
            {
                string? subType = root
                    .GetProperty("payload")
                    .GetProperty("subscription")
                    .GetProperty("type")
                    .GetString();
                _Log.LogWarning($"[EventSub] Subscription revoked: {subType}");
                break;
            }
        }
    }

    /// <summary>
    /// Connect to reconnect_url right away while the old socket keeps delivering events; the new
    /// session_welcome closes the old one. If the new socket fails, its OnDisconnected drops the
    /// old one and the normal reconnect loop starts a fresh session.
    /// </summary>
    private async Task FollowReconnectUrlAsync(Uri uri, CancellationToken ct)
    {
        EventSubWebSocketClient old = _Ws;
        // Twitch closes the old socket itself once the new one is welcomed; that is not an outage.
        old.OnDisconnected -= HandleDisconnected;
        // Its receive loop has drained by the time this fires, so disposing loses nothing.
        old.OnDisconnected += _reason => _ = old.CloseAsync(CancellationToken.None);

        EventSubWebSocketClient? stale = Interlocked.Exchange(ref _Retiring, old);
        if (stale is not null) await stale.CloseAsync(CancellationToken.None).ConfigureAwait(false);

        _Ws = Wire(new EventSubWebSocketClient(_Log));
        await _Ws.ConnectAsync(uri, ct).ConfigureAwait(false);
    }

    private async Task SubscribeToEventsAsync(string sessionId, CancellationToken ct)
    {
        if (_ChannelId == null) return;

        await SubscribeAsync("channel.follow", "2",
            new { broadcaster_user_id = _ChannelId, moderator_user_id = _ChannelId },
            sessionId, ct);

        await SubscribeAsync("channel.subscribe", "1",
            new { broadcaster_user_id = _ChannelId },
            sessionId, ct);

        await SubscribeAsync("channel.subscription.message", "1",
            new { broadcaster_user_id = _ChannelId },
            sessionId, ct);

        await SubscribeAsync("channel.subscription.gift", "1",
            new { broadcaster_user_id = _ChannelId },
            sessionId, ct);

        await SubscribeAsync("channel.cheer", "1",
            new { broadcaster_user_id = _ChannelId },
            sessionId, ct);

        await SubscribeAsync("channel.channel_points_custom_reward_redemption.add", "1",
            new { broadcaster_user_id = _ChannelId },
            sessionId, ct);
    }

    private async Task SubscribeAsync(string type, string version, object condition, string sessionId, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(new
        {
            type,
            version,
            condition,
            transport = new { method = "websocket", session_id = sessionId }
        });

        StringContent content = new(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _Http.PostAsync(TwitchConstants.TwitchEventSubSubscriptionsUrl, content, ct);

        if (response.IsSuccessStatusCode)
            _Log.LogInfo($"[EventSub] Subscribed to {type}");
        else
        {
            string body = await response.Content.ReadAsStringAsync(ct);
            _Log.LogError($"[EventSub] Failed to subscribe to {type}: {(int)response.StatusCode} {body}");
        }
    }

    private async Task DispatchEventAsync(string? subType, JsonElement evt, CancellationToken ct)
    {
        switch (subType)
        {
            case "channel.follow":
            {
                string userId = evt.GetProperty("user_id").GetString() ?? "";
                string userName = evt.GetProperty("user_name").GetString() ?? "";
                string followedAtStr = evt.GetProperty("followed_at").GetString() ?? DateTimeOffset.UtcNow.ToString("O");
                DateTimeOffset followedAt = DateTimeOffset.TryParse(followedAtStr, out DateTimeOffset ft) ? ft : DateTimeOffset.UtcNow;

                await RaiseAsync(OnFollow, new FollowHappened(userId, userName, followedAt), ct);
                break;
            }

            case "channel.subscribe":
            {
                bool isGift = evt.TryGetProperty("is_gift", out JsonElement giftProp) && giftProp.GetBoolean();
                if (isGift) break; // handled by channel.subscription.gift

                string userId = evt.GetProperty("user_id").GetString() ?? "";
                string userName = evt.GetProperty("user_name").GetString() ?? "";
                string tier = evt.GetProperty("tier").GetString() ?? "1000";

                await RaiseAsync(OnSub, new SubHappened(
                    Kind: SubKind.New,
                    RecipientUserId: userId,
                    RecipientUserName: userName,
                    GifterUserId: null,
                    GifterUserName: null,
                    Tier: tier,
                    IsPrime: tier == "prime",
                    TotalMonths: null,
                    GiftCount: 0,
                    Message: null,
                    Timestamp: DateTimeOffset.UtcNow
                ), ct);
                break;
            }

            case "channel.subscription.message":
            {
                string userId = evt.GetProperty("user_id").GetString() ?? "";
                string userName = evt.GetProperty("user_name").GetString() ?? "";
                string tier = evt.GetProperty("tier").GetString() ?? "1000";
                int? months = evt.TryGetProperty("cumulative_months", out JsonElement monthsProp)
                    ? monthsProp.GetInt32()
                    : null;
                string? message = evt.TryGetProperty("message", out JsonElement msgProp)
                    && msgProp.TryGetProperty("text", out JsonElement textProp)
                    ? textProp.GetString()
                    : null;

                await RaiseAsync(OnSub, new SubHappened(
                    Kind: SubKind.Resub,
                    RecipientUserId: userId,
                    RecipientUserName: userName,
                    GifterUserId: null,
                    GifterUserName: null,
                    Tier: tier,
                    IsPrime: tier == "prime",
                    TotalMonths: months,
                    GiftCount: 0,
                    Message: message,
                    Timestamp: DateTimeOffset.UtcNow
                ), ct);
                break;
            }

            case "channel.subscription.gift":
            {
                bool isAnon = evt.TryGetProperty("is_anonymous", out JsonElement anonProp) && anonProp.GetBoolean();
                string? gifterId = isAnon ? null : evt.GetProperty("user_id").GetString();
                string? gifterName = isAnon ? null : evt.GetProperty("user_name").GetString();
                string tier = evt.GetProperty("tier").GetString() ?? "1000";
                int total = evt.TryGetProperty("total", out JsonElement totalProp) ? totalProp.GetInt32() : 1;

                await RaiseAsync(OnSub, new SubHappened(
                    Kind: SubKind.CommunityGift,
                    RecipientUserId: "",
                    RecipientUserName: "(community)",
                    GifterUserId: gifterId,
                    GifterUserName: gifterName,
                    Tier: tier,
                    IsPrime: false,
                    TotalMonths: null,
                    GiftCount: total,
                    Message: null,
                    Timestamp: DateTimeOffset.UtcNow
                ), ct);
                break;
            }

            case "channel.cheer":
            {
                bool isAnon = evt.TryGetProperty("is_anonymous", out JsonElement anonProp) && anonProp.GetBoolean();
                string userId = isAnon ? "" : (evt.TryGetProperty("user_id", out JsonElement uidProp) ? uidProp.GetString() ?? "" : "");
                string userName = isAnon ? "" : (evt.TryGetProperty("user_name", out JsonElement unameProp) ? unameProp.GetString() ?? "" : "");
                int bits = evt.TryGetProperty("bits", out JsonElement bitsProp) ? bitsProp.GetInt32() : 0;
                string? message = evt.TryGetProperty("message", out JsonElement msgProp) ? msgProp.GetString() : null;

                await RaiseAsync(OnBits, new BitsHappened(
                    UserId: userId,
                    UserName: userName,
                    IsAnonymous: isAnon,
                    Bits: bits,
                    Message: message,
                    Timestamp: DateTimeOffset.UtcNow
                ), ct);
                break;
            }

            case "channel.channel_points_custom_reward_redemption.add":
            {
                string redemptionId = evt.GetProperty("id").GetString() ?? "";
                string rewardId = evt.GetProperty("reward").GetProperty("id").GetString() ?? "";
                string rewardTitle = evt.GetProperty("reward").GetProperty("title").GetString() ?? "";
                string userId = evt.GetProperty("user_id").GetString() ?? "";
                string userName = evt.GetProperty("user_login").GetString() ?? "";
                string? userInput = evt.TryGetProperty("user_input", out JsonElement inputProp)
                    ? inputProp.GetString()
                    : null;
                string redeemedAtStr = evt.GetProperty("redeemed_at").GetString() ?? DateTimeOffset.UtcNow.ToString("O");
                DateTimeOffset redeemedAt = DateTimeOffset.TryParse(redeemedAtStr, out DateTimeOffset rt) ? rt : DateTimeOffset.UtcNow;

                await RaiseAsync(OnChannelPointRedeemed, new ChannelPointRedeemed(
                    RedemptionId: redemptionId,
                    RewardId: rewardId,
                    RewardTitle: rewardTitle,
                    UserId: userId,
                    UserName: userName,
                    UserInput: userInput,
                    RedeemedAt: redeemedAt
                ), ct);
                break;
            }
        }
    }

    private static async Task RaiseAsync<T>(Func<T, CancellationToken, Task>? evt, T payload, CancellationToken ct)
    {
        if (evt is null) return;
        foreach (Func<T, CancellationToken, Task> h in evt.GetInvocationList().Cast<Func<T, CancellationToken, Task>>())
            await h(payload, ct);
    }
}
