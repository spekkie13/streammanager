using Moq;
using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Chat;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Giveaway;

namespace SpekkieTwitchBot.Tests;

public class GiveawayCommandHandlerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"giveaway-{Guid.NewGuid():N}.json");

    private readonly Mock<IChatGateway> _chat = new();
    private readonly Mock<IFeatureFlagService> _flags = new();
    private readonly Logger _log = new Mock<Logger>(MockBehavior.Loose, null!).Object;

    public GiveawayCommandHandlerTests() =>
        _flags.Setup(f => f.IsEnabled("Giveaway")).Returns(true);

    // Every call builds a fresh service on the same file, as after a bot restart.
    private GiveawayCommandHandler Create() =>
        new(new GiveawayService(_log, _path), _chat.Object, _flags.Object, _log);

    private static Task<string> Enter(GiveawayCommandHandler h, string id, string name,
        ChatPlatform platform = ChatPlatform.Twitch) =>
        h.HandleEnterCommand(id, name, platform, CancellationToken.None);

    private static Task<string> Draw(GiveawayCommandHandler h, string args = "", UserRole role = UserRole.Broadcaster,
        ChatPlatform platform = ChatPlatform.Twitch) =>
        h.HandleDrawCommand(args, role, platform, CancellationToken.None);

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    [Fact]
    public async Task Enter_SameUserTwice_CountsOnceEvenAfterRename()
    {
        GiveawayCommandHandler handler = Create();
        await Enter(handler, "1", "alice");

        Assert.Contains("already", await Enter(handler, "1", "alice_renamed"));
        Assert.Contains("Entries: 2", await Enter(handler, "2", "bob"));
    }

    [Fact]
    public async Task Draw_PicksEachEntrantOnceThenReportsEmpty()
    {
        GiveawayCommandHandler handler = Create();
        await Enter(handler, "1", "alice");
        await Enter(handler, "2", "bob");

        string both = await Draw(handler) + await Draw(handler);

        Assert.Contains("@alice", both);
        Assert.Contains("@bob", both);
        Assert.Contains("Nobody", await Draw(handler));
    }

    [Theory]
    [InlineData(UserRole.Viewer)]
    [InlineData(UserRole.VIP)]
    public async Task Draw_BelowModerator_IsRefusedAndKeepsEntries(UserRole role)
    {
        GiveawayCommandHandler handler = Create();
        await Enter(handler, "1", "alice");

        Assert.Contains("Only moderators", await Draw(handler, role: role));
        Assert.Contains("Only moderators", await Draw(handler, "clear", role));
        Assert.Contains("@alice", await Draw(handler, role: UserRole.Moderator));
    }

    [Theory]
    [InlineData(ChatPlatform.Twitch, ChatPlatform.YouTube)]
    [InlineData(ChatPlatform.YouTube, ChatPlatform.Twitch)]
    public async Task Results_ArePostedInTheOtherChat(ChatPlatform origin, ChatPlatform other)
    {
        GiveawayCommandHandler handler = Create();

        await Enter(handler, "1", "alice", origin);
        VerifyPosted(other, "alice entered", optional: true);
        await Draw(handler, platform: origin);
        VerifyPosted(other, "Congratulations @alice", optional: false);
        await Draw(handler, platform: origin);
        VerifyPosted(other, "Nobody", optional: false);
        await Draw(handler, "clear", platform: origin);
        VerifyPosted(other, "cleared", optional: false);
        _chat.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PersonalReplies_StayInTheirOwnChat()
    {
        GiveawayCommandHandler handler = Create();
        await Enter(handler, "1", "alice");
        _chat.Invocations.Clear();

        await Enter(handler, "1", "alice");
        await Draw(handler, "claer");
        await Draw(handler, role: UserRole.Viewer);

        _chat.VerifyNoOtherCalls();
    }

    private void VerifyPosted(ChatPlatform platform, string text, bool optional) =>
        _chat.Verify(c => c.SendAsync(platform, It.Is<string>(s => s.Contains(text)), It.IsAny<CancellationToken>(), optional), Times.Once);

    [Fact]
    public async Task OtherChatFails_RepliesStillGoOut()
    {
        _chat.Setup(c => c.SendAsync(It.IsAny<ChatPlatform>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
             .ThrowsAsync(new IOException("socket closed"));
        GiveawayCommandHandler handler = Create();

        Assert.Contains("Entries: 1", await Enter(handler, "1", "alice"));
        Assert.Contains("@alice", await Draw(handler));
    }

    [Fact]
    public async Task DrawClear_EmptiesEntries()
    {
        GiveawayCommandHandler handler = Create();
        await Enter(handler, "1", "alice");

        await Draw(handler, "clear");

        Assert.Contains("Nobody", await Draw(handler));
    }

    [Fact]
    public async Task Draw_UnknownArgument_DoesNotDraw()
    {
        GiveawayCommandHandler handler = Create();
        await Enter(handler, "1", "alice");

        Assert.Contains("Usage", await Draw(handler, "claer"));
        Assert.Contains("@alice", await Draw(handler));
    }

    [Fact]
    public async Task FlagOff_IgnoresCommandsAndKeepsEntries()
    {
        GiveawayCommandHandler handler = Create();
        await Enter(handler, "1", "alice");
        _chat.Invocations.Clear();

        _flags.Setup(f => f.IsEnabled("Giveaway")).Returns(false);
        Assert.Empty(await Enter(handler, "2", "bob"));
        Assert.Empty(await Draw(handler));
        Assert.Empty(await Draw(handler, "clear"));
        _chat.VerifyNoOtherCalls();

        _flags.Setup(f => f.IsEnabled("Giveaway")).Returns(true);
        Assert.Contains("@alice", await Draw(handler));
        Assert.Contains("Nobody", await Draw(handler));
    }

    [Fact]
    public async Task Entries_SurviveRestart()
    {
        await Enter(Create(), "1", "alice");

        Assert.Contains("@alice", await Draw(Create()));
    }
}
