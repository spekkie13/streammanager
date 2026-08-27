using SpotifyAuthService;

namespace SpekkieTwitchBot.Tests;

// The window-title rule is the whole detector, and a false positive would tell the streamer to go
// fiddle with Spotify settings during a stream for no reason. It has to stay conservative: anything
// it does not clearly recognise as a playing track must read as "not playing".
public class LocalSpotifyClientProbeTests
{
    [Theory]
    [InlineData("Coone - U Are The High")]
    [InlineData("Stormerz - Behind")]
    [InlineData("Audiotricz - Distance")]
    [InlineData("Some Artist - A Song - With Dashes")]
    public void TrackTitles_ReadAsPlaying(string title) =>
        Assert.True(IsPlayingTitle(title));

    [Theory]
    [InlineData("Spotify Premium")]
    [InlineData("Spotify Free")]
    [InlineData("Spotify")]
    [InlineData("")]
    [InlineData("   ")]
    // No separator: an unrecognised format must go quiet rather than claim a fault.
    [InlineData("Advertisement")]
    [InlineData("Loading")]
    public void IdleOrUnknownTitles_ReadAsNotPlaying(string title) =>
        Assert.False(IsPlayingTitle(title));

    // A hypothetical future "Spotify - something" product title must not be mistaken for a track.
    [Fact]
    public void ProductPrefixedTitle_ReadsAsNotPlaying() =>
        Assert.False(IsPlayingTitle("Spotify - Connecting"));

    [Fact]
    public void Probe_NeverThrows()
    {
        LocalSpotifyState state = new LocalSpotifyClientProbe().Probe();
        Assert.NotNull(state.Title);
    }

    private static bool IsPlayingTitle(string title) => LocalSpotifyClientProbe.IsPlayingTitle(title);
}
