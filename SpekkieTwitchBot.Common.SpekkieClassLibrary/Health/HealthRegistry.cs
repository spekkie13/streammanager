using System.Collections.Concurrent;

namespace SpekkieClassLibrary.Health;

public enum HealthState
{
    // Nothing has reported yet. Distinct from Ok on purpose: a component that never reports is a
    // problem worth seeing, not a blank row.
    Unknown,
    Ok,
    Degraded,
    Down
}

public sealed record IntegrationHealth(
    string Name,
    HealthState State,
    string Detail,
    DateTime UpdatedUtc,
    DateTime? LastOkUtc,
    // Set by components that report on a timer. A poller that silently stops ticking still shows its
    // last cheerful message forever, which is exactly how the frozen album art went unnoticed for two
    // weeks — so the dock ages those out. Null for event-driven components, where silence is normal.
    TimeSpan? ExpectedInterval)
{
    public bool IsStale(DateTime nowUtc) =>
        ExpectedInterval is { } interval && nowUtc - UpdatedUtc > interval;
}

// Names are fixed so the dock always renders every row, including ones that have never reported.
public static class HealthComponents
{
    public const string Spotify = "Spotify";
    public const string Obs = "OBS";
    public const string StreamElements = "StreamElements";
    public const string TwitchChat = "Twitch chat";
    public const string YouTube = "YouTube";
    public const string EventSub = "EventSub";
    public const string ClashApi = "Clash API";

    public static readonly IReadOnlyList<string> DisplayOrder =
        [Spotify, Obs, StreamElements, TwitchChat, EventSub, YouTube, ClashApi];
}

public interface IHealthRegistry
{
    void Report(string name, HealthState state, string detail, TimeSpan? expectedInterval = null);
    IReadOnlyList<IntegrationHealth> Snapshot();
}

public sealed class HealthRegistry : IHealthRegistry
{
    private readonly ConcurrentDictionary<string, IntegrationHealth> _Entries = new();

    public HealthRegistry()
    {
        foreach (string name in HealthComponents.DisplayOrder)
            _Entries[name] = new IntegrationHealth(name, HealthState.Unknown, "No report yet.",
                DateTime.UtcNow, null, null);
    }

    public void Report(string name, HealthState state, string detail, TimeSpan? expectedInterval = null)
    {
        DateTime now = DateTime.UtcNow;

        _Entries.AddOrUpdate(
            name,
            _ => new IntegrationHealth(name, state, detail, now, state == HealthState.Ok ? now : null, expectedInterval),
            (_, previous) => previous with
            {
                State = state,
                Detail = detail,
                UpdatedUtc = now,
                // Keeping the last good moment is what turns "it is down" into "it has been down since
                // 19:42" — the difference between noticing and diagnosing.
                LastOkUtc = state == HealthState.Ok ? now : previous.LastOkUtc,
                ExpectedInterval = expectedInterval ?? previous.ExpectedInterval
            });
    }

    public IReadOnlyList<IntegrationHealth> Snapshot()
    {
        List<IntegrationHealth> ordered = [];

        foreach (string name in HealthComponents.DisplayOrder)
            if (_Entries.TryGetValue(name, out IntegrationHealth? known)) ordered.Add(known);

        // Anything reported under a name not in DisplayOrder still shows, just after the known ones.
        ordered.AddRange(_Entries.Values
            .Where(e => !HealthComponents.DisplayOrder.Contains(e.Name))
            .OrderBy(e => e.Name));

        return ordered;
    }
}
