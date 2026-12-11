using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Configuration;
using Moq;
using SpekkieClassLibrary.Health;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.General;
using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure.EventSub;
using SpekkieTwitchBot.Systems.Twitch.Models.Auth;

namespace SpekkieTwitchBot.Tests;

/// <summary>
/// Opt-in local harness that proves EventSub comes back on its own after the socket drops. It talks
/// to real Twitch EventSub, waits out the 15s boot timeout that used to kill the retry, kills the
/// socket, and waits for a fresh session_welcome — the message that proves the new session is live
/// and resubscribed, not merely that a socket opened.
///
/// Subscription POSTs are stubbed, so no real subscriptions are created and Twitch will also close
/// the session itself with 4003 "connection unused". That is welcome here: it means the harness
/// exercises a Twitch-initiated drop as well as the deliberate one.
///
/// Gated by EVENTSUB_RECONNECT_HARNESS=1 so a normal `dotnet test` / CI run skips it:
///
///   $env:EVENTSUB_RECONNECT_HARNESS = "1"
///   dotnet test --filter "FullyQualifiedName~EventSubReconnectLocalHarness"
/// </summary>
public class EventSubReconnectLocalHarness(ITestOutputHelper output)
{
    [Fact]
    public async Task Reconnects_AfterTheSocketDrops()
    {
        if (Environment.GetEnvironmentVariable("EVENTSUB_RECONNECT_HARNESS") != "1")
        {
            output.WriteLine("Skipped: set EVENTSUB_RECONNECT_HARNESS=1 to run.");
            return;
        }

        ConcurrentQueue<string> log = new();
        Mock<Logger> logger = new(MockBehavior.Loose, (GeneralFileWriter)null!);
        Action<string, string> capture = (level, s) => { log.Enqueue(s); output.WriteLine($"{level} {s}"); };
        logger.Setup(l => l.LogInfo(It.IsAny<string>())).Callback<string>(s => capture("INFO ", s));
        logger.Setup(l => l.LogWarning(It.IsAny<string>())).Callback<string>(s => capture("WARN ", s));
        logger.Setup(l => l.LogError(It.IsAny<string>())).Callback<string>(s => capture("ERROR", s));

        Mock<ITwitchAuthTokenProvider> tokens = new();
        tokens.Setup(t => t.ReadIdentityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TwitchGeneralFile { ChannelId = "30731359" });

        Mock<ICustomTwitchHttpClient> http = new();
        http.Setup(h => h.PostAsync(It.IsAny<string>(), It.IsAny<StringContent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("{\"data\":[]}")
            });

        Mock<IConfiguration> configuration = new();
        configuration.Setup(c => c["EventSub:WebSocketUrl"]).Returns((string?)null);

        HealthRegistry health = new();
        EventSubWebSocketClient ws = new(logger.Object);
        TwitchEventSubClient events = new(logger.Object, tokens.Object, http.Object, ws, health, configuration.Object);

        // Connect the way the host does: a linked CTS that self-cancels after 15s, disposed on return.
        using (CancellationTokenSource bootCts = new())
        {
            bootCts.CancelAfter(TimeSpan.FromSeconds(15));
            await events.ConnectAsync(bootCts.Token);
        }

        Assert.True(await WaitFor(log, "session_welcome", TimeSpan.FromSeconds(15)),
            "never got a session_welcome on the first connect");

        // Let the boot token die of old age, so the reconnect cannot be leaning on it.
        output.WriteLine(">>> waiting out the 15s boot timeout");
        await Task.Delay(TimeSpan.FromSeconds(17), TestContext.Current.CancellationToken);

        output.WriteLine(">>> killing the socket");
        log.Clear();
        await ws.CloseAsync(CancellationToken.None);

        Assert.True(await WaitFor(log, "Reconnect scheduled", TimeSpan.FromSeconds(15)),
            "no reconnect was scheduled after the drop");
        Assert.True(await WaitFor(log, "session_welcome", TimeSpan.FromSeconds(60)),
            "the reconnect loop never got a live session back");
        Assert.Equal(HealthState.Ok, StateOf(health));

        await events.DisconnectAsync(CancellationToken.None);

        // A deliberate shutdown must not start another retry.
        log.Clear();
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(log, l => l.Contains("Reconnect scheduled", StringComparison.Ordinal));
    }

    private static HealthState StateOf(HealthRegistry health) =>
        health.Snapshot().First(e => e.Name == HealthComponents.EventSub).State;

    private static async Task<bool> WaitFor(ConcurrentQueue<string> log, string fragment, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (log.Any(l => l.Contains(fragment, StringComparison.Ordinal))) return true;
            await Task.Delay(200);
        }
        return false;
    }
}
