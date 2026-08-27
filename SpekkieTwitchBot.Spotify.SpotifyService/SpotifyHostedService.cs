using Microsoft.Extensions.Hosting;
using SpekkieClassLibrary.Health;
using SpekkieClassLibrary.Spotify.Song;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.General;
using SpekkieTwitchBot.General.FileHandling.Spotify;

namespace SpotifyAuthService;

public sealed class SpotifyHostedService : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    // Nothing to retry while waiting on a human — just tick slowly enough to notice the re-auth.
    private static readonly TimeSpan ReauthPollDelay = TimeSpan.FromMinutes(1);

    private readonly SpotifyService _Spotify;
    private readonly SpotifyFileWriter _SpotifyFileWriter;
    private readonly ILocalSpotifyClientProbe _LocalProbe;
    private readonly IHealthRegistry _Health;
    private readonly Logger _Logger;
    private bool _FailureLogged;
    private bool _ReauthLogged;
    // Whatever Report() last said. Comparing headlines is what keeps a long idle stretch to one log
    // line instead of one per poll.
    private string _LastHeadline = "";

    public SpotifyHostedService(
        SpotifyService spotify,
        SpotifyFileWriter spotifyFileWriter,
        SpotifyFileSetup spotifyFileSetup,
        ILocalSpotifyClientProbe localProbe,
        IHealthRegistry health,
        Logger logger)
    {
        _Spotify = spotify;
        _SpotifyFileWriter = spotifyFileWriter;
        _LocalProbe = localProbe;
        _Health = health;
        _Logger = logger;
        _ = spotifyFileSetup; // resolved to run file setup on boot
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // kleine delay zodat alles netjes opstart
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                // A single bad tick (expired auth, Spotify hiccup) used to throw straight out of
                // ExecuteAsync and kill the BackgroundService for the rest of the session — now-playing
                // stayed dead until a restart. Each tick is isolated so the loop survives.
                int durationLeft;
                try
                {
                    durationLeft = await TickAsync(stoppingToken).ConfigureAwait(false);
                    _FailureLogged = false;
                    _ReauthLogged = false;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Auth.SpotifyAuthException ex) when (ex.RequiresReauthorization)
                {
                    // CustomSpotifyHttpClient already logged the actionable instructions once, and it
                    // stops issuing token requests until Spotify.json changes — so keep looping (that
                    // is what notices the fix) but stay quiet and cheap in the meantime.
                    if (!_ReauthLogged)
                    {
                        _ReauthLogged = true;
                        _Logger.LogError("[SPOTIFY-HOST] now-playing paused until Spotify is re-authorized.");
                    }

                    ReportHealth(false, "Spotify re-authorization required",
                        "The refresh token is no longer valid and retrying cannot fix it. Run " +
                        "SpekkieTwitchBot.Spotify.SpotifyService/Tools/Reauth-Spotify.ps1 — the new token is " +
                        "picked up automatically, no restart needed.");

                    durationLeft = (int)ReauthPollDelay.TotalMilliseconds;
                }
                catch (Exception ex)
                {
                    // Log the first failure of a streak only; the underlying auth layer already backs off.
                    if (!_FailureLogged)
                    {
                        _FailureLogged = true;
                        _Logger.LogError("[SPOTIFY-HOST] tick failed, retrying: " + ex.Message);
                    }

                    durationLeft = (int)RetryDelay.TotalMilliseconds;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(durationLeft), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _Logger.LogInfo("[SPOTIFY-HOST] canceled.");
        }
        catch (Exception ex)
        {
            _Logger.LogError("[SPOTIFY-HOST] error: " + ex);
        }

        Probe.Log("SpotifyHostedService ExecuteAsync END");
    }

    // Runs one poll and returns how long to wait before the next one (roughly the remaining track time).
    private async Task<int> TickAsync(CancellationToken stoppingToken)
    {
        PlaybackSnapshot snapshot = await _Spotify.GetCurrentPlayableAsync(stoppingToken).ConfigureAwait(false);
        NowPlayingResult nowPlaying = snapshot.ToNowPlaying();

        // A failed lookup says nothing about what is playing, so leave the overlay showing the last
        // known track instead of blanking it. Blanking on failure is what made a rate limit or an
        // outage look identical to an idle player.
        if (snapshot.Status == NowPlayingStatus.Unavailable)
        {
            Report(nowPlaying, LocalSpotifyState.Unknown);
            return (int)RetryDelay.TotalMilliseconds;
        }

        FullTrack? song = snapshot.Track;

        // album art -> file
        byte[]? artBytes = await _Spotify.GetCurrentAlbumArtBytesAsync(snapshot.Playable, stoppingToken).ConfigureAwait(false);
        if (artBytes is { Length: > 0 })
            _SpotifyFileWriter.WriteCurrentSongImage(artBytes);

        // wacht ongeveer tot track klaar is (maar met safety clamp)
        int durationLeft = (song?.DurationMs ?? 10000) - (snapshot.Playable?.ProgressMs ?? 0);
        durationLeft = Math.Clamp(durationLeft, 2_000, 60_000); // min 2s, max 60s (voorkomt idiote delays)

        // now playing -> file
        _SpotifyFileWriter.WriteSongFile(nowPlaying.Title, nowPlaying.Artist);
        _SpotifyFileWriter.WriteNowPlayingHtml(nowPlaying.Title, nowPlaying.Artist, durationLeft + 1000);

        // Only consult the local app when Spotify claims nothing is playing — that is the only case
        // the two can disagree about, and the probe costs a process enumeration.
        Report(nowPlaying, nowPlaying.IsPlaying ? LocalSpotifyState.Unknown : _LocalProbe.Probe());

        return durationLeft;
    }

    private void Report(NowPlayingResult nowPlaying, LocalSpotifyState local)
    {
        SpotifyHealthReport report = SpotifyDiagnosis.Evaluate(nowPlaying, local);

        // Each state persists for as long as it lasts, so log the transition rather than the state —
        // otherwise a quiet evening fills the log with identical lines.
        if (report.Headline != _LastHeadline)
        {
            _LastHeadline = report.Headline;
            if (report.Error is not null) _Logger.LogError(report.Error);
            if (report.Info is not null) _Logger.LogInfo(report.Info);
        }

        ReportHealth(report.Healthy, report.Headline, report.Detail);
    }

    // Publishes to both surfaces: the Spotify page and the bot-wide dock. Every path that knows
    // something about Spotify's state goes through here, including the re-auth branch.
    private void ReportHealth(bool healthy, string headline, string detail)
    {
        // The poll interval tracks the remaining track time and is clamped to 60s, so silence past
        // twice that means the poller itself has stopped rather than the player being quiet.
        _Health.Report(HealthComponents.Spotify,
            healthy ? HealthState.Ok : HealthState.Down,
            headline == "Spotify OK" ? detail : $"{headline} — {detail}",
            TimeSpan.FromMinutes(2));

        try
        {
            _SpotifyFileWriter.WriteSpotifyHealthHtml(
                healthy, headline, detail, DateTime.Now.ToString("HH:mm:ss"));
        }
        catch (Exception ex)
        {
            // Diagnostics must never take the poller down with them.
            _Logger.LogError($"[SPOTIFY-HOST] could not write the health page: {ex.Message}");
        }
    }
}
