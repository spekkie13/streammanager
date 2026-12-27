using SpekkieClassLibrary.Twitch;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;

public interface IGiveawayCommandHandler
{
    Task<string> HandleEnterCommand(string userId, string username, CancellationToken ct);
    Task<string> HandleDrawCommand(string commandArgs, UserRole role, CancellationToken ct);
}
