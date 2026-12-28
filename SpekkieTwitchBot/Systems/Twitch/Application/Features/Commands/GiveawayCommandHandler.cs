using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Giveaway;
using SpekkieTwitchBot.Systems.Twitch.Models.Giveaway;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;

public class GiveawayCommandHandler(GiveawayService giveaway) : IGiveawayCommandHandler
{
    public async Task<string> HandleEnterCommand(string userId, string username, CancellationToken ct)
    {
        (bool added, int count) = await giveaway.EnterAsync(new GiveawayEntry(userId, username, DateTimeOffset.UtcNow), ct);
        return added
            ? $"You're in the giveaway! Entries: {count} | Je doet mee met de giveaway! Deelnemers: {count}"
            : "You've already entered the giveaway. | Je doet al mee met de giveaway.";
    }

    public async Task<string> HandleDrawCommand(string commandArgs, UserRole role, CancellationToken ct)
    {
        // Enforced here so CommandPermissions.json can never open the draw to everyone.
        if (role < UserRole.Moderator)
            return "Only moderators can draw a giveaway winner.";

        string action = commandArgs.Trim();
        if (action.Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            await giveaway.ClearAsync(ct);
            return "Giveaway entries cleared.";
        }

        // Don't let a typo such as "!draw claer" pick a winner.
        if (action.Length > 0)
            return "Usage: !draw to pick a winner, !draw clear to empty the entries.";

        (GiveawayEntry? winner, int remaining) = await giveaway.DrawAsync(ct);
        if (winner == null)
            return "Nobody has entered the giveaway yet. | Er doet nog niemand mee met de giveaway.";

        string leftover = remaining > 0
            ? $" ({remaining} entries left: !draw to draw again, !draw clear to start fresh)"
            : "";
        return $"🎉 Congratulations @{winner.UserName}, you won the giveaway! " +
               $"| Gefeliciteerd @{winner.UserName}, je hebt de giveaway gewonnen! 🎉{leftover}";
    }
}
