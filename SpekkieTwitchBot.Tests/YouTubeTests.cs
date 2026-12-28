using System.Net;
using Moq;
using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Chat;
using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.BaseReview;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;
using SpekkieTwitchBot.Systems.Twitch.Models.Events;
using SpekkieTwitchBot.Systems.YouTube;
using SpekkieTwitchBot.Systems.YouTube.Grpc;
using MessageType = SpekkieTwitchBot.Systems.YouTube.Grpc.LiveChatMessageSnippet.Types.TypeWrapper.Types.Type;

namespace SpekkieTwitchBot.Tests;

public class YouTubeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yt-tests-").FullName;
    private readonly Logger _log = new Mock<Logger>(MockBehavior.Loose, null!).Object;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private YouTubeQuota Quota(TimeProvider? time = null) => new(_log, Path.Combine(_dir, "quota.json"), time);
    private WatchTimeTracker Tracker() => new(_log, Path.Combine(_dir, "watch.json"));

    private static LiveChatMessage Item(MessageType type, Action<LiveChatMessageSnippet>? fill = null,
        bool owner = false, bool mod = false, bool member = false)
    {
        LiveChatMessage m = new()
        {
            Id = "m1",
            Snippet = new LiveChatMessageSnippet { Type = type, PublishedAt = "2026-12-27T12:00:00Z" },
            AuthorDetails = new LiveChatMessageAuthorDetails
            {
                ChannelId = "UC1", DisplayName = "@alice",
                IsChatOwner = owner, IsChatModerator = mod, IsChatSponsor = member
            }
        };
        fill?.Invoke(m.Snippet);
        return m;
    }

    private static LiveChatMessage Text(string text, bool owner = false, bool mod = false, bool member = false) =>
        Item(MessageType.TextMessageEvent,
            s => s.TextMessageDetails = new LiveChatTextMessageDetails { MessageText = text }, owner, mod, member);

    private static ChatCommandReceived Cmd(string name, string args = "", bool member = false,
        UserRole role = UserRole.Viewer, ChatPlatform platform = ChatPlatform.YouTube) =>
        new("m1", "UC1", "alice", role, name, args, "") { Platform = platform, IsSubscriber = member };

    // ── Mapping ────────────────────────────────────────────────

    [Fact]
    public void ToCommand_SplitsArgumentsAndKeepsMembershipOfModerators()
    {
        ChatCommandReceived command = YouTubeMessageMapper.ToCommand(Text("!sr some song", mod: true, member: true))!;

        Assert.Equal(("sr", "some song", "alice"), (command.CommandText, command.ArgumentsAsString, command.Username));
        Assert.Equal(UserRole.Moderator, command.Role);
        Assert.True(command.IsSubscriber);
        Assert.Equal(ChatPlatform.YouTube, command.Platform);
        Assert.Null(YouTubeMessageMapper.ToCommand(Text("hello")));
    }

    [Fact]
    public void ToSub_CountsEachMembershipOnce()
    {
        Assert.Equal(SubKind.New, YouTubeMessageMapper.ToSub(Item(MessageType.NewSponsorEvent,
            s => s.NewSponsorDetails = new LiveChatNewSponsorDetails()))!.Kind);
        Assert.Null(YouTubeMessageMapper.ToSub(Item(MessageType.NewSponsorEvent,
            s => s.NewSponsorDetails = new LiveChatNewSponsorDetails { IsUpgrade = true })));

        SubHappened gift = YouTubeMessageMapper.ToSub(Item(MessageType.MembershipGiftingEvent,
            s => s.MembershipGiftingDetails = new LiveChatMembershipGiftingDetails { GiftMembershipsCount = 5 }))!;
        Assert.Equal((SubKind.CommunityGift, 5, "1000"), (gift.Kind, gift.GiftCount, gift.Tier));
        Assert.Null(YouTubeMessageMapper.ToSub(Item(MessageType.GiftMembershipReceivedEvent,
            s => s.GiftMembershipReceivedDetails = new LiveChatGiftMembershipReceivedDetails())));
    }

    [Fact]
    public void ToDonation_ConvertsMicros()
    {
        DonationHappened donation = YouTubeMessageMapper.ToDonation(Item(MessageType.SuperChatEvent,
            s => s.SuperChatDetails = new LiveChatSuperChatDetails { AmountMicros = 4_990_000, Currency = "USD" }))!;

        Assert.Equal((4.99m, "USD"), (donation.Amount, donation.Currency));
    }

    // ── Gateway ────────────────────────────────────────────────

    [Fact]
    public async Task Gateway_RepliesOnlyWhereTheMessageCameFrom()
    {
        Mock<ITwitchChat> twitch = new();
        Mock<IYouTubeChatSender> youTube = new();
        ChatGateway gateway = new(twitch.Object, youTube.Object);

        await gateway.ReplyAsync(ChatPlatform.YouTube, "m1", "alice", "hi");
        await gateway.ReplyAsync(ChatPlatform.YouTube, "m1", "alice", "@alice done");

        youTube.Verify(y => y.SendAsync("@alice hi", false, It.IsAny<CancellationToken>()), Times.Once);
        youTube.Verify(y => y.SendAsync("@alice done", false, It.IsAny<CancellationToken>()), Times.Once);
        twitch.VerifyNoOtherCalls();
    }

    // ── Quota ──────────────────────────────────────────────────

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Quota_KeepsReserveSurvivesRestartAndResetsAtMidnightPacific()
    {
        Clock clock = new(new DateTimeOffset(2026, 12, 27, 7, 0, 0, TimeSpan.Zero)); // 23:00 Pacific
        Assert.True(Quota(clock).TrySpend(9_000));

        YouTubeQuota restarted = Quota(clock);
        Assert.Equal(1_000, restarted.Remaining);
        Assert.False(restarted.TrySpend(20, reserve: 1_000));
        Assert.True(restarted.TrySpend(20));

        clock.Now = clock.Now.AddMinutes(90);
        Assert.Equal(YouTubeQuota.DailyLimit, restarted.Remaining);
    }

    // ── Sending ────────────────────────────────────────────────

    private sealed class FakeHttp(Func<HttpRequestMessage, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public readonly List<string> ApiBodies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "oauth2.googleapis.com" && request.RequestUri.AbsolutePath == "/token")
                return new HttpResponseMessage { Content = new StringContent("""{"access_token":"t","expires_in":3600}""") };
            if (request.Content != null) ApiBodies.Add(await request.Content.ReadAsStringAsync(ct));
            (HttpStatusCode status, string body) = answer(request);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    [Fact]
    public async Task Sender_IsSilentOfflineAndRecognisesItsOwnMessagesOnce()
    {
        FakeHttp http = new(_ => (HttpStatusCode.OK, "{}"));
        YouTubeQuota quota = Quota();
        YouTubeChatSender sender = new(new YouTubeApi(new HttpClient(http), quota, () => new YouTubeSettings()), quota, _log);

        await sender.SendAsync("nobody hears this", optional: false);
        Assert.Empty(http.ApiBodies);

        sender.SetLive(new YouTubeBroadcast("b", "chat1", "title"));
        await sender.SendAsync("hello", optional: false);

        Assert.Contains("\"liveChatId\":\"chat1\"", Assert.Single(http.ApiBodies));
        Assert.True(sender.IsOwnEcho("hello"));
        Assert.False(sender.IsOwnEcho("hello"));
        Assert.Equal(YouTubeQuota.DailyLimit - YouTubeQuota.SendCost, quota.Remaining);
    }

    [Fact]
    public async Task Api_QuotaExceeded_MarksTheDayAsSpent()
    {
        FakeHttp http = new(_ => (HttpStatusCode.Forbidden, """{"error":{"errors":[{"reason":"quotaExceeded"}]}}"""));
        YouTubeQuota quota = Quota();
        YouTubeApi api = new(new HttpClient(http), quota, () => new YouTubeSettings());

        await Assert.ThrowsAsync<YouTubeQuotaException>(() => api.GetActiveBroadcastAsync(CancellationToken.None));
        Assert.Equal(0, quota.Remaining);
    }

    [Fact]
    public async Task Euros_ConvertsKnownCurrenciesAndRefusesUnknownOnes()
    {
        FakeHttp http = new(_ => (HttpStatusCode.OK, """{"base":"EUR","rates":{"USD":1.25}}"""));
        EuroConverter euros = new(new HttpClient(http), _log);

        Assert.Equal(4m, await euros.ToEurosAsync(5m, "USD"));
        Assert.Equal(5m, await euros.ToEurosAsync(5m, "EUR"));
        Assert.Null(await euros.ToEurosAsync(5m, "XXX"));
    }

    // ── Watch time and rewards ─────────────────────────────────

    [Fact]
    public void WatchTime_SurvivesRestartButNotANewStream()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        WatchTimeTracker first = Tracker();
        first.BeginStream("a");
        first.Seen("UC1", now.AddMinutes(-20));
        first.Seen("UC1", now);

        WatchTimeTracker restarted = Tracker();
        restarted.BeginStream("a");
        Assert.Equal(20, restarted.WatchTime("UC1", now).TotalMinutes, 1);

        restarted.BeginStream("b");
        Assert.Equal(TimeSpan.Zero, restarted.WatchTime("UC1", now));
    }

    [Fact]
    public async Task BaseReview_NeedsWatchTimeThenAllowsOnePendingEntry()
    {
        WatchTimeTracker tracker = Tracker();
        tracker.BeginStream("a");
        BaseReviewQueueService queue = new(_log, Path.Combine(_dir, "queue.json"));
        RewardCommandHandler handler = new(tracker, queue, () => new YouTubeSettings());

        Assert.Contains("30 min to go", await handler.HandleBaseReviewCommand(Cmd("basereview", "link"), default));
        Assert.Empty(await queue.SnapshotAsync());

        tracker.Seen("UC1", DateTimeOffset.UtcNow.AddMinutes(-31));
        Assert.Contains("position 1 (member", await handler.HandleBaseReviewCommand(Cmd("basereview", "link", member: true), default));
        Assert.Contains("already", await handler.HandleBaseReviewCommand(Cmd("basereview", "other"), default));
        Assert.True(Assert.Single(await queue.SnapshotAsync()).IsSubscriber);
    }

    [Fact]
    public void CheckWatchTime_OnlyHoldsBackYouTubeViewers()
    {
        RewardCommandHandler handler = new(Tracker(), null!, () => new YouTubeSettings());

        Assert.NotNull(handler.CheckWatchTime(Cmd("SR")));
        Assert.Null(handler.CheckWatchTime(Cmd("sr", role: UserRole.Moderator)));
        Assert.Null(handler.CheckWatchTime(Cmd("sr", platform: ChatPlatform.Twitch)));
    }

    // ── Subscribers ────────────────────────────────────────────

    [Fact]
    public void NewSubscribers_IgnoresFirstLookAndOldOnesMovingUp()
    {
        static YouTubeSubscriber S(string id) => new(id, id);

        Assert.Empty(YouTubeHostedService.NewSubscribers([S("a")], null));
        IReadOnlyList<YouTubeSubscriber> fresh =
            YouTubeHostedService.NewSubscribers([S("new"), S("a"), S("old")], new HashSet<string> { "a", "b" });
        Assert.Equal("new", Assert.Single(fresh).ChannelId);
    }
}
