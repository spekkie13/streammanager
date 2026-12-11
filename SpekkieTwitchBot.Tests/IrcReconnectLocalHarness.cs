using System.Collections.Concurrent;
using Moq;
using SpekkieClassLibrary.Health;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.General;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat;
using SpekkieTwitchBot.Systems.Twitch.Infrastructure.Chat.Irc;
using SpekkieTwitchBot.Systems.Twitch.Models.Auth;

namespace SpekkieTwitchBot.Tests;

/// <summary>
/// Opt-in local harness that proves the IRC client comes back on its own after the socket drops.
/// It connects to real Twitch IRC with the credentials in Settings/Twitch-General.json, kills the
/// transport the way a dropped connection does, and waits for the reconnect loop to rejoin.
///
/// It deliberately connects with a token that mimics TwitchHostedService.WithTimeout — a linked CTS
/// that cancels after 15s and is then disposed — because that token is why a naive reconnect never
/// fires: by the time a socket drops mid-stream, the boot token is long dead.
///
/// Gated by IRC_RECONNECT_HARNESS=1 so a normal `dotnet test` / CI run skips it (it needs network
/// and real credentials, and it posts one short message to the channel):
///
///   $env:IRC_RECONNECT_HARNESS = "1"
///   dotnet test --filter "FullyQualifiedName~IrcReconnectLocalHarness"
/// </summary>
public class IrcReconnectLocalHarness(ITestOutputHelper output)
{
    [Fact]
    public async Task Reconnects_AfterTheSocketDrops()
    {
        if (Environment.GetEnvironmentVariable("IRC_RECONNECT_HARNESS") != "1")
        {
            output.WriteLine("Skipped: set IRC_RECONNECT_HARNESS=1 to run.");
            return;
        }

        ConcurrentQueue<string> log = new();
        Mock<Logger> logger = new(MockBehavior.Loose, (GeneralFileWriter)null!);
        Action<string, string> capture = (level, s) => { log.Enqueue(s); output.WriteLine($"{level} {s}"); };
        logger.Setup(l => l.LogInfo(It.IsAny<string>())).Callback<string>(s => capture("INFO ", s));
        logger.Setup(l => l.LogWarning(It.IsAny<string>())).Callback<string>(s => capture("WARN ", s));
        logger.Setup(l => l.LogError(It.IsAny<string>())).Callback<string>(s => capture("ERROR", s));

        TwitchGeneralFile identity = ReadIdentityFromDisk();
        Mock<ITwitchAuthTokenProvider> tokens = new();
        tokens.Setup(t => t.ReadIdentityAsync(It.IsAny<CancellationToken>())).ReturnsAsync(identity);

        HealthRegistry health = new();
        TwitchIrcWebSocketTransport transport = new(logger.Object);
        TwitchIrcChatClient chat = new(transport, null!, tokens.Object, health, logger.Object);

        // Connect exactly the way the host does: a linked CTS that self-cancels after 15s, disposed
        // as soon as the call returns.
        using (CancellationTokenSource bootCts = new())
        {
            bootCts.CancelAfter(TimeSpan.FromSeconds(15));
            await chat.ConnectAsync(bootCts.Token);
        }

        // Health goes Ok only once Twitch echoes the JOIN, i.e. the login was accepted.
        Assert.True(await WaitFor(log, "SEND: JOIN #", TimeSpan.FromSeconds(10)), "never joined on the first connect");
        Assert.True(await WaitForOk(health, TimeSpan.FromSeconds(10)), "Twitch never confirmed the JOIN");

        // Let the boot token die of old age, so the reconnect cannot be leaning on it.
        output.WriteLine(">>> waiting out the 15s boot timeout");
        await Task.Delay(TimeSpan.FromSeconds(17), TestContext.Current.CancellationToken);

        // Drop the socket the way Twitch does. Going through the transport (not chat.DisconnectAsync)
        // makes this an unexpected drop rather than a deliberate shutdown.
        output.WriteLine(">>> killing the transport");
        log.Clear();
        await transport.DisconnectAsync(CancellationToken.None);

        Assert.True(await WaitFor(log, "Reconnect scheduled", TimeSpan.FromSeconds(10)),
            "no reconnect was scheduled after the drop");
        Assert.True(await WaitFor(log, "Reconnected to #", TimeSpan.FromSeconds(60)),
            "the reconnect loop never got back into the channel");
        Assert.True(await WaitForOk(health, TimeSpan.FromSeconds(10)), "Twitch never confirmed the rejoin");

        // The socket is genuinely usable again: SendRawAsync throws if it is not open.
        await chat.SendAsync($"reconnect harness ok {DateTime.Now:HH:mm:ss}", CancellationToken.None);

        await chat.DisconnectAsync(CancellationToken.None);
    }

    private static HealthState StateOf(HealthRegistry health) =>
        health.Snapshot().First(e => e.Name == HealthComponents.TwitchChat).State;

    private static async Task<bool> WaitForOk(HealthRegistry health, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (StateOf(health) == HealthState.Ok) return true;
            await Task.Delay(200);
        }
        return false;
    }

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

    private static TwitchGeneralFile ReadIdentityFromDisk()
    {
        string path = Path.Combine(
            SpekkieTwitchBot.General.FileHandling.Common.BotPaths.BaseDir, "Settings", "Twitch-General.json");
        string json = File.ReadAllText(path);
        return Newtonsoft.Json.JsonConvert.DeserializeObject<TwitchGeneralFile>(json)
               ?? throw new InvalidOperationException($"Could not read identity from {path}");
    }
}
