using System.Security.Cryptography;
using System.Text.Json;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.Common;
using SpekkieTwitchBot.Systems.Overlay;
using SpekkieTwitchBot.Systems.Twitch.Models.Giveaway;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Giveaway;

/// <summary>
/// Persisted pool of giveaway entrants, one entry per viewer. Stored in
/// <c>Output/Twitch/giveaway-entries.json</c> so a restart mid-giveaway doesn't lose entries.
/// </summary>
public sealed class GiveawayService
{
    private static readonly string DefaultFilePath =
        Path.Combine(BotPaths.BaseDir, "Output", "Twitch", "giveaway-entries.json");

    private readonly List<GiveawayEntry> _entries = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Logger _log;
    private readonly string _filePath;

    // filePath is optional so tests can target a temp file; DI honours the default value.
    public GiveawayService(Logger log, string? filePath = null)
    {
        _log = log;
        _filePath = filePath ?? DefaultFilePath;
        Load();
    }

    /// <summary>Adds the viewer to the pool. Returns whether they were new, and the pool size.</summary>
    public async Task<(bool Added, int Count)> EnterAsync(GiveawayEntry entry, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Keyed on the user id: display names can change mid-giveaway.
            if (_entries.Any(e => e.UserId == entry.UserId))
                return (false, _entries.Count);

            _entries.Add(entry);
            await PersistAsync(ct);
            return (true, _entries.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Picks a random winner and removes them, so drawing again yields someone else.
    /// Winner is null if the pool is empty.
    /// </summary>
    public async Task<(GiveawayEntry? Winner, int Remaining)> DrawAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_entries.Count == 0) return (null, 0);

            int index = RandomNumberGenerator.GetInt32(_entries.Count);
            GiveawayEntry winner = _entries[index];
            _entries.RemoveAt(index);
            await PersistAsync(ct);
            return (winner, _entries.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Empties the pool, ready for a new giveaway.</summary>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _entries.Clear();
            await PersistAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops entries from before the cutoff. Returns how many were removed.</summary>
    public async Task<int> RemoveOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            int removed = _entries.RemoveAll(e => e.EnteredAt < cutoff);
            if (removed > 0) await PersistAsync(ct);
            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PersistAsync(CancellationToken ct)
    {
        try
        {
            string json = JsonSerializer.Serialize(_entries, OverlayJson.Options);
            await OverlayJson.WriteAtomicAsync(_filePath, json, ct);
        }
        catch (Exception ex)
        {
            _log.LogError($"[Giveaway] Failed to persist entries: {ex.Message}");
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            string json = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json)) return;

            List<GiveawayEntry>? loaded = JsonSerializer.Deserialize<List<GiveawayEntry>>(json, OverlayJson.Options);
            if (loaded == null) return;

            // Entries saved before EnteredAt existed can't be newer than the file they are in.
            DateTimeOffset savedAt = File.GetLastWriteTimeUtc(_filePath);
            _entries.AddRange(loaded.Select(e => e.EnteredAt == default ? e with { EnteredAt = savedAt } : e));
        }
        catch (Exception ex)
        {
            _log.LogError($"[Giveaway] Failed to load entries: {ex.Message}");
        }
    }
}
