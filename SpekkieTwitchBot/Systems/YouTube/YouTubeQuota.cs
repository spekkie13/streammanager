using System.Text.Json;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.Common;

namespace SpekkieTwitchBot.Systems.YouTube;

/// <summary>
/// Local estimate of the daily YouTube API quota. Google has no endpoint that reports usage, and
/// running out means going deaf mid-stream, so the bot counts for itself. Persisted because the
/// quota belongs to the day, not to the process.
/// </summary>
public sealed class YouTubeQuota
{
    public const int DailyLimit = 10_000;
    public const int ReadChatCost = 5;
    public const int SendCost = 20;
    public const int LookupCost = 1;

    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private readonly object _gate = new();
    private readonly Logger _log;
    private readonly string _path;
    private readonly TimeProvider _time;
    private Usage _usage = new("", 0);

    private sealed record Usage(string Day, int Used);

    public YouTubeQuota(Logger log, string? path = null, TimeProvider? time = null)
    {
        _log = log;
        _path = path ?? Path.Combine(BotPaths.BaseDir, "Output", "YouTube", "quota.json");
        _time = time ?? TimeProvider.System;
        try
        {
            if (File.Exists(_path))
                _usage = JsonSerializer.Deserialize<Usage>(File.ReadAllText(_path)) ?? _usage;
        }
        catch (Exception ex)
        {
            _log.LogError($"[YouTube] Failed to load quota usage: {ex.Message}");
        }
    }

    public int Remaining
    {
        get { lock (_gate) { RollOver(); return Math.Max(0, DailyLimit - _usage.Used); } }
    }

    /// <summary>Records the cost, unless it would eat into the units reserved for more important calls.</summary>
    public bool TrySpend(int units, int reserve = 0)
    {
        lock (_gate)
        {
            RollOver();
            if (DailyLimit - _usage.Used - units < reserve) return false;
            _usage = _usage with { Used = _usage.Used + units };
            Save();
            return true;
        }
    }

    /// <summary>Google says the quota is gone, whatever our own count was.</summary>
    public void MarkExhausted()
    {
        lock (_gate)
        {
            RollOver();
            _usage = _usage with { Used = DailyLimit };
            Save();
        }
    }

    // The quota resets at midnight Pacific Time.
    private void RollOver()
    {
        string today = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), Pacific).ToString("yyyy-MM-dd");
        if (_usage.Day != today) _usage = new Usage(today, 0);
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_usage));
        }
        catch (Exception ex)
        {
            _log.LogError($"[YouTube] Failed to save quota usage: {ex.Message}");
        }
    }
}
