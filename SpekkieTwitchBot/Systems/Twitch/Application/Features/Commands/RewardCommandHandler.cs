using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.Systems.Chat;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.BaseReview;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;
using SpekkieTwitchBot.Systems.Twitch.Models.BaseReview;
using SpekkieTwitchBot.Systems.YouTube;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;

public class RewardCommandHandler(
    WatchTimeTracker watchTime,
    BaseReviewQueueService queue,
    Func<YouTubeSettings>? loadSettings = null) : IRewardCommandHandler
{
    private const string UseChannelPoints = "On Twitch you can redeem this with channel points!";

    // Read per use, like the command permissions, so the minimums can be changed mid-stream.
    private readonly Func<YouTubeSettings> _loadSettings = loadSettings ?? (() => YouTubeSettings.Load());

    public string? CheckWatchTime(ChatCommandReceived command)
    {
        if (command.Platform != ChatPlatform.YouTube || command.Role >= UserRole.Moderator) return null;

        string name = $"!{command.CommandText}";
        int required = _loadSettings().MinimumWatchMinutes
            .FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

        TimeSpan watched = watchTime.WatchTime(command.UserId, DateTimeOffset.UtcNow);
        if (watched >= TimeSpan.FromMinutes(required)) return null;

        int left = (int)Math.Ceiling(required - watched.TotalMinutes);
        return $"{name} unlocks {required} min after your first chat message this stream. {left} min to go!";
    }

    public async Task<string> HandleBaseReviewCommand(ChatCommandReceived command, CancellationToken ct)
    {
        if (command.Platform != ChatPlatform.YouTube) return UseChannelPoints;

        string input = (command.ArgumentsAsString ?? "").Trim();
        if (input.Length == 0) return "Usage: !basereview <base link or player tag>";
        if (CheckWatchTime(command) is { } refusal) return refusal;

        // Channel points limit themselves by cost; a free command needs its own brake.
        if ((await queue.SnapshotAsync(ct)).Any(e => e.UserId == command.UserId))
            return "You already have a base in the review queue.";

        int position = await queue.EnqueueAsync(new BaseReviewEntry(
            UserId: command.UserId,
            UserName: command.Username,
            Input: input,
            IsSubscriber: command.IsSubscriber,
            Tier: command.IsSubscriber ? "1000" : null,
            RedeemedAt: DateTimeOffset.UtcNow,
            RedemptionId: "",
            RewardId: ""), ct);

        string priority = command.IsSubscriber ? " (member priority ⭐)" : "";
        return $"Your base was added to the review queue at position {position}{priority}!";
    }

    public string HandleHydrateCommand(ChatCommandReceived command) =>
        command.Platform != ChatPlatform.YouTube
            ? UseChannelPoints
            : CheckWatchTime(command) ?? "Hydrate! Take a sip, Spekkie 💧";
}
