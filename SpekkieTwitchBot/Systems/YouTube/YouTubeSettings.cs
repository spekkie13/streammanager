using Newtonsoft.Json;
using SpekkieTwitchBot.General.FileHandling.Common;

namespace SpekkieTwitchBot.Systems.YouTube;

/// <summary>Contents of <c>Settings/YouTube.json</c>, created by <c>Tools/Setup-YouTube.ps1</c>.</summary>
public sealed class YouTubeSettings
{
    private static readonly string FilePath = Path.Combine(BotPaths.BaseDir, "Settings", "YouTube.json");

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? RefreshToken { get; set; }

    /// <summary>Minutes a viewer must have been around before a command works, keyed by command.</summary>
    public Dictionary<string, int> MinimumWatchMinutes { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["!sr"] = 15,
        ["!basereview"] = 30,
        ["!hydrate"] = 10
    };

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) &&
        !string.IsNullOrWhiteSpace(RefreshToken);

    public static YouTubeSettings Load(string? path = null)
    {
        path ??= FilePath;
        if (!File.Exists(path)) return new YouTubeSettings();

        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader sr = new(fs);
        return JsonConvert.DeserializeObject<YouTubeSettings>(sr.ReadToEnd()) ?? new YouTubeSettings();
    }
}
