using Moq;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Overlay;
using SpekkieTwitchBot.Systems.Privacy;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.BaseReview;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Giveaway;
using SpekkieTwitchBot.Systems.Twitch.Models.BaseReview;
using SpekkieTwitchBot.Systems.Twitch.Models.Giveaway;
using SpekkieTwitchBot.Systems.YouTube;

namespace SpekkieTwitchBot.Tests;

public sealed class DataCleanupServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private static readonly DateTimeOffset Old = Now.AddDays(-31);
    private static readonly DateTimeOffset Recent = Now.AddDays(-29);

    private readonly string _dir = Directory.CreateTempSubdirectory("cleanup-").FullName;
    private readonly Logger _log = new Mock<Logger>(MockBehavior.Loose, null!).Object;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string PathOf(params string[] parts) => Path.Combine([_dir, .. parts]);

    private string Write(DateTimeOffset at, string text, params string[] parts)
    {
        string path = PathOf(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, at.UtcDateTime);
        return path;
    }

    private GiveawayService Giveaway() => new(_log, PathOf("Twitch", "giveaway-entries.json"));
    private BaseReviewQueueService Reviews() => new(_log, PathOf("Twitch", "base-review-queue.json"));
    private WatchTimeTracker WatchTime() => new(_log, PathOf("YouTube", "watch-time.json"));
    private ChatOverlayService Overlay() => new(new Mock<ITwitchAuthTokenProvider>().Object, _log);

    private Task Clean(GiveawayService? giveaway = null, BaseReviewQueueService? reviews = null,
        WatchTimeTracker? watchTime = null, ChatOverlayService? overlay = null) =>
        new DataCleanupService(giveaway ?? Giveaway(), reviews ?? Reviews(), watchTime ?? WatchTime(),
            overlay ?? Overlay(), _log, _dir).CleanAsync(Now);

    [Fact]
    public async Task GiveawayEntries_OnlyExpiredOnesGo_AlsoOnDisk()
    {
        GiveawayService service = Giveaway();
        await service.EnterAsync(new GiveawayEntry("1", "old", Old));
        await service.EnterAsync(new GiveawayEntry("2", "recent", Recent));

        await Clean(giveaway: service);

        (GiveawayEntry? winner, int remaining) = await Giveaway().DrawAsync();
        Assert.Equal("recent", winner?.UserName);
        Assert.Equal(0, remaining);
    }

    [Theory]
    [InlineData(31, false)]
    [InlineData(1, true)]
    public async Task GiveawayEntries_SavedWithoutDate_UseTheFileDate(int daysAgo, bool kept)
    {
        Write(Now.AddDays(-daysAgo), """[{ "userId": "1", "userName": "alice" }]""", "Twitch", "giveaway-entries.json");

        await Clean();

        Assert.Equal(kept, (await Giveaway().DrawAsync()).Winner != null);
    }

    [Fact]
    public async Task BaseReviewsAndWatchTimes_OnlyExpiredOnesGo()
    {
        BaseReviewQueueService reviews = Reviews();
        foreach ((string name, DateTimeOffset at) in new[] { ("old", Old), ("recent", Recent) })
            await reviews.EnqueueAsync(new BaseReviewEntry(name, name, "base", false, null, at, "", ""));
        WatchTimeTracker watchTime = WatchTime();
        watchTime.BeginStream("stream");
        watchTime.Seen("old", Old);
        watchTime.Seen("recent", Recent);

        await Clean(reviews: reviews, watchTime: watchTime);

        Assert.Equal("recent", Assert.Single(await Reviews().SnapshotAsync()).UserName);
        Assert.Equal(TimeSpan.Zero, WatchTime().WatchTime("old", Now));
        Assert.True(WatchTime().WatchTime("recent", Now) > TimeSpan.FromDays(28));
    }

    [Fact]
    public async Task Logs_ExpiredDaysAndAbandonedOldLogGo()
    {
        string expired = Write(Now, "x", "General", "Log", $"log-{Old:yyyy-MM-dd}.txt"); // name wins over file date
        string recent = Write(Old, "x", "General", "Log", $"log-{Recent:yyyy-MM-dd}.txt");
        string abandoned = Write(Old, "x", "General", "Log", "log.txt");

        await Clean();

        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(recent));
        Assert.False(File.Exists(abandoned));
    }

    [Fact]
    public async Task OldLog_IsKeptWhileItMayHoldRecentLines()
    {
        string log = Write(Recent, "x", "General", "Log", "log.txt");
        await Clean();
        Assert.True(File.Exists(log));
    }

    [Fact]
    public async Task NamesAndSavedChat_AreEmptiedWhenExpired_OtherFilesUntouched()
    {
        string sub = Write(Old, "alice", "Twitch", "LatestSubDisplay.txt");
        string follower = Write(Recent, "bob", "Twitch", "RecentFollower.txt");
        string totals = Write(Old, "42", "Twitch", "support-totals.json");
        string chat = Write(Old, """{ "messages": [{ "user": "alice" }] }""", "chat-state.json");

        await Clean();

        Assert.Equal("", File.ReadAllText(sub));
        Assert.Equal("bob", File.ReadAllText(follower));
        Assert.Equal("42", File.ReadAllText(totals));
        Assert.DoesNotContain("alice", File.ReadAllText(chat));
        Assert.Contains("\"messages\": []", File.ReadAllText(chat));
    }

    [Fact]
    public async Task LockedFile_DoesNotStopTheRest()
    {
        string locked = Write(Old, "alice", "Twitch", "LatestSubDisplay.txt");
        string log = Write(Old, "x", "General", "Log", "log.txt");
        await using FileStream hold = new(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        await Clean();

        Assert.False(File.Exists(log));
    }

    [Fact]
    public void ChatOverlay_KeepsRecentMessages()
    {
        ChatOverlayService overlay = Overlay();
        overlay.Append(new ChatMessageReceived("1", "1", "alice", "hi", null));

        Assert.Equal(0, overlay.RemoveOlderThan(DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal(1, overlay.RemoveOlderThan(DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.Empty(overlay.Snapshot());
    }
}
