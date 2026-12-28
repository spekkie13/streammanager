using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpekkieTwitchBot.Systems.YouTube;

public sealed record YouTubeBroadcast(string Id, string LiveChatId, string Title);

public sealed record YouTubeSubscriber(string ChannelId, string Name);

/// <summary>The stored login no longer works; only running the setup script again fixes it.</summary>
public sealed class YouTubeAuthException(string message) : Exception(message);

public sealed class YouTubeQuotaException(string message) : Exception(message);

/// <summary>OAuth token refresh plus the few REST calls the bot needs. Chat is read over gRPC instead.</summary>
public sealed class YouTubeApi(HttpClient http, YouTubeQuota quota, Func<YouTubeSettings>? loadSettings = null)
{
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string BaseUrl = "https://youtube.googleapis.com/youtube/v3/";

    private readonly Func<YouTubeSettings> _loadSettings = loadSettings ?? (() => YouTubeSettings.Load());
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _expiresAt;

    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_accessToken != null && DateTimeOffset.UtcNow < _expiresAt) return _accessToken;

            YouTubeSettings settings = _loadSettings();
            using FormUrlEncodedContent form = new(new Dictionary<string, string>
            {
                ["client_id"] = settings.ClientId ?? "",
                ["client_secret"] = settings.ClientSecret ?? "",
                ["refresh_token"] = settings.RefreshToken ?? "",
                ["grant_type"] = "refresh_token"
            });
            using HttpResponseMessage response = await http.PostAsync(TokenUrl, form, ct);
            string body = await response.Content.ReadAsStringAsync(ct);

            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
                throw new YouTubeAuthException($"Login rejected ({ErrorCode(body)}). Run Setup-YouTube.ps1 again.");
            response.EnsureSuccessStatusCode();

            JObject json = JObject.Parse(body);
            _accessToken = (string?)json["access_token"] ?? throw new YouTubeAuthException("No access token returned.");
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(((int?)json["expires_in"] ?? 3600) - 120);
            return _accessToken;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    public void InvalidateAccessToken() => _expiresAt = DateTimeOffset.MinValue;

    /// <summary>The broadcast that is live right now, or null.</summary>
    public async Task<YouTubeBroadcast?> GetActiveBroadcastAsync(CancellationToken ct)
    {
        JObject json = await CallAsync(HttpMethod.Get,
            "liveBroadcasts?part=snippet&broadcastStatus=active&broadcastType=all", null, YouTubeQuota.LookupCost, ct);

        return (json["items"] as JArray ?? [])
            .Select(i => new YouTubeBroadcast(
                (string?)i["id"] ?? "",
                (string?)i["snippet"]?["liveChatId"] ?? "",
                (string?)i["snippet"]?["title"] ?? ""))
            .FirstOrDefault(b => b.LiveChatId.Length > 0); // chat can be switched off per broadcast
    }

    /// <summary>Newest subscribers first. Only includes people who made their subscriptions public.</summary>
    public async Task<IReadOnlyList<YouTubeSubscriber>> GetRecentSubscribersAsync(CancellationToken ct)
    {
        JObject json = await CallAsync(HttpMethod.Get,
            "subscriptions?part=subscriberSnippet&myRecentSubscribers=true&maxResults=50", null, YouTubeQuota.LookupCost, ct);

        return (json["items"] as JArray ?? [])
            .Select(i => new YouTubeSubscriber(
                (string?)i["subscriberSnippet"]?["channelId"] ?? "",
                (string?)i["subscriberSnippet"]?["title"] ?? ""))
            .Where(s => s.ChannelId.Length > 0 && s.Name.Length > 0)
            .ToList();
    }

    /// <summary>Posts a chat message. The caller has already accounted for its quota cost.</summary>
    public Task InsertChatMessageAsync(string liveChatId, string text, CancellationToken ct) =>
        CallAsync(HttpMethod.Post, "liveChat/messages?part=snippet", new
        {
            snippet = new { liveChatId, type = "textMessageEvent", textMessageDetails = new { messageText = text } }
        }, cost: 0, ct);

    private async Task<JObject> CallAsync(HttpMethod method, string path, object? body, int cost, CancellationToken ct)
    {
        if (cost > 0 && !quota.TrySpend(cost)) throw new YouTubeQuotaException("Daily YouTube quota is used up.");

        using HttpRequestMessage request = new(method, BaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(ct));
        if (body != null)
            request.Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await http.SendAsync(request, ct);
        string json = await response.Content.ReadAsStringAsync(ct);
        if (response.IsSuccessStatusCode) return JObject.Parse(json);

        string reason = ErrorCode(json);
        if (response.StatusCode == HttpStatusCode.Unauthorized) InvalidateAccessToken();
        if (reason is "quotaExceeded" or "dailyLimitExceeded")
        {
            quota.MarkExhausted();
            throw new YouTubeQuotaException("Daily YouTube quota is used up.");
        }
        throw new HttpRequestException($"YouTube returned {(int)response.StatusCode} ({reason})", null, response.StatusCode);
    }

    // The token endpoint returns {"error":"invalid_grant"}; the API returns {"error":{"errors":[{"reason":..}]}}.
    private static string ErrorCode(string body)
    {
        try
        {
            JToken? error = JObject.Parse(body)["error"];
            return error is JObject
                ? (string?)error.SelectToken("errors[0].reason") ?? (string?)error["status"] ?? "unknown"
                : (string?)error ?? "unknown";
        }
        catch (JsonException)
        {
            return "unknown";
        }
    }
}
