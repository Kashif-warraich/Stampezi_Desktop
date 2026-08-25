using Microsoft.Extensions.Options;

namespace Stampezi.Service;

/// <param name="options">
/// Monitor, not IOptions: setup.ini is registered with reloadOnChange, and a captured
/// .Value would pin whatever the file said at startup. Reading CurrentValue each pass is
/// what makes an edited RetentionMinutes take effect without restarting the service.
/// </param>
public sealed class LocalCleanupService(
    IOptionsMonitor<StampeziOptions> options,
    ILogger<LocalCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Every minute: fine enough that a 30-minute retention means 30 minutes rather than
        // "some time tomorrow", and cheap enough at 48 hours - one listing of a folder that
        // holds at most a shop-day of jobs.
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                CleanOnce();
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Cleanup pass failed; retrying next minute.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void CleanOnce()
    {
        var current = options.CurrentValue;
        var folder = current.StoragePaths.IncomingFolder;
        if (!Directory.Exists(folder)) return;

        var minutes = current.EffectiveRetentionMinutes;
        var cutoff = DateTime.UtcNow.AddMinutes(-minutes);
        var deleted = 0;

        foreach (var path in Directory.EnumerateFiles(folder))
        {
            // LastWriteTime, not CreationTime: a file copied in keeps its original creation stamp.
            if (File.GetLastWriteTimeUtc(path) > cutoff) continue;
            try
            {
                File.Delete(path);
                deleted++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Open in a print dialog, or read-only. It will age out next pass.
                logger.LogDebug(e, "Could not delete {Path}.", path);
            }
        }

        if (deleted > 0)
            logger.LogInformation("Deleted {Count} file(s) older than {Minutes} minute(s).", deleted, minutes);
    }
}
