using SpekkieClassLibrary.Spotify.Song;

namespace SpotifyAuthService;

// Why this exists: every now-playing lookup used to collapse into a single string, so "nothing is
// playing" and "Spotify could not be reached" both rendered as " by " — an idle player and a broken
// integration were indistinguishable in chat, on the overlay, and in the log. Callers need to tell
// them apart to decide what to say and whether to overwrite the overlay files.
public enum NowPlayingStatus
{
    Playing,

    // Spotify answered, and the account genuinely has nothing playing (204, or no active device).
    NothingPlaying,

    // The lookup failed: auth error, rate limit, 5xx, unparseable body. The previous overlay values
    // are more useful than blanking them, so callers should leave what is on screen alone.
    Unavailable
}

public sealed record NowPlayingResult(NowPlayingStatus Status, string Title, string Artist, FullTrack? Track = null)
{
    public static readonly NowPlayingResult NothingPlaying = new(NowPlayingStatus.NothingPlaying, "", "");
    public static readonly NowPlayingResult Unavailable = new(NowPlayingStatus.Unavailable, "", "");

    public bool IsPlaying => Status == NowPlayingStatus.Playing;

    // Chat-facing "Title by Artist". Only meaningful when IsPlaying.
    public string Display => string.IsNullOrWhiteSpace(Artist) ? Title : $"{Title} by {Artist}";

    public static NowPlayingResult FromTrack(FullTrack track)
    {
        string artists = string.Join(" & ",
            (track.Artists ?? []).Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)));

        return new NowPlayingResult(NowPlayingStatus.Playing, track.Name ?? "", artists, track);
    }
}

// What a single poll of the currently-playing endpoint found, parsed from one response.
public sealed record PlaybackSnapshot(NowPlayingStatus Status, CurrentlyPlaying? Playable, FullTrack? Track)
{
    public static readonly PlaybackSnapshot NothingPlaying = new(NowPlayingStatus.NothingPlaying, null, null);
    public static readonly PlaybackSnapshot Unavailable = new(NowPlayingStatus.Unavailable, null, null);

    public NowPlayingResult ToNowPlaying() => Status switch
    {
        NowPlayingStatus.Playing when Track is not null => NowPlayingResult.FromTrack(Track),
        NowPlayingStatus.Unavailable => NowPlayingResult.Unavailable,
        _ => NowPlayingResult.NothingPlaying
    };
}
