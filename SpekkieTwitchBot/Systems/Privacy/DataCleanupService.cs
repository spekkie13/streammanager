using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using SpekkieClassLibrary.Overlay;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.Common;
using SpekkieTwitchBot.Systems.Overlay;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.BaseReview;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Giveaway;
using SpekkieTwitchBot.Systems.YouTube;

namespace SpekkieTwitchBot.Systems.Privacy;

/// <summary>
/// Deletes stored viewer data after 30 days, as promised in Website/privacy.html; keep the two in sync.
/// Anything new that writes viewer data to disk belongs in here too.
/// </summary>
public sealed class DataCleanupService(
    GiveawayService giveaway,
    BaseReviewQueueService baseReviews,
    WatchTimeTracker watchTime,
    ChatOverlayService chatOverlay,
    Logger log,
    string? outputDir = null) : BackgroundService
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    // These hold only the latest name and are replaced as a whole, so the file's age is the data's age.
    private static readonly string[] LatestNameFiles =
        ["RecentFollower.txt", "RecentSub.txt", "RecentSubscriber.txt", "LatestSubDisplay.txt", "latestactivity.html"];

    private readonly string _outputDir = outputDir ?? Path.Combine(BotPaths.BaseDir, "Output");

    // The first pass finishes before the other services start, so none of them load expired names.
    public override async Task StartAsync(CancellationToken ct)
    {
        await CleanAsync(DateTimeOffset.Now, ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await CleanAsync(DateTimeOffset.Now, ct);
        }
        catch (OperationCanceledException) { }
    }

    internal async Task CleanAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        DateTimeOffset cutoff = now - Retention;

        await Try("giveaway entries", () => giveaway.RemoveOlderThanAsync(cutoff, ct));
        await Try("base reviews", () => baseReviews.RemoveOlderThanAsync(cutoff, ct));
        await Try("first-message times", () => Task.FromResult(watchTime.RemoveOlderThan(cutoff)));
        await Try("chat messages", () => Task.FromResult(chatOverlay.RemoveOlderThan(cutoff)));
        await Try("saved chat", () => Task.FromResult(ClearSavedChat(cutoff)));
        await Try("latest supporters", () => Task.FromResult(ClearLatestNames(cutoff)));
        await Try("log files", () => Task.FromResult(DeleteLogs(cutoff)));
    }

    // One locked file must not keep the rest from being cleaned, or stop the bot from starting.
    private async Task Try(string what, Func<Task<int>> clean)
    {
        try
        {
            int removed = await clean();
            if (removed > 0) log.LogInfo($"[Cleanup] Deleted {removed} {what} older than {Retention.Days} days.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.LogError($"[Cleanup] Failed to clean {what}: {ex.Message}");
        }
    }

    // What a previous run left behind; the overlay only rewrites this file when somebody chats.
    private int ClearSavedChat(DateTimeOffset cutoff)
    {
        FileInfo file = new(Path.Combine(_outputDir, "chat-state.json"));
        if (!IsExpired(file, cutoff)) return 0;

        ChatOverlayState empty = new()
        {
            UpdatedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        };
        File.WriteAllText(file.FullName, JsonSerializer.Serialize(empty, OverlayJson.Options));
        return 1;
    }

    // Emptied rather than deleted: OBS sources and the startup code expect these files to exist.
    private int ClearLatestNames(DateTimeOffset cutoff)
    {
        int cleared = 0;
        foreach (string name in LatestNameFiles)
        {
            FileInfo file = new(Path.Combine(_outputDir, "Twitch", name));
            if (!IsExpired(file, cutoff)) continue;
            File.WriteAllText(file.FullName, "");
            cleared++;
        }
        return cleared;
    }

    private int DeleteLogs(DateTimeOffset cutoff)
    {
        DirectoryInfo dir = new(Path.Combine(_outputDir, "General", "Log"));
        if (!dir.Exists) return 0;

        int deleted = 0;
        foreach (FileInfo file in dir.GetFiles("log*.txt"))
        {
            // Dated files go by their name. The old undated log.txt is no longer written to, so its
            // last write says when its newest line was added.
            bool expired = DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "'log-'yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day)
                ? day <= cutoff.Date
                : file.LastWriteTimeUtc < cutoff.UtcDateTime;
            if (!expired) continue;

            file.Delete();
            deleted++;
        }
        return deleted;
    }

    private static bool IsExpired(FileInfo file, DateTimeOffset cutoff) =>
        file.Exists && file.Length > 0 && file.LastWriteTimeUtc < cutoff.UtcDateTime;
}
