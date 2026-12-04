namespace SpekkieTwitchBot.Systems.Twitch.Infrastructure;

/// <summary>
/// Exponential backoff with jitter for socket reconnects: ~0.5s, 1s, 2s, 4s … capped at 30s.
/// The jitter keeps several sockets that dropped together from retrying in lockstep.
/// </summary>
public sealed class ReconnectBackoff
{
    private const int MaxAttempt = 8;
    private const int CapMs = 30_000;

    private int _Attempt;

    /// <summary>How many attempts the current outage is up to. Reset by <see cref="Reset"/>.</summary>
    public int Attempt => _Attempt;

    public TimeSpan Next()
    {
        _Attempt = Math.Min(_Attempt + 1, MaxAttempt);
        double baseMs = Math.Pow(2, _Attempt) * 250;
        int jitter = Random.Shared.Next(0, 250);
        // Clamp before adding jitter, or every capped attempt is exactly CapMs and sockets lockstep.
        return TimeSpan.FromMilliseconds(Math.Min(baseMs, CapMs - 250) + jitter);
    }

    /// <summary>Call on a successful connect, so the next outage starts from a short delay again.</summary>
    public void Reset() => _Attempt = 0;
}
