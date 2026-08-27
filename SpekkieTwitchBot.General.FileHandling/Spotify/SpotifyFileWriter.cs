using System.Net;
using SpekkieTwitchBot.General.FileHandling.Common;
using SpekkieTwitchBot.General.FileHandling.Common.Interface;

namespace SpekkieTwitchBot.General.FileHandling.Spotify;

public class SpotifyFileWriter(ITextFileWriter fileWriter)
{
    private const string OutputDir = "/Output/Spotify";
    
    private static readonly string BaseDir = BotPaths.BaseDir;

    // Spotify can hand back a rotated refresh_token on any refresh; if it is not persisted the
    // bot keeps presenting the superseded one and eventually fails with invalid_grant.
    public virtual void WriteSpotifyAuthFile(string json)
    {
        fileWriter.Write(SpotifyFileReader.SpotifyAuthFilePath, json);
    }

    // Takes the two fields separately: callers used to hand over "<title> by <artist>" and this method
    // split it back apart, which mangled any track whose own title contains " by ".
    public virtual void WriteSongFile(string title, string artist)
    {
        fileWriter.Write($"{BaseDir}{OutputDir}{Path.DirectorySeparatorChar}currentTitle.txt", title);
        fileWriter.Write($"{BaseDir}{OutputDir}{Path.DirectorySeparatorChar}currentArtist.txt", artist);
    }

    public void WriteNowPlayingHtml(string title, string artist, int reloadDelayMs)
    {
        string safeTitle = WebUtility.HtmlEncode(title);
        string safeArtist = WebUtility.HtmlEncode(artist);

        string html = $$"""
            <!DOCTYPE html>
            <html>
            <head>
              <meta charset="utf-8">
              <style>
                * { margin: 0; padding: 0; box-sizing: border-box; }
                body {
                  background: transparent;
                  overflow: hidden;
                  animation: fadeIn 0.4s ease-in;
                }
                @keyframes fadeIn {
                  from { opacity: 0; transform: translateY(6px); }
                  to   { opacity: 1; transform: translateY(0); }
                }
                .card {
                  display: flex;
                  align-items: center;
                  gap: 12px;
                  padding: 10px;
                  background: rgba(15, 15, 15, 0.88);
                  border: 1px solid rgba(255, 255, 255, 0.10);
                  box-shadow: 0 4px 14px rgba(0, 0, 0, 0.55);
                  border-radius: 10px;
                  width: 336px;
                }
                .art {
                  width: 64px;
                  height: 64px;
                  border-radius: 6px;
                  object-fit: cover;
                  flex-shrink: 0;
                }
                .info { display: flex; flex-direction: column; gap: 4px; }
                .clip { width: 240px; overflow: hidden; }
                .text {
                  font-family: 'Supercell Magic', sans-serif;
                  white-space: nowrap;
                  display: inline-block;
                }
                .title { font-size: 16px; font-weight: bold; color: #ffffff; }
                .artist { font-size: 13px; color: #cccccc; }
                @keyframes marquee {
                  0%,  15% { transform: translateX(0); }
                  85%, 100% { transform: translateX(var(--scroll-dist)); }
                }
                .scrolling { animation: marquee 8s ease-in-out infinite; }
              </style>
            </head>
            <body>
              <div class="card">
                <img class="art" src="currentsong.png" onerror="this.style.display='none'">
                <div class="info">
                  <div class="clip"><span class="text title">{{safeTitle}}</span></div>
                  <div class="clip"><span class="text artist">{{safeArtist}}</span></div>
                </div>
              </div>
              <script>
                document.querySelectorAll('.text').forEach(span => {
                  const overflow = span.scrollWidth - span.parentElement.clientWidth;
                  if (overflow > 0) {
                    span.style.setProperty('--scroll-dist', `-${overflow}px`);
                    span.classList.add('scrolling');
                  }
                });
                setTimeout(() => location.reload(), {{reloadDelayMs}});
              </script>
            </body>
            </html>
            """;

        string path = $"{BaseDir}{OutputDir}{Path.DirectorySeparatorChar}nowplaying.html";
        using FileStream fs = new(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        using StreamWriter writer = new(fs);
        writer.Write(html);
    }

    // Deliberately a separate page from nowplaying.html: this one names faults and tells you to check a
    // setting, which must never reach viewers. Add it as an OBS *browser dock* or open it on a second
    // monitor — never as a scene source.
    public virtual void WriteSpotifyHealthHtml(bool healthy, string headline, string detail, string checkedAt)
    {
        string safeHeadline = WebUtility.HtmlEncode(headline);
        string safeDetail = WebUtility.HtmlEncode(detail);
        string safeCheckedAt = WebUtility.HtmlEncode(checkedAt);
        string accent = healthy ? "#3fb950" : "#f85149";
        string icon = healthy ? "&#9679;" : "&#9888;";

        string html = $$"""
            <!DOCTYPE html>
            <html>
            <head>
              <meta charset="utf-8">
              <title>Spotify health</title>
              <style>
                * { margin: 0; padding: 0; box-sizing: border-box; }
                body {
                  background: #0d1117;
                  color: #e6edf3;
                  font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
                  padding: 14px;
                }
                .row { display: flex; align-items: flex-start; gap: 10px; }
                .icon { color: {{accent}}; font-size: 20px; line-height: 1.2; }
                .headline { font-size: 15px; font-weight: 600; color: {{accent}}; }
                .detail { font-size: 13px; color: #9da7b3; margin-top: 6px; line-height: 1.45; }
                .stamp { font-size: 11px; color: #6e7681; margin-top: 10px; }
              </style>
            </head>
            <body>
              <div class="row">
                <div class="icon">{{icon}}</div>
                <div>
                  <div class="headline">{{safeHeadline}}</div>
                  <div class="detail">{{safeDetail}}</div>
                  <div class="stamp">checked {{safeCheckedAt}}</div>
                </div>
              </div>
              <script>setTimeout(() => location.reload(), 15000);</script>
            </body>
            </html>
            """;

        string path = $"{BaseDir}{OutputDir}{Path.DirectorySeparatorChar}spotify-health.html";
        using FileStream fs = new(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        using StreamWriter writer = new(fs);
        writer.Write(html);
    }

    public void WriteCurrentSongImage(byte[] imgBytes)
    {
        string imgPath = $"{BaseDir}{OutputDir}{Path.DirectorySeparatorChar}currentsong.png";

        try
        {
            using FileStream fileStream = new(imgPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);

            fileStream.Write(imgBytes, 0, imgBytes.Length);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error writing to the file: {ex.Message}");
        }
    }
}