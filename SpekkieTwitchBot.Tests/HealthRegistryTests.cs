using SpekkieClassLibrary.Health;

namespace SpekkieTwitchBot.Tests;

// The dock exists because a broken integration used to look exactly like a quiet one. These cover the
// two things that distinction depends on: a component that never reports must not read as fine, and a
// poller that stops ticking must not keep showing its last cheerful message.
public class HealthRegistryTests
{
    [Fact]
    public void EveryKnownComponent_StartsUnknownRatherThanOk()
    {
        IReadOnlyList<IntegrationHealth> snapshot = new HealthRegistry().Snapshot();

        Assert.Equal(HealthComponents.DisplayOrder.Count, snapshot.Count);
        Assert.All(snapshot, e => Assert.Equal(HealthState.Unknown, e.State));

        // Order is fixed so rows do not jump around as components report at different times.
        Assert.Equal(HealthComponents.DisplayOrder, snapshot.Select(e => e.Name).ToList());
    }

    [Fact]
    public void Report_UpdatesStateAndDetail()
    {
        HealthRegistry registry = new();
        registry.Report(HealthComponents.Obs, HealthState.Down, "Not connected");

        IntegrationHealth obs = registry.Snapshot().Single(e => e.Name == HealthComponents.Obs);

        Assert.Equal(HealthState.Down, obs.State);
        Assert.Equal("Not connected", obs.Detail);
    }

    // "down since 19:42" is the difference between noticing and diagnosing.
    [Fact]
    public void LastOk_IsRememberedAcrossAFailure()
    {
        HealthRegistry registry = new();
        registry.Report(HealthComponents.Obs, HealthState.Ok, "Connected");
        DateTime? afterOk = registry.Snapshot().Single(e => e.Name == HealthComponents.Obs).LastOkUtc;

        registry.Report(HealthComponents.Obs, HealthState.Down, "Dropped");
        IntegrationHealth obs = registry.Snapshot().Single(e => e.Name == HealthComponents.Obs);

        Assert.NotNull(afterOk);
        Assert.Equal(HealthState.Down, obs.State);
        Assert.Equal(afterOk, obs.LastOkUtc);
    }

    [Fact]
    public void LastOk_IsNullWhenAComponentHasNeverSucceeded()
    {
        HealthRegistry registry = new();
        registry.Report(HealthComponents.StreamElements, HealthState.Down, "Connect failed");

        Assert.Null(registry.Snapshot().Single(e => e.Name == HealthComponents.StreamElements).LastOkUtc);
    }

    // A poller that dies silently keeps its last happy report forever — exactly how the frozen album
    // art hid for two weeks. An expected interval is what ages that out.
    [Fact]
    public void PollingComponent_GoesStaleOnceItsIntervalLapses()
    {
        DateTime reportedAt = new(2026, 8, 27, 20, 0, 0, DateTimeKind.Utc);
        IntegrationHealth poller = new("Spotify", HealthState.Ok, "Playing", reportedAt, reportedAt,
            TimeSpan.FromMinutes(2));

        Assert.False(poller.IsStale(reportedAt.AddMinutes(1)));
        Assert.True(poller.IsStale(reportedAt.AddMinutes(3)));
    }

    // Event-driven components are silent by design; ageing them out would cry wolf every quiet stream.
    [Fact]
    public void EventDrivenComponent_NeverGoesStale()
    {
        DateTime reportedAt = new(2026, 8, 27, 20, 0, 0, DateTimeKind.Utc);
        IntegrationHealth eventDriven = new("EventSub", HealthState.Ok, "Connected", reportedAt, reportedAt, null);

        Assert.False(eventDriven.IsStale(reportedAt.AddHours(6)));
    }

    [Fact]
    public void ExpectedInterval_SurvivesAReportThatOmitsIt()
    {
        HealthRegistry registry = new();
        registry.Report(HealthComponents.Spotify, HealthState.Ok, "Playing", TimeSpan.FromMinutes(2));
        registry.Report(HealthComponents.Spotify, HealthState.Down, "Unreachable");

        Assert.Equal(TimeSpan.FromMinutes(2),
            registry.Snapshot().Single(e => e.Name == HealthComponents.Spotify).ExpectedInterval);
    }

    [Fact]
    public void UnknownComponentNames_StillAppear()
    {
        HealthRegistry registry = new();
        registry.Report("Something New", HealthState.Ok, "Fine");

        Assert.Contains(registry.Snapshot(), e => e.Name == "Something New");
    }
}
