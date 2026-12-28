using System.Text.Json;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.Common;

namespace SpekkieTwitchBot.Systems.YouTube;

/// <summary>
/// Approximates watch time as the time since a viewer's first chat message this stream. YouTube
/// doesn't expose who is watching, so somebody who only lurks can't be seen at all.
/// Persisted so a bot restart mid-stream doesn't send everyone back to zero.
/// </summary>
public sealed class WatchTimeTracker
{
    private readonly object _gate = new();
    private readonly Logger _log;
    private readonly string _path;
    private State _state = new("", new Dictionary<string, DateTimeOffset>());

    private sealed record State(string BroadcastId, Dictionary<string, DateTimeOffset> FirstSeen);

    public WatchTimeTracker(Logger log, string? path = null)
    {
        _log = log;
        _path = path ?? Path.Combine(BotPaths.BaseDir, "Output", "YouTube", "watch-time.json");
        try
        {
            if (File.Exists(_path))
                _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? _state;
        }
        catch (Exception ex)
        {
            _log.LogError($"[YouTube] Failed to load watch time: {ex.Message}");
        }
    }

    /// <summary>Starts from zero for a new broadcast, and carries on if it's the one we already knew.</summary>
    public void BeginStream(string broadcastId)
    {
        lock (_gate)
        {
            if (_state.BroadcastId == broadcastId) return;
            _state = new State(broadcastId, new Dictionary<string, DateTimeOffset>());
            Save();
        }
    }

    public void Seen(string userId, DateTimeOffset at)
    {
        lock (_gate)
        {
            if (_state.FirstSeen.TryAdd(userId, at)) Save();
        }
    }

    public TimeSpan WatchTime(string userId, DateTimeOffset now)
    {
        lock (_gate)
            return _state.FirstSeen.TryGetValue(userId, out DateTimeOffset first) && now > first ? now - first : TimeSpan.Zero;
    }

    /// <summary>Forgets viewers first seen before the cutoff. Returns how many were removed.</summary>
    public int RemoveOlderThan(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            List<string> expired = _state.FirstSeen.Where(p => p.Value < cutoff).Select(p => p.Key).ToList();
            foreach (string userId in expired) _state.FirstSeen.Remove(userId);
            if (expired.Count > 0) Save();
            return expired.Count;
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_state));
        }
        catch (Exception ex)
        {
            _log.LogError($"[YouTube] Failed to save watch time: {ex.Message}");
        }
    }
}
