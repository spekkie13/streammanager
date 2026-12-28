using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.General.FileHandling.General;
using SpekkieTwitchBot.General.FileHandling.Twitch.Interface;
using SpekkieTwitchBot.Systems.Chat;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;

public class GeneralCommandHandler(
    GeneralFileReader generalFileReader,
    GeneralFileWriter generalFileWriter,
    ITextCommandHandler textCommandHandler,
    ISpotifyCommandHandler spotifyCommandHandler,
    IObsCommandHandler obsCommandHandler,
    ITimerCommandHandler timerCommandHandler,
    ITwitchCommandHandler twitchCommandHandler,
    IClashCommandHandler clashCommandHandler,
    IAfkCommandHandler afkCommandHandler,
    IGiveawayCommandHandler giveawayCommandHandler,
    IRewardCommandHandler rewardCommandHandler,
    ITwitchFileReader twitchFileReader)
    : IGeneralCommandHandler
{
    public const string UnknownCommand = "Unknown command";

    public async Task<string> HandleCommand(ChatCommandReceived command, CancellationToken ct)
    {
        string username = command.Username;
        string commandText = $"!{command.CommandText}";
        string commandArgs = command.ArgumentsAsString ?? "";

        Dictionary<string, Func<CancellationToken, Task<string>>> commandHandlers = null!;
        commandHandlers = new Dictionary<string, Func<CancellationToken, Task<string>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["!commands"] = _ => Task.FromResult(HandleCommandsCommand()),
            ["!afgeleid"] = _ => Task.FromResult(HandleAfgeleidCommand()),

            ["!song"]        = spotifyCommandHandler.HandleGetCurrentSongCommand,
            ["!playlist"]    = spotifyCommandHandler.HandleGetCurrentPlaylistCommand,
            ["!pausemusic"]  = spotifyCommandHandler.HandlePauseMusicCommand,
            ["!resumemusic"] = spotifyCommandHandler.HandleResumeMusicCommand,
            ["!next"]       = spotifyCommandHandler.HandleNextSongCommand,
            ["!prev"]       = spotifyCommandHandler.HandlePrevSongCommand,
            ["!queue"]      = spotifyCommandHandler.HandleGetQueueCommand,
            ["!sr"]         = t => rewardCommandHandler.CheckWatchTime(command) is { } refusal
                ? Task.FromResult(refusal)
                : spotifyCommandHandler.HandleSongRequestCommand(commandArgs, command.UserId, username, t),
            ["!playsong"]   = t => BroadcasterOnly(owner => spotifyCommandHandler.HandlePlaySpecificSongCommand(commandArgs, username, t, owner)),
            ["!spotifyhealth"] = t => BroadcasterOnly(owner => spotifyCommandHandler.HandleSpotifyHealthCommand(username, t, owner)),

            ["!createredemption"] = _ => twitchCommandHandler.HandleCreateRedemptionCommand(commandArgs),
            ["!uptime"]           = twitchCommandHandler.HandleUptimeCommand,
            ["!clip"]             = twitchCommandHandler.HandleClipCommand,
            ["!so"]               = t => twitchCommandHandler.HandleShoutoutCommand(commandArgs, t),
            ["!subso"]            = t => twitchCommandHandler.HandleSubShoutoutCommand(commandArgs, t),
            ["!nextbase"]         = twitchCommandHandler.HandleNextBaseCommand,
            ["!basequeue"]        = twitchCommandHandler.HandleBaseQueueCommand,

            ["!setscene"]        = _ => Task.FromResult(obsCommandHandler.HandleSetSceneCommand(commandArgs)),
            ["!mutemic"]         = _ => Task.FromResult(obsCommandHandler.HandleSetInputMute("microphone")),
            ["!mutemusic"]       = _ => Task.FromResult(obsCommandHandler.HandleSetInputMute("spotify")),
            ["!standardvolumes"] = _ => Task.FromResult(obsCommandHandler.HandleSetStandardVolumes()),
            ["!volumezero"]      = _ => Task.FromResult(obsCommandHandler.HandleVolumeZero()),

            ["!pausetimer"] = ct => timerCommandHandler.HandlePauseTimerCommand(ct),
            ["!starttimer"] = ct => timerCommandHandler.HandleStartTimerCommand(ct),
            ["!addtime"]    = _ => Task.FromResult(timerCommandHandler.HandleAddTimeToTimerCommand(commandArgs)),
            ["!settime"]    = _ => Task.FromResult(timerCommandHandler.HandleSetTimeOnTimerCommand(commandArgs)),
            ["!marathon"]   = _ => timerCommandHandler.HandleMarathonCommand(commandArgs),
            ["!afk"]        = afkCommandHandler.HandleAfkCommand,
            ["!back"]       = afkCommandHandler.HandleBackCommand,

            ["!war"]          = _ => Task.FromResult(clashCommandHandler.HandleSetWarStatsCommand(commandArgs)),

            ["!giveaway"] = t => giveawayCommandHandler.HandleEnterCommand(command.UserId, username, command.Platform, t),
            ["!enter"]    = t => giveawayCommandHandler.HandleEnterCommand(command.UserId, username, command.Platform, t),
            ["!draw"]     = t => giveawayCommandHandler.HandleDrawCommand(commandArgs, command.Role, command.Platform, t),

            ["!basereview"] = t => rewardCommandHandler.HandleBaseReviewCommand(command, t),
            ["!hydrate"]    = _ => Task.FromResult(rewardCommandHandler.HandleHydrateCommand(command)),

            ["!subgoal"] = HandleSubGoalCommand,
            ["!subdoel"] = HandleSubGoalCommand,
        };

        if (!commandHandlers.TryGetValue(commandText, out Func<CancellationToken, Task<string>>? handler))
            return UnknownCommand;

        return await handler(ct).ConfigureAwait(false);

        // The handlers recognise the broadcaster by name. That's safe on Twitch, where names are unique,
        // but anyone can take any display name on YouTube, so there only the channel owner flag counts.
        Task<string> BroadcasterOnly(Func<bool, Task<string>> run)
        {
            if (command.Platform != ChatPlatform.YouTube) return run(false);
            return command.Role == UserRole.Broadcaster
                ? run(true)
                : Task.FromResult("This command is only available for the broadcaster.");
        }

        string HandleCommandsCommand()
        {
            List<string> all = textCommandHandler.GetTextCommands()
                .Select(x => x.Command ?? "")
                .Concat(commandHandlers.Keys)
                .ToList();
            return $"The following commands are available on this channel: {string.Join(", ", all)}";
        }
    }

    private async Task<string> HandleSubGoalCommand(CancellationToken ct)
    {
        StreamGoalsConfig? config = await twitchFileReader.ReadGoalsConfigAsync();
        if (config == null) return "No sub goal configured.";
        SubGoalConfig sub = config.SubGoal;
        SubGoalTier? next = sub.NextTier;
        if (next == null)
            return $"All sub goals reached — {sub.CurrentAmount} subs! 🎉 | Alle sub doelen behaald — {sub.CurrentAmount} subs! 🎉";

        int daysRemaining = Math.Max(0, sub.EndDate.DayNumber - DateOnly.FromDateTime(DateTime.Today).DayNumber);
        return $"Sub goal: {sub.CurrentAmount}/{next.Goal} subs before {sub.EndDate:MMM d} ({daysRemaining} days left) — Reward: {next.RewardEn} " +
               $"| Sub doel: {sub.CurrentAmount}/{next.Goal} subs voor {sub.EndDate:d MMM} ({daysRemaining} dagen over) — Beloning: {next.RewardNl}";
    }

    private string HandleAfgeleidCommand()
    {
        string afgeleidtext = generalFileReader.ReadAfgeleidCounter();
        if (!int.TryParse(afgeleidtext, out int afgeleid))
            afgeleid = 0;
        afgeleid++;
        generalFileWriter.WriteAfgeleidCounter(afgeleid.ToString());
        return $"Spekkie is {afgeleid}x afgeleid geweest";
    }
}