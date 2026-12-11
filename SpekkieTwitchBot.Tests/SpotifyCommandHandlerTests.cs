using Moq;
using SpekkieTwitchBot.General.FileHandling.Spotify;
using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;
using SpekkieTwitchBot.Systems.Twitch.Models.Auth;
using SpotifyAuthService;

namespace SpekkieTwitchBot.Tests;

public class SpotifyCommandHandlerTests
{
    private readonly Mock<ISpotifyService> _Spotify = new();
    private readonly Mock<SpotifyFileWriter> _FileWriter = new(MockBehavior.Loose, null!);
    private readonly Mock<ITwitchChannelInfoClient> _ChannelInfo = new();
    private readonly Mock<ILocalSpotifyClientProbe> _LocalProbe = new();

    // Deliberately NOT the real broadcaster name: the handler reads it from Twitch-General.json now,
    // and a test using the real name would still pass if someone reintroduced a hardcoded literal.
    private const string Broadcaster = "streamerdude";

    private readonly Mock<ITwitchAuthTokenProvider> _Tokens = new();

    // The name is read through the token provider, which is what actually deserializes
    // Twitch-General.json. TwitchGeneralFile itself is a sealed DTO, so it is built, not mocked.
    private SpotifyCommandHandler CreateHandler(string? broadcasterName = Broadcaster)
    {
        _Tokens.Setup(t => t.ReadIdentityAsync(It.IsAny<CancellationToken>()))
               .ReturnsAsync(new TwitchGeneralFile { BroadcasterName = broadcasterName });

        return new SpotifyCommandHandler(
            _Spotify.Object, _FileWriter.Object, _ChannelInfo.Object, _LocalProbe.Object, _Tokens.Object);
    }

    // ── HandleSpotifyHealthCommand ───────────────────────────────────────────

    // The reply names an internal fault and tells someone to change a Spotify setting; viewers must
    // not be able to summon that into chat.
    [Theory]
    [InlineData("randomviewer")]
    [InlineData("moderator")]
    public async Task SpotifyHealth_NonBroadcaster_IsRefusedWithoutCallingSpotify(string username)
    {
        string result = await CreateHandler().HandleSpotifyHealthCommand(username, TestContext.Current.CancellationToken);

        Assert.Contains("only available for the broadcaster", result);
        _Spotify.Verify(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()), Times.Never);
        _LocalProbe.Verify(p => p.Probe(), Times.Never);
    }

    [Fact]
    public async Task SpotifyHealth_BroadcasterNameIsCaseInsensitive()
    {
        _Spotify.Setup(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new NowPlayingResult(NowPlayingStatus.Playing, "Behind", "Stormerz"));

        string result = await CreateHandler().HandleSpotifyHealthCommand("STREAMERdude", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("only available", result);
        Assert.Contains("Behind by Stormerz", result);
    }

    [Fact]
    public async Task SpotifyHealth_Playing_ReportsOkAndSkipsTheLocalProbe()
    {
        _Spotify.Setup(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new NowPlayingResult(NowPlayingStatus.Playing, "Behind", "Stormerz"));

        string result = await CreateHandler().HandleSpotifyHealthCommand(Broadcaster, TestContext.Current.CancellationToken);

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

        string result = await CreateHandler().HandleSpotifyHealthCommand(Broadcaster, TestContext.Current.CancellationToken);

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

        string result = await CreateHandler().HandleSpotifyHealthCommand(Broadcaster, TestContext.Current.CancellationToken);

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

        string result = await CreateHandler().HandleSpotifyHealthCommand(Broadcaster, TestContext.Current.CancellationToken);

        Assert.Contains("unavailable", result);
    }

    // ── broadcaster identification ───────────────────────────────────────────

    // The name moved out of the source and into Twitch-General.json. This is the guard that it is
    // genuinely read from there: a handler configured for someone else must refuse the old literal.
    [Fact]
    public async Task Broadcaster_ComesFromConfig_NotAHardcodedName()
    {
        string result = await CreateHandler("someoneelse").HandleSpotifyHealthCommand("itsspekkie", TestContext.Current.CancellationToken);

        Assert.Contains("only available for the broadcaster", result);
        _Spotify.Verify(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // The regression guard for the DI bug: a bare injected TwitchGeneralFile is built by the container
    // from its parameterless constructor and never populated from Twitch-General.json, so the name has
    // to come through the provider — the only thing that deserializes that file.
    [Fact]
    public async Task Broadcaster_IsReadThroughTheTokenProvider()
    {
        _Spotify.Setup(s => s.GetNowPlayingAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(NowPlayingResult.NothingPlaying);
        _LocalProbe.Setup(p => p.Probe()).Returns(LocalSpotifyState.Unknown);

        await CreateHandler().HandleSpotifyHealthCommand(Broadcaster, TestContext.Current.CancellationToken);

        _Tokens.Verify(t => t.ReadIdentityAsync(It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    // An unconfigured or blank BroadcasterName must lock the commands down rather than open them up.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Broadcaster_WhenUnconfigured_RefusesEveryone(string? configured)
    {
        SpotifyCommandHandler handler = CreateHandler(configured);

        Assert.Contains("only available for the broadcaster", await handler.HandleSpotifyHealthCommand("", TestContext.Current.CancellationToken));
        Assert.Contains("only available for the broadcaster", await handler.HandleSpotifyHealthCommand("anyone", TestContext.Current.CancellationToken));
        Assert.Contains("broadcaster", await handler.HandlePlaySpecificSongCommand("song", "anyone", TestContext.Current.CancellationToken));

        _Spotify.Verify(s => s.PlaySpecificSongAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── HandlePlaySpecificSongCommand ────────────────────────────────────────

    [Fact]
    public async Task PlaySpecificSong_AdminUser_PlaysAndReturnsMessage()
    {
        _Spotify.Setup(s => s.PlaySpecificSongAsync("songuri", It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

        string result = await CreateHandler().HandlePlaySpecificSongCommand("songuri", Broadcaster, TestContext.Current.CancellationToken);

        Assert.Contains("songuri", result);
        Assert.Contains("started", result);
    }

    [Fact]
    public async Task PlaySpecificSong_NonAdminUser_ReturnsBroadcasterOnlyMessageAndDoesNotPlay()
    {
        string result = await CreateHandler().HandlePlaySpecificSongCommand("songuri", "randomviewer", TestContext.Current.CancellationToken);

        Assert.Contains("broadcaster", result);
        _Spotify.Verify(s => s.PlaySpecificSongAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PlaySpecificSong_AdminUserCaseInsensitive_Allowed()
    {
        _Spotify.Setup(s => s.PlaySpecificSongAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

        string result = await CreateHandler().HandlePlaySpecificSongCommand("song", "STREAMERDUDE", TestContext.Current.CancellationToken);

        Assert.NotEqual("", result);
    }

    // ── Simple delegate handlers ─────────────────────────────────────────────

    [Fact]
    public async Task PauseMusic_Success_ReturnsPausedMessage()
    {
        _Spotify.Setup(s => s.PausePlayerAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        string result = await CreateHandler().HandlePauseMusicCommand(TestContext.Current.CancellationToken);
        Assert.Equal("Player paused...", result);
    }

    [Fact]
    public async Task PauseMusic_Failure_ReturnsErrorMessage()
    {
        _Spotify.Setup(s => s.PausePlayerAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        string result = await CreateHandler().HandlePauseMusicCommand(TestContext.Current.CancellationToken);
        Assert.Equal("Player not paused due to an error...", result);
    }

    [Fact]
    public async Task ResumeMusic_Success_ReturnsResumedMessage()
    {
        _Spotify.Setup(s => s.ResumePlayerAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        string result = await CreateHandler().HandleResumeMusicCommand(TestContext.Current.CancellationToken);
        Assert.Equal("Player resumed...", result);
    }
}
