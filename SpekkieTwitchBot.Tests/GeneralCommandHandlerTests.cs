using Moq;
using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.General.FileHandling.General;
using SpekkieTwitchBot.General.FileHandling.Twitch.Interface;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Models;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Models.Auth;

namespace SpekkieTwitchBot.Tests;

public class GeneralCommandHandlerTests
{
    private readonly Mock<GeneralFileReader> _Reader = new(MockBehavior.Loose, null!);
    private readonly Mock<GeneralFileWriter> _Writer = new(MockBehavior.Loose, null!);
    private readonly Mock<ITextCommandHandler> _Text = new();
    // A real provider mock rather than null: if a test ever does reach a broadcaster check it should
    // fail closed on an empty identity, not NullReferenceException.
    private readonly Mock<SpotifyCommandHandler> _Spotify =
        new(MockBehavior.Loose, null!, null!, null!, null!, EmptyIdentityProvider());

    private static ITwitchAuthTokenProvider EmptyIdentityProvider()
    {
        Mock<ITwitchAuthTokenProvider> tokens = new();
        tokens.Setup(t => t.ReadIdentityAsync(It.IsAny<CancellationToken>()))
              .ReturnsAsync(new TwitchGeneralFile());
        return tokens.Object;
    }
    private readonly Mock<ObsCommandHandler> _Obs = new(MockBehavior.Loose, null!);
    private readonly Mock<TimerCommandHandler> _Timer = new(MockBehavior.Loose, null!, null!, null!, null!);
    private readonly Mock<TwitchCommandHandler> _Twitch = new(MockBehavior.Loose, null!, null!, null!);
    private readonly Mock<ClashCommandHandler> _Clash = new(MockBehavior.Loose, null!, null!, null!);
    private readonly Mock<IAfkCommandHandler> _Afk = new();
    private readonly Mock<IGiveawayCommandHandler> _Giveaway = new();
    private readonly Mock<IRewardCommandHandler> _Rewards = new();
    private readonly Mock<ITwitchFileReader> _TwitchFileReader = new();

    private GeneralCommandHandler CreateHandler() => new(
        _Reader.Object, _Writer.Object,
        _Text.Object, _Spotify.Object, _Obs.Object,
        _Timer.Object, _Twitch.Object, _Clash.Object,
        _Afk.Object, _Giveaway.Object, _Rewards.Object, _TwitchFileReader.Object);

    private static ChatCommandReceived Cmd(string command, string args = "", string user = "viewer") =>
        new("mid", "uid", user, UserRole.Viewer, command, args, $"!{command} {args}");

    [Fact]
    public async Task HandleCommand_UnknownCommand_ReturnsUnknownMessage()
    {
        string result = await CreateHandler().HandleCommand(Cmd("doesnotexist"), CancellationToken.None);
        Assert.Equal("Unknown command", result);
    }

    [Fact]
    public async Task HandleCommand_CaseInsensitive_MatchesCommand()
    {
        _Reader.Setup(r => r.ReadAfgeleidCounter()).Returns("5");

        string result = await CreateHandler().HandleCommand(Cmd("AFGELEID"), CancellationToken.None);

        Assert.Contains("6", result);
    }

    [Theory]
    [InlineData("giveaway")]
    [InlineData("enter")]
    public async Task HandleCommand_GiveawayAndEnter_BothEnterTheCaller(string command)
    {
        _Giveaway.Setup(g => g.HandleEnterCommand("uid", "viewer", SpekkieTwitchBot.Systems.Chat.ChatPlatform.Twitch, It.IsAny<CancellationToken>()))
                 .ReturnsAsync("entered");

        string result = await CreateHandler().HandleCommand(Cmd(command), CancellationToken.None);

        Assert.Equal("entered", result);
    }

    [Fact]
    public async Task HandleCommand_Draw_PassesArgsAndRole()
    {
        _Giveaway.Setup(g => g.HandleDrawCommand("clear", UserRole.Viewer, SpekkieTwitchBot.Systems.Chat.ChatPlatform.Twitch, It.IsAny<CancellationToken>()))
                 .ReturnsAsync("drawn");

        string result = await CreateHandler().HandleCommand(Cmd("draw", "clear"), CancellationToken.None);

        Assert.Equal("drawn", result);
    }

    [Fact]
    public async Task HandleAfgeleid_IncrementsCounterAndReturnsMessage()
    {
        _Reader.Setup(r => r.ReadAfgeleidCounter()).Returns("3");

        string result = await CreateHandler().HandleCommand(Cmd("afgeleid"), CancellationToken.None);

        _Writer.Verify(w => w.WriteAfgeleidCounter("4"));
        Assert.Equal("Spekkie is 4x afgeleid geweest", result);
    }

    // Display names aren't unique on YouTube: calling yourself after the streamer must not be enough.
    [Theory]
    [InlineData("playsong")]
    [InlineData("spotifyhealth")]
    public async Task HandleCommand_BroadcasterOnly_YouTubeViewerWithStreamerName_IsRefused(string command)
    {
        ChatCommandReceived cmd = Cmd(command, user: "itsspekkie") with
        {
            Platform = SpekkieTwitchBot.Systems.Chat.ChatPlatform.YouTube
        };

        string result = await CreateHandler().HandleCommand(cmd, CancellationToken.None);

        Assert.Contains("only available for the broadcaster", result);
    }
}
