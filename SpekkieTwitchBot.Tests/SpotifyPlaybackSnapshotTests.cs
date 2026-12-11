using System.Net;
using Moq;
using SpekkieClassLibrary.Spotify.Auth;
using SpekkieTwitchBot.General.FileHandling;
using SpotifyAuthService;
using SpotifyAuthService.General;
using AuthService = SpotifyAuthService.Auth.SpotifyAuthService;

namespace SpekkieTwitchBot.Tests;

// Covers the three failures behind "the overlay shows '-' and !song says 'The current song is  by  '":
// a poll that could not tell "nothing playing" from "call failed", write verbs that never retried an
// expired token, and one poll costing three identical GETs.
public class SpotifyPlaybackSnapshotTests
{
    private const string Url = "https://api.spotify.com/v1/me/player/currently-playing";

    private readonly Mock<AuthService> _Auth = new(MockBehavior.Loose, null!, null!, null!, null!);
    private readonly Mock<Logger> _Logger = new(MockBehavior.Loose, null!);
    private readonly RecordingHandler _Handler = new();

    public SpotifyPlaybackSnapshotTests()
    {
        SpotifyAuth auth = new() { ClientId = "client-id", ClientSecret = "secret", RefreshToken = "refresh", Token = "access" };
        _Auth.Setup(a => a.GetSpotifyAuth()).Returns(auth);
        _Auth.Setup(a => a.FixAuth(It.IsAny<SpotifyAuth>())).ReturnsAsync(auth);
        _Auth.Setup(a => a.GetAuthFileStampUtc()).Returns(new DateTime(2026, 8, 27, 12, 0, 0, DateTimeKind.Utc));
    }

    private CustomSpotifyHttpClient CreateClient() =>
        new(new HttpClient(_Handler), _Auth.Object, _Logger.Object);

    private static string TrackJson(string title, string artist) => $$"""
        {
          "is_playing": true,
          "progress_ms": 42000,
          "timestamp": 1786800000000,
          "currently_playing_type": "track",
          "item": {
            "name": "{{title}}",
            "duration_ms": 210000,
            "artists": [ { "name": "{{artist}}" } ],
            "album": { "name": "An Album", "images": [ { "url": "https://img.invalid/a.png" } ] }
          }
        }
        """;

    // 204 is what Spotify returns with no active device — the exact state the live bot was in.
    [Fact]
    public async Task NoContent_ReportsNothingPlayingRatherThanAFailure()
    {
        _Handler.Enqueue(HttpStatusCode.NoContent, "");

        PlaybackSnapshot snapshot = await CreateClient().GetPlaybackSnapshotAsync(Url, TestContext.Current.CancellationToken);

        Assert.Equal(NowPlayingStatus.NothingPlaying, snapshot.Status);
        Assert.Null(snapshot.Track);
        _Logger.Verify(l => l.LogError(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task ErrorResponse_ReportsUnavailableAndLogsTheStatus(HttpStatusCode status)
    {
        _Handler.Enqueue(status, """{"error":{"status":429,"message":"rate limited"}}""");

        PlaybackSnapshot snapshot = await CreateClient().GetPlaybackSnapshotAsync(Url, TestContext.Current.CancellationToken);

        // The old code turned every one of these into a silent null, indistinguishable from an idle player.
        Assert.Equal(NowPlayingStatus.Unavailable, snapshot.Status);
        _Logger.Verify(l => l.LogError(It.Is<string>(m => m.Contains(((int)status).ToString()))), Times.Once);
    }

    [Fact]
    public async Task PlayingTrack_IsParsedFromASingleRequest()
    {
        _Handler.Enqueue(HttpStatusCode.OK, TrackJson("U Are The High", "Coone"));

        PlaybackSnapshot snapshot = await CreateClient().GetPlaybackSnapshotAsync(Url, TestContext.Current.CancellationToken);

        Assert.Equal(NowPlayingStatus.Playing, snapshot.Status);
        Assert.Equal("U Are The High", snapshot.Track!.Name);
        Assert.Equal(42000, snapshot.Playable!.ProgressMs);

        NowPlayingResult nowPlaying = snapshot.ToNowPlaying();
        Assert.Equal("U Are The High by Coone", nowPlaying.Display);

        // Was three GETs of the same URL per poll: playable + track, and the playable re-fetched the track.
        Assert.Equal(1, _Handler.RequestCount);
    }

    // An episode or an ad answers 200 with a null item; rendering that as "playing" is what produced " by ".
    [Fact]
    public async Task SuccessWithoutAnItem_ReportsNothingPlaying()
    {
        _Handler.Enqueue(HttpStatusCode.OK, """{"is_playing":true,"currently_playing_type":"episode","item":null}""");

        PlaybackSnapshot snapshot = await CreateClient().GetPlaybackSnapshotAsync(Url, TestContext.Current.CancellationToken);

        Assert.Equal(NowPlayingStatus.NothingPlaying, snapshot.Status);
        Assert.Equal("", snapshot.ToNowPlaying().Display);
    }

    [Fact]
    public async Task MultipleArtists_AreJoined()
    {
        _Handler.Enqueue(HttpStatusCode.OK, """
            {"is_playing":true,"item":{"name":"Track","duration_ms":1000,
             "artists":[{"name":"A"},{"name":"B"}],"album":{"name":"Alb"}}}
            """);

        NowPlayingResult nowPlaying = (await CreateClient().GetPlaybackSnapshotAsync(Url, TestContext.Current.CancellationToken)).ToNowPlaying();

        Assert.Equal("A & B", nowPlaying.Artist);
        Assert.Equal("Track by A & B", nowPlaying.Display);
    }

    // The regression that silently broke !pause / !skip / !sr for the rest of every hour.
    [Theory]
    [InlineData("PUT")]
    [InlineData("POST")]
    public async Task ExpiredTokenOnAWriteVerb_ReauthorizesAndReplaysTheRequest(string method)
    {
        _Handler.Enqueue(HttpStatusCode.Unauthorized, """{"error":{"status":401,"message":"token expired"}}""");
        _Handler.Enqueue(HttpStatusCode.NoContent, "");

        CustomSpotifyHttpClient client = CreateClient();
        HttpResponseMessage response = method == "PUT"
            ? await client.PutAsync("https://api.spotify.com/v1/me/player/pause", null, TestContext.Current.CancellationToken)
            : await client.PostAsync("https://api.spotify.com/v1/me/player/next", null, TestContext.Current.CancellationToken);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(2, _Handler.RequestCount);
        _Auth.Verify(a => a.FixAuth(It.IsAny<SpotifyAuth>()), Times.Exactly(2));
    }

    [Fact]
    public async Task WriteVerbWithABody_ReplaysThatBodyOnRetry()
    {
        _Handler.Enqueue(HttpStatusCode.Unauthorized, "");
        _Handler.Enqueue(HttpStatusCode.OK, "");

        await CreateClient().PutAsync("https://api.spotify.com/v1/me/player/play",
            new StringContent("""{"uris":["spotify:track:x"]}"""), TestContext.Current.CancellationToken);

        // An HttpContent instance can only be sent once, so the retry needs a buffered copy - without
        // it the replay throws instead of reaching Spotify.
        Assert.Equal(2, _Handler.RequestCount);
        Assert.Equal("""{"uris":["spotify:track:x"]}""", _Handler.Bodies[1]);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode status, string body)> _Responses = new();

        public int RequestCount { get; private set; }
        public List<string> Bodies { get; } = [];

        public void Enqueue(HttpStatusCode status, string body) => _Responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));

            (HttpStatusCode status, string body) = _Responses.Count > 0
                ? _Responses.Dequeue()
                : (HttpStatusCode.OK, "");

            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
