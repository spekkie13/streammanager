using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.Systems.Chat;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;

public interface IGiveawayCommandHandler
{
    Task<string> HandleEnterCommand(string userId, string username, ChatPlatform platform, CancellationToken ct);
    Task<string> HandleDrawCommand(string commandArgs, UserRole role, ChatPlatform platform, CancellationToken ct);
}
