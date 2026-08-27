using System.Diagnostics;

namespace SpotifyAuthService;

// What the Spotify desktop app on this machine looks like right now.
public sealed record LocalSpotifyState(bool Running, bool Playing, string Title)
{
    public static readonly LocalSpotifyState Unknown = new(false, false, "");
}

public interface ILocalSpotifyClientProbe
{
    LocalSpotifyState Probe();
}

// The bot runs on the same machine as the Spotify client, which gives it a signal the Web API does
// not have: the desktop app's window title. That is the only way to tell "the player is genuinely
// paused" (a normal 204) apart from "the player is playing but Spotify is not publishing it to
// Connect" — the private-session / stale-client state that silently blanked the overlay for two
// weeks. Diagnosis only: nothing here changes what the bot does, only what it reports.
public sealed class LocalSpotifyClientProbe : ILocalSpotifyClientProbe
{
    public LocalSpotifyState Probe()
    {
        // MainWindowTitle is Windows-only; elsewhere this degrades to "no opinion" and the caller
        // falls back to the plain idle message.
        if (!OperatingSystem.IsWindows()) return LocalSpotifyState.Unknown;

        try
        {
            Process[] processes = Process.GetProcessesByName("Spotify");
            try
            {
                // Spotify runs several helper processes; only the UI one carries a window title.
                string title = processes
                    .Select(p => SafeTitle(p))
                    .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? "";

                if (processes.Length == 0) return LocalSpotifyState.Unknown;

                return new LocalSpotifyState(true, IsPlayingTitle(title), title);
            }
            finally
            {
                foreach (Process p in processes) p.Dispose();
            }
        }
        catch (Exception)
        {
            // A probe is never worth failing a poll over.
            return LocalSpotifyState.Unknown;
        }
    }

    private static string SafeTitle(Process process)
    {
        try { return process.MainWindowTitle; }
        catch { return ""; }
    }

    // While a track plays the title is "<artist> - <track>"; when paused or idle it falls back to a
    // plain product name ("Spotify", "Spotify Premium", "Spotify Free"). Requiring the separator keeps
    // this conservative: an unrecognised format reads as "not playing", so the detector goes quiet
    // rather than claiming a fault that is not there.
    // Public so the rule itself is under test — a copy of it in the test project would drift.
    public static bool IsPlayingTitle(string title) =>
        !string.IsNullOrWhiteSpace(title) &&
        title.Contains(" - ", StringComparison.Ordinal) &&
        !title.StartsWith("Spotify", StringComparison.OrdinalIgnoreCase);
}
