using Moq;
using SpekkieClassLibrary.Spotify.Song;
using SpekkieTwitchBot.General.FileHandling.Spotify;
using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;
using SpotifyAuthService;

namespace SpekkieTwitchBot.Tests;

public class SpotifyCommandHandlerTests
{
    private readonly Mock<ISpotifyService> _Spotify = new();
    private readonly Mock<SpotifyFileWriter> _FileWriter = new(MockBehavior.Loose, null!);
    private readonly Mock<ITwitchChannelInfoClient> _ChannelInfo = new();
    private readonly Mock<ILocalSpotifyClientProbe> _LocalProbe = new();

    private SpotifyCommandHandler CreateHandler() =>
        new(_Spotify.Object, _FileWriter.Object, _ChannelInfo.Object, _LocalProbe.Object);

    // ── HandleSpotifyHealthCommand ───────────────────────────────────────────

    // The reply names an internal fault and tells someone to change a Spotify setting; viewers must
    // not be able to summon that into chat.
    [Theory]
    [InlineData("randomviewer")]
    [InlineData("moderator")]
    public async Task SpotifyHealth_NonBroadcaster_IsRefusedWithoutCallingSpotify(string username)
    {
        string result = await CreateHandler().HandleSpotifyHealthCommand(username);

        Assert.Contains("only available for the broadcaster", result);
        _Spotify.Verify(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()), Times.Never);
        _LocalProbe.Verify(p => p.Probe(), Times.Never);
    }

    [Fact]
    public async Task SpotifyHealth_BroadcasterNameIsCaseInsensitive()
    {
        _Spotify.Setup(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new NowPlayingResult(NowPlayingStatus.Playing, "Behind", "Stormerz"));

        string result = await CreateHandler().HandleSpotifyHealthCommand("ItsSpekkie");

        Assert.DoesNotContain("only available", result);
        Assert.Contains("Behind by Stormerz", result);
    }

    [Fact]
    public async Task SpotifyHealth_Playing_ReportsOkAndSkipsTheLocalProbe()
    {
        _Spotify.Setup(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new NowPlayingResult(NowPlayingStatus.Playing, "Behind", "Stormerz"));

        string result = await CreateHandler().HandleSpotifyHealthCommand("itsspekkie");

        Assert.Contains("Spotify OK", result);
        // Nothing to reconcile when Spotify already says it is playing.
        _LocalProbe.Verify(p => p.Probe(), Times.Never);
    }

    [Fact]
    public async Task SpotifyHealth_IdleEverywhere_ReportsNothingPlaying()
    {
        _Spotify.Setup(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(NowPlayingResult.NothingPlaying);
        _LocalProbe.Setup(p => p.Probe()).Returns(new LocalSpotifyState(true, false, "Spotify Premium"));

        string result = await CreateHandler().HandleSpotifyHealthCommand("itsspekkie");

        Assert.Contains("Nothing playing", result);
        Assert.DoesNotContain("Private session", result);
    }

    // The whole reason the command exists: chat can tell you the overlay is blank for a fixable reason.
    [Fact]
    public async Task SpotifyHealth_PlayingLocallyButInvisibleToApi_TellsTheBroadcasterTheFix()
    {
        _Spotify.Setup(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(NowPlayingResult.NothingPlaying);
        _LocalProbe.Setup(p => p.Probe()).Returns(new LocalSpotifyState(true, true, "Stormerz - Behind"));

        string result = await CreateHandler().HandleSpotifyHealthCommand("itsspekkie");

        Assert.Contains("not visible to the bot", result);
        Assert.Contains("Private session", result);
        Assert.Contains("Stormerz - Behind", result);
    }

    // A dead Spotify must not take the diagnostic command down with it.
    [Fact]
    public async Task SpotifyHealth_WhenTheLookupThrows_StillAnswers()
    {
        _Spotify.Setup(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("boom"));

        string result = await CreateHandler().HandleSpotifyHealthCommand("itsspekkie");

        Assert.Contains("unavailable", result);
    }

    // ── HandlePlaySpecificSongCommand ────────────────────────────────────────

    [Fact]
    public async Task PlaySpecificSong_AdminUser_PlaysAndReturnsMessage()
    {
        _Spotify.Setup(s => s.PlaySpecificSongAsync("songuri", It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

        string result = await CreateHandler().HandlePlaySpecificSongCommand("songuri", "itsspekkie");

        Assert.Contains("songuri", result);
        Assert.Contains("started", result);
    }

    [Fact]
    public async Task PlaySpecificSong_NonAdminUser_ReturnsBroadcasterOnlyMessageAndDoesNotPlay()
    {
        string result = await CreateHandler().HandlePlaySpecificSongCommand("songuri", "randomviewer");

        Assert.Contains("broadcaster", result);
        _Spotify.Verify(s => s.PlaySpecificSongAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PlaySpecificSong_AdminUserCaseInsensitive_Allowed()
    {
        _Spotify.Setup(s => s.PlaySpecificSongAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

        string result = await CreateHandler().HandlePlaySpecificSongCommand("song", "ITSSPEKKIE");

        Assert.NotEqual("", result);
    }

    // ── Simple delegate handlers ─────────────────────────────────────────────

    [Fact]
    public async Task PauseMusic_Success_ReturnsPausedMessage()
    {
        _Spotify.Setup(s => s.PausePlayerAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        string result = await CreateHandler().HandlePauseMusicCommand();
        Assert.Equal("Player paused...", result);
    }

    [Fact]
    public async Task PauseMusic_Failure_ReturnsErrorMessage()
    {
        _Spotify.Setup(s => s.PausePlayerAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        string result = await CreateHandler().HandlePauseMusicCommand();
        Assert.Equal("Player not paused due to an error...", result);
    }

    [Fact]
    public async Task ResumeMusic_Success_ReturnsResumedMessage()
    {
        _Spotify.Setup(s => s.ResumePlayerAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        string result = await CreateHandler().HandleResumeMusicCommand();
        Assert.Equal("Player resumed...", result);
    }
}
