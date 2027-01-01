using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Chat;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Giveaway;
using SpekkieTwitchBot.Systems.Twitch.Models.Giveaway;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;

public class GiveawayCommandHandler(GiveawayService giveaway, IChatGateway chat, IFeatureFlagService featureFlags, Logger log) : IGiveawayCommandHandler
{
    public async Task<string> HandleEnterCommand(string userId, string username, ChatPlatform platform, CancellationToken ct)
    {
        if (!featureFlags.IsEnabled("Giveaway")) return "";

        (bool added, int count) = await giveaway.EnterAsync(new GiveawayEntry(userId, username, DateTimeOffset.UtcNow), ct);

        // Not repeated in the other chat: anyone could burn through the YouTube quota by spamming !enter.
        if (!added)
            return "You've already entered the giveaway. | Je doet al mee met de giveaway.";

        // Optional, so a rush of entries can't use up the quota needed to announce the winner.
        await PostInOtherChatAsync(platform,
            $"🎁 {username} entered the giveaway! Entries: {count} | {username} doet mee met de giveaway! Deelnemers: {count}",
            optional: true, ct);
        return $"You're in the giveaway! Entries: {count} | Je doet mee met de giveaway! Deelnemers: {count}";
    }

    public async Task<string> HandleDrawCommand(string commandArgs, UserRole role, ChatPlatform platform, CancellationToken ct)
    {
        if (!featureFlags.IsEnabled("Giveaway")) return "";

        // Enforced here so CommandPermissions.json can never open the draw to everyone.
        if (role < UserRole.Moderator)
            return "Only moderators can draw a giveaway winner.";

        string action = commandArgs.Trim();
        if (action.Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            await giveaway.ClearAsync(ct);
            const string cleared = "Giveaway entries cleared. | De deelnemerslijst van de giveaway is geleegd.";
            await PostInOtherChatAsync(platform, cleared, optional: false, ct);
            return cleared;
        }

        // Don't let a typo such as "!draw claer" pick a winner.
        if (action.Length > 0)
            return "Usage: !draw to pick a winner, !draw clear to empty the entries.";

        (GiveawayEntry? winner, int remaining) = await giveaway.DrawAsync(ct);
        if (winner == null)
        {
            const string empty = "Nobody has entered the giveaway yet. | Er doet nog niemand mee met de giveaway.";
            await PostInOtherChatAsync(platform, empty, optional: false, ct);
            return empty;
        }

        string leftover = remaining > 0
            ? $" ({remaining} entries left: !draw to draw again, !draw clear to start fresh)"
            : "";
        string announcement = $"🎉 Congratulations @{winner.UserName}, you won the giveaway! " +
                              $"| Gefeliciteerd @{winner.UserName}, je hebt de giveaway gewonnen! 🎉";
        await PostInOtherChatAsync(platform, announcement, optional: false, ct);
        return announcement + leftover;
    }

    // One giveaway runs across both platforms, so each chat should see what happens in the other.
    private async Task PostInOtherChatAsync(ChatPlatform origin, string message, bool optional, CancellationToken ct)
    {
        ChatPlatform other = origin == ChatPlatform.Twitch ? ChatPlatform.YouTube : ChatPlatform.Twitch;
        try
        {
            await chat.SendAsync(other, message, ct, optional);
        }
        catch (Exception ex)
        {
            // The entry or draw has already happened, so the reply to the command must still go out.
            log.LogError($"[Giveaway] Failed to post on {other}: {ex.Message}");
        }
    }
}
