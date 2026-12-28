using SpekkieTwitchBot.General.FileHandling.Spotify;
using SpekkieTwitchBot.Systems.Twitch.Abstractions;
using SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands.Interfaces;
using SpekkieTwitchBot.Systems.Twitch.Abstractions.Auth;
using SpotifyAuthService;
using SpotifyAuthService.Auth;

namespace SpekkieTwitchBot.Systems.Twitch.Application.Features.Commands;

public class SpotifyCommandHandler(
    ISpotifyService spotifyService,
    SpotifyFileWriter spotifyFileWriter,
    ITwitchChannelInfoClient channelInfo,
    ILocalSpotifyClientProbe localProbe,
    ITwitchAuthTokenProvider tokens)
    : ISpotifyCommandHandler
{
    // Reads the name through the token provider like every other consumer in the codebase. Injecting a
    // bare TwitchGeneralFile does not work: DI builds it from its parameterless constructor and nothing
    // deserializes Twitch-General.json into that instance, so BroadcasterName is always null and the
    // broadcaster-only commands refuse everyone. ReadIdentityAsync caches, so this is not a file read
    // per command.
    // Fails closed on a missing or blank name: without the emptiness guard a blank setting makes the
    // comparison "" == "" succeed, handing broadcaster-only commands to an empty username.
    private async Task<bool> IsBroadcasterAsync(string username, CancellationToken ct)
    {
        string? broadcaster = (await tokens.ReadIdentityAsync(ct).ConfigureAwait(false)).BroadcasterName;

        return !string.IsNullOrWhiteSpace(broadcaster) &&
               username.Equals(broadcaster, StringComparison.OrdinalIgnoreCase);
    }

    private readonly HashSet<string> _SongRequestedThisStream = new(StringComparer.OrdinalIgnoreCase);
    private string? _CurrentStreamId;

    private const string Unavailable = "Spotify is unavailable right now, try again in a bit.";

    public Task<string> HandleGetCurrentSongCommand(CancellationToken cancellationToken = default) =>
        AnswerOrExcuseAsync(async () =>
        {
            NowPlayingResult nowPlaying = await spotifyService.GetNowPlayingAsync(cancellationToken).ConfigureAwait(false);

            return nowPlaying.Status switch
            {
                NowPlayingStatus.Playing => $"The current song is {nowPlaying.Display}",
                NowPlayingStatus.NothingPlaying => "Nothing is playing on Spotify right now.",
                _ => Unavailable
            };
        });

    public Task<string> HandleGetCurrentPlaylistCommand(CancellationToken cancellationToken = default) =>
        AnswerOrExcuseAsync(async () =>
        {
            string url = await spotifyService.GetCurrentlyPlayingPlaylistAsync(cancellationToken).ConfigureAwait(false);

            return string.IsNullOrWhiteSpace(url)
                ? "No playlist is playing on Spotify right now."
                : $"The current playlist is {url}";
        });

    // Nothing wraps the command dispatcher, so an auth or network failure here would surface as an
    // unhandled exception in the chat pipeline rather than as an answer to the viewer who asked.
    private static async Task<string> AnswerOrExcuseAsync(Func<Task<string>> answer)
    {
        try
        {
            return await answer().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SpotifyAuthException or HttpRequestException or TaskCanceledException)
        {
            return Unavailable;
        }
    }

    public async Task<string> HandlePauseMusicCommand(CancellationToken cancellationToken = default)
    {
        bool success = await spotifyService.PausePlayerAsync(cancellationToken).ConfigureAwait(false);
        return success ? "Player paused..." : "Player not paused due to an error...";
    }

    public async Task<string> HandleResumeMusicCommand(CancellationToken cancellationToken = default)
    {
        bool success = await spotifyService.ResumePlayerAsync(cancellationToken).ConfigureAwait(false);
        return success ? "Player resumed..." : "Player not resumed due to an error...";
    }

    public async Task<string> HandleNextSongCommand(CancellationToken cancellationToken = default)
    {
        bool success = await spotifyService.SkipNextSongAsync(cancellationToken).ConfigureAwait(false);
        await RefreshSongFileAsync(cancellationToken).ConfigureAwait(false);

        return success
            ? "Skipped to the next song..."
            : "Failed to skip to the next song...";
    }

    public async Task<string> HandlePrevSongCommand(CancellationToken cancellationToken = default)
    {
        bool success = await spotifyService.SkipPrevSongAsync(cancellationToken).ConfigureAwait(false);
        await RefreshSongFileAsync(cancellationToken).ConfigureAwait(false);

        return success
            ? "Skipped to the previous song..."
            : "Failed to skip to the previous song...";
    }

    // Nudges the overlay straight after a skip instead of waiting for the next poll. A failed lookup
    // leaves the existing files alone — the background poller owns recovery.
    private async Task RefreshSongFileAsync(CancellationToken ct)
    {
        NowPlayingResult nowPlaying = await spotifyService.GetNowPlayingAsync(ct).ConfigureAwait(false);
        if (nowPlaying.Status == NowPlayingStatus.Unavailable) return;

        spotifyFileWriter.WriteSongFile(nowPlaying.Title, nowPlaying.Artist);
    }

    public async Task<string> HandlePlaySpecificSongCommand(string song, string username, CancellationToken cancellationToken = default, bool verifiedBroadcaster = false)
    {
        if (!verifiedBroadcaster && !await IsBroadcasterAsync(username, cancellationToken).ConfigureAwait(false))
            return "This command is only available for the broadcaster.";

        bool success = await spotifyService.PlaySpecificSongAsync(song, cancellationToken);
        return success ? $"started song: {song}" : $"failed to start song: {song}";
    }

    // Answers with the same verdict as the health page, so chat and the dock can never disagree. It is
    // the only way to tell "Spotify is paused" from "Spotify is playing but the bot cannot see it" —
    // the private-session state, which otherwise just looks like an empty overlay.
    public async Task<string> HandleSpotifyHealthCommand(string username, CancellationToken cancellationToken = default, bool verifiedBroadcaster = false)
    {
        if (!verifiedBroadcaster && !await IsBroadcasterAsync(username, cancellationToken).ConfigureAwait(false))
            return "This command is only available for the broadcaster.";

        return await AnswerOrExcuseAsync(async () =>
        {
            NowPlayingResult nowPlaying = await spotifyService.GetNowPlayingAsync(cancellationToken).ConfigureAwait(false);

            // Only ask the local app when Spotify claims nothing is playing — the one case they can disagree.
            LocalSpotifyState local = nowPlaying.IsPlaying ? LocalSpotifyState.Unknown : localProbe.Probe();
            SpotifyHealthReport report = SpotifyDiagnosis.Evaluate(nowPlaying, local);

            return $"{(report.Healthy ? "✅" : "⚠️")} {report.Headline} — {report.Detail}";
        }).ConfigureAwait(false);
    }

    public async Task<string> HandleGetQueueCommand(CancellationToken cancellationToken = default)
    {
        string queue = await spotifyService.GetQueueAsync(cancellationToken);
        return $"current queue: {queue}";
    }

    public async Task<string> HandleSongRequestCommand(string input, string userId, string username, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input))
            return $"@{username} Usage: !sr <song name or Spotify link>";

        string? streamId = await channelInfo.GetCurrentStreamIdAsync(ct);
        if (streamId != _CurrentStreamId)
        {
            _CurrentStreamId = streamId;
            _SongRequestedThisStream.Clear();
        }

        if (!_SongRequestedThisStream.Add(userId))
            return $"@{username} You can only use !sr once per stream. On Twitch, the channel point reward lets you request more songs!";

        string result = await spotifyService.AddSongToQueueAsync(input, ct);
        bool success = !result.Equals("Error", StringComparison.OrdinalIgnoreCase);

        if (!success)
            _SongRequestedThisStream.Remove(userId);

        return success
            ? $"@{username} Successfully added {result} to the queue!"
            : $"@{username} Failed to add song to the queue";
    }
}