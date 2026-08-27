using System.Net;
using SpekkieClassLibrary.Health;
using SpekkieTwitchBot.General.FileHandling.Common;

namespace SpekkieTwitchBot.General.FileHandling.Health;

// Streamer-facing, never a scene source: it names internal faults. Add it as an OBS browser dock or
// open it on a second monitor. Same reasoning as Output/Spotify/spotify-health.html.
public class HealthDockWriter
{
    private static readonly string BaseDir = BotPaths.BaseDir;

    public static string DockPath =>
        $"{BaseDir}{Path.DirectorySeparatorChar}Output{Path.DirectorySeparatorChar}General{Path.DirectorySeparatorChar}health.html";

    public virtual void Write(IReadOnlyList<IntegrationHealth> entries, DateTime nowUtc, DateTime nowLocal)
    {
        string rows = string.Join("\n", entries.Select(e => Row(e, nowUtc)));
        bool allGood = entries.All(e => e.State == HealthState.Ok && !e.IsStale(nowUtc));

        string html = $$"""
            <!DOCTYPE html>
            <html>
            <head>
              <meta charset="utf-8">
              <title>Bot health</title>
              <style>
                * { margin: 0; padding: 0; box-sizing: border-box; }
                body {
                  background: #0d1117;
                  color: #e6edf3;
                  font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
                  padding: 12px;
                  font-size: 13px;
                }
                .banner {
                  padding: 6px 10px;
                  border-radius: 6px;
                  margin-bottom: 10px;
                  font-weight: 600;
                  background: {{(allGood ? "#0f2e17" : "#3d1416")}};
                  color: {{(allGood ? "#3fb950" : "#f85149")}};
                }
                table { width: 100%; border-collapse: collapse; }
                td { padding: 6px 6px; border-bottom: 1px solid #1f2630; vertical-align: top; }
                td.dot { width: 14px; font-size: 15px; line-height: 1.1; }
                td.name { width: 110px; font-weight: 600; white-space: nowrap; }
                td.detail { color: #9da7b3; }
                .since { color: #6e7681; font-size: 11px; white-space: nowrap; text-align: right; }
                .foot { color: #6e7681; font-size: 11px; margin-top: 10px; }
              </style>
            </head>
            <body>
              <div class="banner">{{(allGood ? "&#9679; All integrations OK" : "&#9888; Something needs attention")}}</div>
              <table>
            {{rows}}
              </table>
              <div class="foot">refreshed {{WebUtility.HtmlEncode(nowLocal.ToString("HH:mm:ss"))}}</div>
              <script>setTimeout(() => location.reload(), 10000);</script>
            </body>
            </html>
            """;

        string path = DockPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using FileStream fs = new(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        using StreamWriter writer = new(fs);
        writer.Write(html);
    }

    private static string Row(IntegrationHealth e, DateTime nowUtc)
    {
        bool stale = e.IsStale(nowUtc);
        HealthState effective = stale && e.State == HealthState.Ok ? HealthState.Degraded : e.State;

        string detail = stale && e.State == HealthState.Ok
            ? $"No update for {Ago(nowUtc - e.UpdatedUtc)} — the poller may have stopped."
            : e.Detail;

        return $"""
                  <tr>
                    <td class="dot" style="color:{Colour(effective)}">{Dot(effective)}</td>
                    <td class="name">{WebUtility.HtmlEncode(e.Name)}</td>
                    <td class="detail">{WebUtility.HtmlEncode(detail)}</td>
                    <td class="since">{WebUtility.HtmlEncode(Since(e, nowUtc))}</td>
                  </tr>
                """;
    }

    private static string Colour(HealthState state) => state switch
    {
        HealthState.Ok => "#3fb950",
        HealthState.Degraded => "#d29922",
        HealthState.Down => "#f85149",
        _ => "#6e7681"
    };

    private static string Dot(HealthState state) => state switch
    {
        HealthState.Ok => "&#9679;",
        HealthState.Degraded => "&#9888;",
        HealthState.Down => "&#10007;",
        _ => "&#9675;"
    };

    // "down since 19:42" beats "down" — it says whether this just happened or has been true all stream.
    private static string Since(IntegrationHealth e, DateTime nowUtc)
    {
        if (e.State == HealthState.Ok && !e.IsStale(nowUtc)) return "";
        if (e.LastOkUtc is not { } lastOk) return "never OK";

        return $"OK {Ago(nowUtc - lastOk)} ago";
    }

    private static string Ago(TimeSpan span) => span switch
    {
        { TotalSeconds: < 90 } => $"{(int)span.TotalSeconds}s",
        { TotalMinutes: < 90 } => $"{(int)span.TotalMinutes}m",
        _ => $"{(int)span.TotalHours}h"
    };
}
