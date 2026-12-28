using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;

/// <summary>Commands standing in for channel points, which YouTube doesn't have.</summary>
public interface IRewardCommandHandler
{
    /// <summary>The refusal if this YouTube viewer hasn't watched long enough; null when they may go ahead.</summary>
    string? CheckWatchTime(ChatCommandReceived command);
    Task<string> HandleBaseReviewCommand(ChatCommandReceived command, CancellationToken ct);
    string HandleHydrateCommand(ChatCommandReceived command);
}
