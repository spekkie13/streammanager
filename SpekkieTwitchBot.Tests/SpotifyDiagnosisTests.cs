using SpotifyAuthService;

namespace SpekkieTwitchBot.Tests;

// The point of the diagnosis is that "paused" and "playing but invisible to the API" look identical
// over the Web API alone. These assert that the local-client probe is what separates them, and that
// the streamer is told which one it is.
public class SpotifyDiagnosisTests
{
    private static readonly LocalSpotifyState NotPlaying = new(true, false, "Spotify Premium");
    private static readonly LocalSpotifyState PlayingLocally = new(true, true, "Stormerz - Behind");

    private static NowPlayingResult Playing() =>
        new(NowPlayingStatus.Playing, "Behind", "Stormerz");

    [Fact]
    public void PlayingEverywhere_IsHealthyAndSilent()
    {
        SpotifyHealthReport report = SpotifyDiagnosis.Evaluate(Playing(), LocalSpotifyState.Unknown);

        Assert.True(report.Healthy);
        Assert.Equal("Spotify OK", report.Headline);
        Assert.Contains("Behind by Stormerz", report.Detail);
        Assert.Null(report.Error);
        Assert.Null(report.Info);
    }

    // The genuinely idle case must stay quiet — a warning here would cry wolf every time music stops.
    [Fact]
    public void IdleApiAndIdleApp_IsHealthy()
    {
        SpotifyHealthReport report = SpotifyDiagnosis.Evaluate(NowPlayingResult.NothingPlaying, NotPlaying);

        Assert.True(report.Healthy);
        Assert.Equal("Nothing playing", report.Headline);
        Assert.Null(report.Error);
        Assert.NotNull(report.Info);
    }

    // The regression this whole feature exists for.
    [Fact]
    public void AppPlayingButApiSaysNothing_IsFlaggedWithTheFix()
    {
        SpotifyHealthReport report = SpotifyDiagnosis.Evaluate(NowPlayingResult.NothingPlaying, PlayingLocally);

        Assert.False(report.Healthy);
        Assert.Equal("Spotify not visible to the bot", report.Headline);
        Assert.Contains("Stormerz - Behind", report.Detail);
        Assert.Contains("Private session", report.Detail);
        Assert.NotNull(report.Error);
        Assert.Contains("Private session", report.Error);
    }

    [Fact]
    public void Unavailable_SaysTheOverlayKeepsTheLastTrack()
    {
        SpotifyHealthReport report = SpotifyDiagnosis.Evaluate(NowPlayingResult.Unavailable, LocalSpotifyState.Unknown);

        Assert.False(report.Healthy);
        Assert.Equal("Spotify unreachable", report.Headline);
        Assert.Contains("last known", report.Detail);
        Assert.NotNull(report.Error);
    }

    // An unreachable API must not be blamed on the local app even while it is playing: the overlay is
    // holding the last track, which is a different situation with a different fix.
    [Fact]
    public void Unavailable_WinsOverALocallyPlayingApp()
    {
        SpotifyHealthReport report = SpotifyDiagnosis.Evaluate(NowPlayingResult.Unavailable, PlayingLocally);

        Assert.Equal("Spotify unreachable", report.Headline);
        Assert.DoesNotContain("Private session", report.Detail);
    }

    // On a machine where the probe cannot see anything, fall back to the plain idle message rather
    // than inventing a fault.
    [Fact]
    public void IdleApiWithNoProbeOpinion_StaysHealthy()
    {
        SpotifyHealthReport report = SpotifyDiagnosis.Evaluate(NowPlayingResult.NothingPlaying, LocalSpotifyState.Unknown);

        Assert.True(report.Healthy);
        Assert.Equal("Nothing playing", report.Headline);
    }
}
