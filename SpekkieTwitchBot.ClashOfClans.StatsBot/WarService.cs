using SpekkieClassLibrary.Health;
using System.Globalization;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using SpekkieClassLibrary.ClashOfClans.Ccn;
using SpekkieClassLibrary.ClashOfClans.War;
using SpekkieClassLibrary.Constants;
using SpekkieClassLibrary.Events;
using SpekkieClassLibrary.Overlay;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.Clash;

namespace SpekkieTwitchBot.ClashOfClans.StatsBot;

public class WarService(
    ClashFileReader reader,
    ClashFileWriter writer,
    ClashFileManager manager,
    CocHttpClient client,
    CcnHttpClient ccnClient,
    WarStatus warStatus,
    IStreamEventBus eventBus,
    Logger logger,
    IHealthRegistry health,
    IFeatureFlagService featureFlags)
    : BackgroundService, IWarService
{
    private readonly Dictionary<string, byte[]> _LogoCache = new();
    private string? _LastWarState;
    private volatile RunTimeWar? _LastKnownWar;

    public bool IsWarActive => _LastWarState is "preparation" or "inWar";
    public RunTimeWar? LastKnownWar => _LastKnownWar;
    private CancellationTokenSource? _WatcherDebounce;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        StartFileWatchers(stoppingToken);
        await FetchWar();

        while (!stoppingToken.IsCancellationRequested)
        {
            await FetchWar();
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    private void StartFileWatchers(CancellationToken stoppingToken)
    {
        string dir = ClashConstants.OutputDir;
        WatchFile(dir, "clan tag.txt", stoppingToken);
    }

    private void WatchFile(string dir, string file, CancellationToken stoppingToken)
    {
        FileSystemWatcher watcher = new(dir, file)
        {
            NotifyFilter = NotifyFilters.LastWrite,
            EnableRaisingEvents = true
        };
        watcher.Changed += (_, _) => OnTagFileChanged(stoppingToken);
        stoppingToken.Register(watcher.Dispose);
    }

    private void OnTagFileChanged(CancellationToken stoppingToken)
    {
        _WatcherDebounce?.Cancel();
        _WatcherDebounce?.Dispose();
        _WatcherDebounce = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        CancellationTokenSource cts = _WatcherDebounce;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, cts.Token);
                logger.LogInfo("[CoC] Tag file changed — triggering immediate war fetch");
                await FetchWar();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                logger.LogError($"[CoC] Error on tag file change: {ex.Message}");
            }
        }, cts.Token);
    }

    public void SetWarMode(WarDisplayMode mode)
    {
        warStatus.Mode = mode;
        Console.WriteLine($"War display mode: {mode}");
    }

    private async Task FetchWar()
    {
        try
        {
            string clanTagPath = $"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}clan tag.txt";
            string clanTag = (await reader.ReadAsync(clanTagPath)).Replace("\r", "").Replace("\n", "").Trim();

            if (string.IsNullOrEmpty(clanTag))
            {
                logger.LogWarning("[CoC] Clan tag is empty — skipping war fetch");
                health.Report(HealthComponents.ClashApi, HealthState.Degraded,
                    "No clan tag configured — war fetch skipped.", TimeSpan.FromMinutes(2));
                return;
            }

            RunTimeWar? runTimeWar = await client.FetchWar(clanTag);
            if (runTimeWar != null)
                await ProcessWar(runTimeWar);

            // The war poll runs on a 15s loop, so silence past a couple of minutes means the loop has
            // stopped rather than the clan simply not being in war.
            health.Report(HealthComponents.ClashApi, HealthState.Ok,
                runTimeWar == null ? "Reachable, no war data returned." : "Reachable.",
                TimeSpan.FromMinutes(2));
        }
        catch (Exception e)
        {
            logger.LogError(e.StackTrace ?? e.Message);
            // The CoC API key is IP-bound, so this trips whenever the home IP changes — a failure that
            // otherwise only shows up as a stale war overlay.
            health.Report(HealthComponents.ClashApi, HealthState.Down,
                $"Fetch failed: {e.Message}", TimeSpan.FromMinutes(2));
        }
    }

    private async Task ProcessWar(RunTimeWar runTimeWar)
    {
        if (!featureFlags.IsEnabled("War")) return;
        if (runTimeWar.Clan == null || runTimeWar.Opponent == null)
        {
            logger.LogWarning("No war detected...");
            if (_LastWarState != "notInWar")
            {
                _LastWarState = "notInWar";
                await eventBus.PublishAsync(new WarStateChangedEvent("notInWar", null, null));
            }
            return;
        }

        // A "notInWar" response comes back as a placeholder: clan blocks present but empty (no name,
        // null Members). Publishing that as the last known war blanks the overlay and used to make the
        // 5-second overlay writer throw every tick, so only keep wars that actually carry a roster.
        if (HasRoster(runTimeWar))
            _LastKnownWar = runTimeWar;

        switch (runTimeWar.State)
        {
            case "preparation":
            case "inWar":
                logger.LogInfo($"Tracking war: {runTimeWar.Clan.Name} vs {runTimeWar.Opponent.Name}, Status: {ClashConstants.WarStatus[runTimeWar.State.ToUpper()]}");
                break;
            default:
                // The placeholder response carries no clan name, so fall back to the tag / a generic label.
                string clanLabel = new[] { runTimeWar.Clan.Name, runTimeWar.Clan.Tag }
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "Clan";
                logger.LogInfo($"{clanLabel} is currently not in war");
                break;
        }
        logger.LogInfo("Updated: " + DateTime.Now);

        if (runTimeWar.State != _LastWarState)
        {
            _LastWarState = runTimeWar.State;
            await eventBus.PublishAsync(new WarStateChangedEvent(runTimeWar.State, runTimeWar.Clan.Name, runTimeWar.Opponent.Name));
        }

        if (runTimeWar.State == "preparation" && manager.IsNewWar(runTimeWar.PreparationStartTime))
        {
            Console.WriteLine("New war detected, resetting war files...");
            _LogoCache.Clear();
            manager.ResetWarFiles();
            manager.SaveWarId(runTimeWar.PreparationStartTime);
        }

        if (runTimeWar.State is "preparation" or "inWar")
        {
            await ProcessTeam(clan: runTimeWar.Clan, team: "home", teamFolder: ClashConstants.HomeFolder);
            await ProcessTeam(clan: runTimeWar.Opponent, team: "away", teamFolder: ClashConstants.AwayFolder);
            await WriteWarJson(runTimeWar);
            await WriteWarRoster(runTimeWar);
        }
    }

    private static bool HasRoster(RunTimeWar war) =>
        war.Clan?.Members is { Count: > 0 } && war.Opponent?.Members is { Count: > 0 };

    // Stable roster (identity only) for the Live Attack Spotlight: lets the operator map a StreamDeck
    // button (team + map position) to a player. Live attack stats live in active-player.json, written
    // by the overlay layer — never here.
    private Task WriteWarRoster(RunTimeWar war)
    {
        WarRoster roster = SpotlightMapper.BuildRoster(
            war, DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

        string path = $"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}war-roster.json";
        string json = JsonConvert.SerializeObject(roster, new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            Formatting = Formatting.Indented
        });
        return writer.WriteAsync(path, json);
    }

    private Task WriteWarJson(RunTimeWar war)
    {
        var data = new
        {
            home = BuildTeamJson(war.Clan, "home"),
            away = BuildTeamJson(war.Opponent, "away")
        };
        string path = $"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}war-data.json";
        return writer.WriteAsync(path, JsonConvert.SerializeObject(data));
    }

    private static object BuildTeamJson(RunTimeClan clan, string team) => new
    {
        name = clan.Name,
        logo = $"logo {team}.png",
        score = clan.Stars,
        pct = Math.Round(clan.DestructionPercentage, 2).ToString("F2") + "%",
        players = clan.Members
            .OrderBy(m => m.MapPosition)
            .Select(m =>
            {
                RunTimeAttack? atk = m.Attacks?.FirstOrDefault();
                return new
                {
                    name = m.Name,
                    mapPosition = m.MapPosition,
                    stars = atk != null ? (int?)atk.Stars : null,
                    pct = atk != null ? (string?)(atk.DestructionPercentage + "%") : null,
                    time = atk != null
                        ? $"{(int)atk.Duration / 60}:{(int)atk.Duration % 60:D2}"
                        : ""
                };
            })
            .ToList()
    };

    private async Task<byte[]> GetTeamLogoAsync(RunTimeClan clan)
    {
        if (_LogoCache.TryGetValue(clan.Tag, out byte[]? cached))
            return cached;

        CcnClanInfo? ccnInfo = await ccnClient.GetClanInfoAsync(clan.Tag);
        byte[] logo;
        if (!string.IsNullOrEmpty(ccnInfo?.LogoUrl))
        {
            logger.LogInfo($"[CCN] Using CCN logo for '{clan.Name}'");
            logo = await client.GetByteArrayAsync(ccnInfo.LogoUrl);
        }
        else
        {
            logger.LogInfo($"[CCN] '{clan.Name}' not found on CCN, using CoC badge");
            logo = await client.GetByteArrayAsync(clan.BadgeUrls.Large);
        }

        _LogoCache[clan.Tag] = logo;
        return logo;
    }

    private async Task ProcessTeam(RunTimeClan clan, string team, string teamFolder)
    {
        byte[] logo = await GetTeamLogoAsync(clan);
        manager.CreateTeamLogoFile(logo, team);
        await writer.WriteAsync($"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}{team} name.txt", clan.Name);
        await manager.WritePlayerNames(clan, teamFolder);

        await writer.WriteAsync($"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}{team} score.txt", clan.Stars.ToString());
        string percentage = Math.Round(clan.DestructionPercentage, 2).ToString("F2");
        await writer.WriteAsync($"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}{team} percentage.txt", percentage + "%");

        foreach (RunTimeMember member in clan.Members)
        {
            string pictureName = teamFolder + $"{Path.DirectorySeparatorChar}hit " + member.MapPosition + ".png";
            if (member.Attacks == null)
            {
                CocHttpClient.LoadImage($"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}BaseImages{Path.DirectorySeparatorChar}Unhit_Base.png", pictureName);
                await writer.WriteAsync($"{teamFolder}{Path.DirectorySeparatorChar}hit {member.MapPosition}.txt", "0%");
                await writer.WriteAsync(teamFolder + $"{Path.DirectorySeparatorChar}hit " + member.MapPosition + " time.txt", "");
                continue;
            }
            string picToCopy = member.Attacks.First().Stars switch
            {
                0 => $"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}BaseImages{Path.DirectorySeparatorChar}0_star.png",
                1 => $"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}BaseImages{Path.DirectorySeparatorChar}1_star.png",
                2 => $"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}BaseImages{Path.DirectorySeparatorChar}2_star.png",
                3 => $"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}BaseImages{Path.DirectorySeparatorChar}3_star.png",
                _ => $"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}BaseImages{Path.DirectorySeparatorChar}Unhit_Base.png"
            };

            CocHttpClient.LoadImage(picToCopy, pictureName);
            string fileName = $"{teamFolder}{Path.DirectorySeparatorChar}hit {member.MapPosition}.txt";
            await writer.WriteAsync(fileName, member.Attacks.First().DestructionPercentage + "%");

            int minutes = (int)member.Attacks.First().Duration / 60;
            int seconds = (int)member.Attacks.First().Duration % 60;

            fileName = teamFolder + $"{Path.DirectorySeparatorChar}hit " + member.MapPosition + " time.txt";
            await writer.WriteAsync(fileName, $"{minutes}:{seconds.ToString().PadLeft(2, '0')}");
        }

        List<double> times = (from member in clan.Members
            from attack in member.Attacks ?? Enumerable.Empty<RunTimeAttack>()
            select attack.Duration).ToList();

        double avgTime = 0;
        if (times.Count > 0)
            avgTime = times.Average();

        int sec = (int)avgTime % 60;
        int min = (int)avgTime / 60;

        string averageTime = $"{min}:{sec.ToString().PadLeft(2, '0')}";
        await writer.WriteAsync($"{ClashConstants.OutputDir}{Path.DirectorySeparatorChar}{team} avg time.txt", averageTime);
    }

    public WarDisplayMode GetWarMode() => warStatus.Mode;
}
