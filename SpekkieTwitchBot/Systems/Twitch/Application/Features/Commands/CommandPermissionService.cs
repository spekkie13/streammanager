using Newtonsoft.Json;
using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.General.FileHandling.Common;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;

/// <summary>
/// Settings/CommandPermissions.json overrides <see cref="Defaults"/> per command. A command in neither is open to
/// everyone. The file is read on every use, so edits apply without a restart.
/// </summary>
public class CommandPermissionService : ICommandPermissionService
{
    private static readonly Dictionary<string, UserRole> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["!setscene"]        = UserRole.Moderator,
        ["!mutemic"]         = UserRole.Moderator,
        ["!mutemusic"]       = UserRole.Moderator,
        ["!standardvolumes"] = UserRole.Moderator,
        ["!volumezero"]      = UserRole.Moderator,
        ["!war"]             = UserRole.Moderator,

        ["!afk"]        = UserRole.Moderator,
        ["!back"]       = UserRole.Moderator,
        ["!addtime"]    = UserRole.Moderator,
        ["!settime"]    = UserRole.Moderator,
        ["!pausetimer"] = UserRole.Moderator,
        ["!starttimer"] = UserRole.Moderator,
        ["!marathon"]   = UserRole.Moderator,

        ["!next"]        = UserRole.Moderator,
        ["!prev"]        = UserRole.Moderator,
        ["!pausemusic"]  = UserRole.Moderator,
        ["!resumemusic"] = UserRole.Moderator,

        ["!nextbase"]         = UserRole.Moderator,
        ["!so"]               = UserRole.Moderator,
        ["!subso"]            = UserRole.Moderator,
        ["!createredemption"] = UserRole.Broadcaster,
    };

    private readonly string _filePath;

    public CommandPermissionService()
        : this(Path.Combine(BotPaths.BaseDir, "Settings", "CommandPermissions.json"))
    {
    }

    internal CommandPermissionService(string filePath) => _filePath = filePath;

    public bool IsAllowed(string command, UserRole userRole) => userRole >= RequiredRole(command);

    private UserRole RequiredRole(string command)
    {
        bool hasDefault = Defaults.TryGetValue(command, out UserRole defaultRole);

        if (!LoadOverrides().TryGetValue(command, out string? configured))
            return hasDefault ? defaultRole : UserRole.Viewer;

        if (Enum.TryParse(configured, ignoreCase: true, out UserRole role) && Enum.IsDefined(role))
            return role;

        // Someone meant to restrict this command but misspelled the role, so don't leave it open.
        return hasDefault ? defaultRole : UserRole.Moderator;
    }

    private Dictionary<string, string> LoadOverrides()
    {
        try
        {
            using FileStream fs = new(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using StreamReader sr = new(fs);

            CommandPermissionsConfig? config =
                JsonConvert.DeserializeObject<CommandPermissionsConfig>(sr.ReadToEnd());
            return config?.Permissions ?? Empty();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return Empty(); // missing, locked or broken file: the defaults still apply
        }
    }

    private static Dictionary<string, string> Empty() => new(StringComparer.OrdinalIgnoreCase);

    private sealed class CommandPermissionsConfig
    {
        [JsonProperty("Permissions")]
        public Dictionary<string, string> Permissions { get; set; } = Empty();
    }
}
