using SpekkieClassLibrary.Twitch;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;

namespace SpekkieTwitchBot.Tests;

public sealed class CommandPermissionServiceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"permissions-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_path);

    private CommandPermissionService WithFile(string json)
    {
        File.WriteAllText(_path, json);
        return new CommandPermissionService(_path);
    }

    [Theory]
    [InlineData("!setscene", UserRole.VIP, false)]
    [InlineData("!setscene", UserRole.Moderator, true)]
    [InlineData("!addtime", UserRole.VIP, false)]
    [InlineData("!createredemption", UserRole.Moderator, false)]
    [InlineData("!createredemption", UserRole.Broadcaster, true)]
    [InlineData("!clip", UserRole.Viewer, true)]
    [InlineData("!afgeleid", UserRole.Viewer, true)]
    [InlineData("!enter", UserRole.Viewer, true)]
    public void MissingFile_UsesDefaults(string command, UserRole role, bool allowed) =>
        Assert.Equal(allowed, new CommandPermissionService(_path).IsAllowed(command, role));

    [Theory]
    [InlineData("")]
    [InlineData("{ \"Permissions\": { \"!afk\": ")]
    [InlineData("{ \"Permissions\": null }")]
    [InlineData("{ \"Permissions\": {} }")]
    public void BrokenOrEmptyFile_UsesDefaults(string json)
    {
        CommandPermissionService service = WithFile(json);

        Assert.False(service.IsAllowed("!setscene", UserRole.Viewer));
        Assert.True(service.IsAllowed("!song", UserRole.Viewer));
    }

    [Fact]
    public void File_OverridesDefaults_InBothDirections_IgnoringCase()
    {
        CommandPermissionService service =
            WithFile("""{ "Permissions": { "!Next": "Viewer", "!Clip": "moderator" } }""");

        Assert.True(service.IsAllowed("!next", UserRole.Viewer));
        Assert.False(service.IsAllowed("!clip", UserRole.VIP));
        Assert.False(service.IsAllowed("!prev", UserRole.Viewer));
    }

    [Fact]
    public void MisspelledRole_StaysRestricted()
    {
        CommandPermissionService service =
            WithFile("""{ "Permissions": { "!createredemption": "Brodcaster", "!clip": "Moderater" } }""");

        Assert.False(service.IsAllowed("!createredemption", UserRole.Moderator));
        Assert.False(service.IsAllowed("!clip", UserRole.VIP));
        Assert.True(service.IsAllowed("!clip", UserRole.Moderator));
    }
}
