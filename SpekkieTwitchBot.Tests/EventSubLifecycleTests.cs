using Microsoft.Extensions.Configuration;
using Moq;
using SpekkieClassLibrary.Health;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.General;
using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure.EventSub;

namespace SpekkieTwitchBot.Tests;

public class EventSubLifecycleTests
{
    // Host stop during boot: StopAsync disconnects EventSub, then RunAsync carries on into
    // ConnectAsync. That call must not revive the client and start a retry loop nothing cancels.
    [Fact]
    public async Task ConnectAfterDisconnect_DoesNotRevive()
    {
        Mock<Logger> logger = new(MockBehavior.Loose, (GeneralFileWriter)null!);
        Mock<ITwitchAuthTokenProvider> tokens = new();
        Mock<IConfiguration> configuration = new();
        TwitchEventSubClient events = new(logger.Object, tokens.Object, new Mock<ICustomTwitchHttpClient>().Object,
            new EventSubWebSocketClient(logger.Object), new HealthRegistry(), configuration.Object);

        await events.DisconnectAsync(CancellationToken.None);
        await events.ConnectAsync(CancellationToken.None);

        tokens.Verify(t => t.ReadIdentityAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}
