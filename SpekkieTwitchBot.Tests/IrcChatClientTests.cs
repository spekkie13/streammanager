using Moq;
using SpekkieClassLibrary.Health;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.General;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat.Irc;
using SpekkieTwitchBot.Systems.Twitch.Models.Auth;

namespace SpekkieTwitchBot.Tests;

public class IrcChatClientTests
{
    // A mod toggling slow mode sends another ROOMSTATE; it must not hide a real outage.
    [Fact]
    public async Task LaterRoomstate_DoesNotFlipDownBackToOk()
    {
        Mock<Logger> logger = new(MockBehavior.Loose, (GeneralFileWriter)null!);
        Mock<ITwitchAuthTokenProvider> tokens = new();
        tokens.Setup(t => t.ReadIdentityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TwitchGeneralFile { BroadcasterName = "#Spekkie", BotName = "bot", ImplicitOAuth = "abc" });
        HealthRegistry health = new();
        TwitchIrcChatClient chat = new(new TwitchIrcWebSocketTransport(logger.Object), null!, tokens.Object,
            health, logger.Object);
        HealthState State() => health.Snapshot().Single(e => e.Name == HealthComponents.TwitchChat).State;

        await chat.EnsureConfigured(CancellationToken.None);
        await chat.HandleRawLineAsync("@emote-only=0;slow=0 :tmi.twitch.tv ROOMSTATE #spekkie");
        Assert.Equal(HealthState.Ok, State());

        health.Report(HealthComponents.TwitchChat, HealthState.Down, "handler error");
        await chat.HandleRawLineAsync("@slow=30 :tmi.twitch.tv ROOMSTATE #spekkie");
        Assert.Equal(HealthState.Down, State());
    }
}
