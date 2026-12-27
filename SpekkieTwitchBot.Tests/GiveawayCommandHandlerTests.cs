using Moq;
using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Giveaway;

namespace SpekkieTwitchBot.Tests;

public class GiveawayCommandHandlerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"giveaway-{Guid.NewGuid():N}.json");

    // Every call builds a fresh service on the same file, as after a bot restart.
    private GiveawayCommandHandler Create() =>
        new(new GiveawayService(new Mock<Logger>(MockBehavior.Loose, null!).Object, _path));

    private static Task<string> Enter(GiveawayCommandHandler h, string id, string name) =>
        h.HandleEnterCommand(id, name, CancellationToken.None);

    private static Task<string> Draw(GiveawayCommandHandler h, string args = "", UserRole role = UserRole.Broadcaster) =>
        h.HandleDrawCommand(args, role, CancellationToken.None);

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
    public async Task Entries_SurviveRestart()
    {
        await Enter(Create(), "1", "alice");

        Assert.Contains("@alice", await Draw(Create()));
    }
}
