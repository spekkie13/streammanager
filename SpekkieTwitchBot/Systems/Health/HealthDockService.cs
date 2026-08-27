using Microsoft.Extensions.Hosting;
using SpekkieClassLibrary.Health;
using SpekkieTwitchBot.General.FileHandling;
using SpekkieTwitchBot.General.FileHandling.Health;

namespace SpekkieTwitchBot.Systems.Health;

// Renders the health dock on a timer rather than on every report: reports arrive from several threads
// at wildly different rates, and the dock only needs to be roughly current.
public sealed class HealthDockService(
    IHealthRegistry registry,
    HealthDockWriter writer,
    Logger logger)
    : BackgroundService
{
    private static readonly TimeSpan RenderInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    writer.Write(registry.Snapshot(), DateTime.UtcNow, DateTime.Now);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // The dock reporting on failures must never itself become one.
                    logger.LogError($"[HEALTH] could not render the dock: {ex.Message}");
                }

                await Task.Delay(RenderInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogInfo("[HEALTH] canceled.");
        }
    }
}
