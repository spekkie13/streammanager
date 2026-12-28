using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Hosting;
using SpekkieClassLibrary.Health;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure;
using SpekkieTwitchBot.Systems.YouTube.Grpc;

namespace SpekkieTwitchBot.Systems.YouTube;

/// <summary>
/// Waits for a YouTube broadcast to go live, then follows its chat until it ends. Nothing in here may
/// take the bot down: every failure is reported to the health dock and retried.
/// </summary>
public sealed class YouTubeHostedService(
    YouTubeApi api,
    YouTubeQuota quota,
    YouTubeChatSender sender,
    YouTubeEventRouter router,
    WatchTimeTracker watchTime,
    IHealthRegistry health,
    Logger log) : BackgroundService
{
    private static readonly TimeSpan OfflinePoll = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan BroadcastRecheck = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SubscriberPoll = TimeSpan.FromMinutes(2);

    // Every (re)connect is assumed to cost quota, so never open streams faster than this.
    private static readonly TimeSpan MinConnectInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LowQuotaConnectInterval = TimeSpan.FromSeconds(30);
    private const int LowQuota = 1_000;

    // The first page of a stream replays recent history. Anything from before we started may already
    // have been handled by the previous run, and counting a Super Chat twice is worse than missing one.
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly HashSet<string> _handled = [];
    private HashSet<string>? _knownSubscribers;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();

        try
        {
            if (!YouTubeSettings.Load().IsConfigured)
            {
                health.Report(HealthComponents.YouTube, HealthState.Unknown, "Not set up. Run Setup-YouTube.ps1, then restart the bot.");
                log.LogInfo("[YouTube] Not configured; skipping.");
                return;
            }
        }
        catch (Exception ex)
        {
            health.Report(HealthComponents.YouTube, HealthState.Down, "Settings/YouTube.json can't be read.");
            log.LogError($"[YouTube] Failed to read settings: {ex.Message}");
            return;
        }

        ReconnectBackoff backoff = new();
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                YouTubeBroadcast? live = await api.GetActiveBroadcastAsync(ct);
                if (live != null)
                {
                    await FollowBroadcastAsync(live, ct);
                    wait = MinConnectInterval;
                }
                else
                {
                    health.Report(HealthComponents.YouTube, HealthState.Ok, "Logged in, waiting for a live stream.");
                    wait = OfflinePoll;
                }
                // Only after a clean round: a chat that keeps refusing us must keep slowing down.
                backoff.Reset();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is YouTubeAuthException or YouTubeQuotaException)
            {
                health.Report(HealthComponents.YouTube, HealthState.Down, ex.Message);
                log.LogError($"[YouTube] {ex.Message}");
                wait = TimeSpan.FromMinutes(5);
            }
            catch (Exception ex)
            {
                wait = backoff.Next();
                health.Report(HealthComponents.YouTube, HealthState.Degraded, $"Retrying: {ex.Message}");
                log.LogError($"[YouTube] {ex.Message}; retrying in {wait.TotalSeconds:0}s");
            }
            finally
            {
                sender.SetLive(null);
            }

            try { await Task.Delay(wait, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task FollowBroadcastAsync(YouTubeBroadcast live, CancellationToken ct)
    {
        log.LogInfo($"[YouTube] Live: {live.Title}");
        watchTime.BeginStream(live.Id);
        sender.SetLive(live);

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task subscribers = WatchSubscribersAsync(stop.Token);
        try
        {
            await ReadChatAsync(live, ct);
        }
        finally
        {
            await stop.CancelAsync();
            await subscribers;
        }
        log.LogInfo("[YouTube] Stopped following the broadcast.");
    }

    private async Task ReadChatAsync(YouTubeBroadcast live, CancellationToken ct)
    {
        using GrpcChannel channel = GrpcChannel.ForAddress("https://youtube.googleapis.com");
        V3DataLiveChatMessageService.V3DataLiveChatMessageServiceClient client = new(channel);

        string? pageToken = null;
        int failures = 0;
        DateTimeOffset nextRecheck = DateTimeOffset.UtcNow + BroadcastRecheck;

        while (true)
        {
            // A broadcast can end without the chat saying so; don't burn quota on a dead stream.
            if (DateTimeOffset.UtcNow >= nextRecheck)
            {
                if ((await api.GetActiveBroadcastAsync(ct))?.Id != live.Id) return;
                nextRecheck = DateTimeOffset.UtcNow + BroadcastRecheck;
            }

            if (!quota.TrySpend(YouTubeQuota.ReadChatCost))
                throw new YouTubeQuotaException("Daily YouTube quota is used up; chat is off until 09:00 Dutch time.");

            DateTimeOffset connectedAt = DateTimeOffset.UtcNow;
            TimeSpan minimum = quota.Remaining < LowQuota ? LowQuotaConnectInterval : MinConnectInterval;
            try
            {
                LiveChatMessageListRequest request = new() { LiveChatId = live.LiveChatId };
                request.Part.AddRange(["id", "snippet", "authorDetails"]);
                if (pageToken != null) request.PageToken = pageToken;

                Metadata headers = new() { { "authorization", $"Bearer {await api.GetAccessTokenAsync(ct)}" } };
                using AsyncServerStreamingCall<LiveChatMessageListResponse> call =
                    client.StreamList(request, headers, DateTime.UtcNow.AddSeconds(60), ct);

                await foreach (LiveChatMessageListResponse page in call.ResponseStream.ReadAllAsync(ct))
                {
                    if (page.HasNextPageToken) pageToken = page.NextPageToken;
                    foreach (LiveChatMessage item in page.Items) Handle(item, ct);
                    ReportReading();
                    if (page.HasOfflineAt) return;
                }

                failures = 0;
                ReportReading();
            }
            catch (RpcException ex) when (!ct.IsCancellationRequested)
            {
                switch (ex.StatusCode)
                {
                    // The normal way for a quiet stream to end.
                    case StatusCode.DeadlineExceeded:
                        break;

                    // Chat ended or was switched off: look for a live broadcast again.
                    case StatusCode.NotFound or StatusCode.FailedPrecondition or StatusCode.PermissionDenied:
                        throw new InvalidOperationException($"Chat unavailable: {ex.Status.Detail}", ex);

                    case StatusCode.ResourceExhausted when ex.Status.Detail.Contains("quota", StringComparison.OrdinalIgnoreCase):
                        quota.MarkExhausted();
                        throw new YouTubeQuotaException("Daily YouTube quota is used up; chat is off until 09:00 Dutch time.");

                    default:
                        if (ex.StatusCode == StatusCode.Unauthenticated) api.InvalidateAccessToken();
                        // A page token that keeps failing may itself be the problem; _handled prevents repeats.
                        if (++failures >= 3) pageToken = null;
                        if (failures >= 6) throw;
                        minimum = TimeSpan.FromSeconds(Math.Max(minimum.TotalSeconds, Math.Pow(2, failures)));
                        health.Report(HealthComponents.YouTube, HealthState.Degraded, $"Reconnecting to chat ({ex.StatusCode}).");
                        log.LogWarning($"[YouTube] Chat stream failed: {ex.Status}");
                        break;
                }
            }

            TimeSpan pause = connectedAt + minimum - DateTimeOffset.UtcNow;
            if (pause > TimeSpan.Zero) await Task.Delay(pause, ct);
        }
    }

    private void Handle(LiveChatMessage item, CancellationToken ct)
    {
        if (item.Snippet == null || YouTubeMessageMapper.PublishedAt(item) < _startedAt) return;
        if (!_handled.Add(item.Id)) return;
        router.Dispatch(item, ct);
    }

    private void ReportReading()
    {
        int left = quota.Remaining;
        health.Report(HealthComponents.YouTube, left < LowQuota ? HealthState.Degraded : HealthState.Ok,
            $"Reading chat. About {left} of {YouTubeQuota.DailyLimit} API units left today.");
    }

    /// <summary>
    /// Only the unknown names ahead of the first known one are new. Further down, an unknown name is an
    /// old subscriber who moved up into the list because somebody else left.
    /// </summary>
    public static IReadOnlyList<YouTubeSubscriber> NewSubscribers(
        IReadOnlyList<YouTubeSubscriber> newestFirst, IReadOnlySet<string>? known) =>
        known == null ? [] : newestFirst.TakeWhile(s => !known.Contains(s.ChannelId)).ToList();

    // There is no live event for new subscribers, so compare the newest ones against the last look.
    private async Task WatchSubscribersAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                IReadOnlyList<YouTubeSubscriber> recent = await api.GetRecentSubscribersAsync(ct);
                IReadOnlyList<YouTubeSubscriber> fresh = NewSubscribers(recent, _knownSubscribers);
                (_knownSubscribers ??= []).UnionWith(recent.Select(s => s.ChannelId));
                foreach (YouTubeSubscriber s in fresh)
                    await sender.SendAsync($"Thanks for subscribing {s.Name}!", optional: false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning($"[YouTube] Subscriber check failed: {ex.Message}");
            }

            try { await Task.Delay(SubscriberPoll, ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}
