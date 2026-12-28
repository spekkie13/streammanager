namespace SpekkieTwitchBot.Systems.Twitch.Models.Giveaway;

/// <summary>A single viewer taking part in the current giveaway.</summary>
public sealed record GiveawayEntry(string UserId, string UserName, DateTimeOffset EnteredAt = default);
