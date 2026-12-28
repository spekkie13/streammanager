using Moq;
using SpekkieClassLibrary.Health;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.Common;
using SpekkieTwitchBot.Systems.StreamElements;

namespace SpekkieTwitchBot.Tests;

public class StreamElementsHealthTests
{
    // An expired token still gets a working socket, so only the login result may turn the dock green.
    [Theory]
    [InlineData("authenticated", HealthState.Ok)]
    [InlineData("unauthorized", HealthState.Down)]
    public async Task LoginResult_DecidesHealth(string eventName, HealthState expected)
    {
        Logger log = new Mock<Logger>(MockBehavior.Loose, null!).Object;
        HealthRegistry health = new();
        StreamElementsClient client = new(new StreamElementsSocketIoClient(log, health), new FileReader(), log, health);

        await client.ProcessEventAsync(eventName, "{}", CancellationToken.None);

        Assert.Equal(expected, health.Snapshot().Single(h => h.Name == HealthComponents.StreamElements).State);
    }
}
