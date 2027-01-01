using SpekkieClassLibrary.Twitch;
using SpekkieClassLibrary.Twitch.Commands;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Chat;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features;

public sealed class ChatCommandFeature(
    IChatGateway chat,
    ITextCommandHandler text,
    IGeneralCommandHandler general,
    ICommandPermissionService permissions,
    Logger log)
{
    public async Task OnCommandAsync(ChatCommandReceived e, CancellationToken cancellationToken = default)
    {
        string cmdText = (e.CommandText ?? "").Trim();
        if (cmdText.Length == 0) return;

        string command = "!" + cmdText.ToLowerInvariant();

        if (string.Equals(cmdText, "command", StringComparison.OrdinalIgnoreCase))
        {
            if (e.Role < UserRole.Moderator)
            {
                await ReplyAsync(e, "You don't have permission to manage commands.", cancellationToken);
                return;
            }

            string[] parts = (e.ArgumentsAsString ?? "")
                .Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);

            string action = parts.ElementAtOrDefault(0) ?? "";
            string commandName = parts.ElementAtOrDefault(1) ?? "";
            string replyMessage = parts.Length > 2 ? parts[2] : "";

            if (string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(commandName))
            {
                await ReplyAsync(
                    e,
                    "Usage: !command <add|remove|edit> <name> <reply>",
                    cancellationToken
                );
                return;
            }

            string adminReply = text.AddCommand(action, commandName, replyMessage);
            if (!string.IsNullOrWhiteSpace(adminReply))
                await ReplyAsync(e, adminReply, cancellationToken);

            return;
        }

        if (!permissions.IsAllowed(command, e.Role))
        {
            await ReplyAsync(e, $"You don't have permission to use {command}.", cancellationToken);
            return;
        }

        try
        {
            List<TextCommand> commands = text.GetTextCommands();
            string reply = commands.Any(x => string.Equals(x.Command, command, StringComparison.OrdinalIgnoreCase))
                ? text.HandleCommand(e)
                : await general.HandleCommand(e, cancellationToken);

            // Handlers return nothing when their feature is switched off in features.json.
            if (string.IsNullOrWhiteSpace(reply)) return;

            // Every YouTube message costs API quota; don't spend it on typos and other bots' commands.
            if (e.Platform == ChatPlatform.YouTube && reply == GeneralCommandHandler.UnknownCommand) return;

            await ReplyAsync(e, reply, cancellationToken);
        }
        catch (Exception ex)
        {
            log.LogError($"[Command] {command} threw: {ex.Message}");
            await ReplyAsync(e, $"Something went wrong executing {command}.", cancellationToken);
        }
    }

    private Task ReplyAsync(ChatCommandReceived e, string message, CancellationToken ct) =>
        chat.ReplyAsync(e.Platform, e.MessageId, e.Username, message, ct);
}