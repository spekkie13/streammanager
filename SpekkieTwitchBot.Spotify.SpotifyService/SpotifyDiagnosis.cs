namespace SpotifyAuthService;

// One line of streamer-facing status, plus whatever belongs in the log.
public sealed record SpotifyHealthReport(bool Healthy, string Headline, string Detail, string? Error = null, string? Info = null);

// Pure mapping from "what Spotify said" + "what the local app looks like" to a diagnosis. Kept out of
// the BackgroundService so the interesting branch — playing locally but invisible to the API — can be
// tested without a host, a timer, or a real Spotify process.
public static class SpotifyDiagnosis
{
    public static SpotifyHealthReport Evaluate(NowPlayingResult nowPlaying, LocalSpotifyState local) =>
        nowPlaying.Status switch
        {
            NowPlayingStatus.Playing => new SpotifyHealthReport(
                true, "Spotify OK", $"Now playing: {nowPlaying.Display}"),

            NowPlayingStatus.Unavailable => new SpotifyHealthReport(
                false,
                "Spotify unreachable",
                "The bot could not read playback from Spotify. The overlay is showing the last known " +
                "track. See the log for the status code.",
                Error: "[SPOTIFY-HOST] now-playing unavailable — keeping the last known track on the overlay."),

            // Spotify says nothing is playing while the desktop app on this machine plainly is. That is
            // the private-session / stale-Connect state: indistinguishable from idle over the API alone,
            // and the reason the overlay sat blank for two weeks with nothing in the log to explain it.
            _ when local.Playing => new SpotifyHealthReport(
                false,
                "Spotify not visible to the bot",
                $"The app is playing \"{local.Title}\" on this PC, but Spotify's API reports nothing. " +
                "Turn OFF Private session in the profile menu, then fully quit and relaunch Spotify.",
                Error: $"[SPOTIFY-HOST] Spotify is playing \"{local.Title}\" on this PC but the API reports " +
                       "nothing. The desktop app is not publishing to Spotify Connect: turn OFF Private " +
                       "session (profile menu), then fully quit and relaunch Spotify. The overlay stays " +
                       "blank until then."),

            _ => new SpotifyHealthReport(
                true,
                "Nothing playing",
                "Spotify is idle. The overlay is intentionally blank.",
                Info: "[SPOTIFY-HOST] nothing playing (no active Spotify device) — overlay cleared.")
        };
}
