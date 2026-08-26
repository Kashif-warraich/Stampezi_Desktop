using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Stampezi.Service;

public sealed class LicenseCheckService(
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<StampeziOptions> options,
    LicenseCacheStore cache,
    AgentUpdater updater,
    ServiceEvents events,
    ILogger<LicenseCheckService> logger) : BackgroundService
{
    /// <summary>
    /// The update fields are absent unless the portal has this shop targeted at a build it
    /// is not running, so a shop that is up to date sees exactly the old response.
    /// </summary>
    private sealed record CheckResponse(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt,
        [property: JsonPropertyName("serverTime")] DateTimeOffset ServerTime,
        [property: JsonPropertyName("graceDaysRemaining")] int GraceDaysRemaining,
        [property: JsonPropertyName("targetVersion")] string? TargetVersion = null,
        [property: JsonPropertyName("downloadUrl")] string? DownloadUrl = null,
        [property: JsonPropertyName("sha256")] string? Sha256 = null);

    // Monitor, not IOptions: setup.ini is reloadOnChange, and the interval below is a value
    // that gets tuned. A captured .Value would pin whatever the file said at startup.
    private StampeziOptions Options => options.CurrentValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(Options.EffectiveLicenseCheckMinutes);
        logger.LogInformation(
            "Licence and update check every {Minutes} minute(s); first one now.", interval.TotalMinutes);

        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await CheckOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Offline: keep running on the cached snapshot rather than locking the shop out.
                logger.LogWarning(e, "License check failed; keeping last known state.");
                ReportCachedState();
            }

            // PeriodicTimer.Period is settable, so an edited interval takes effect on the
            // next tick instead of needing the service restarted. Guarded separately: a
            // typo in the ini fails validation on read, and that must not stop the loop.
            try
            {
                var current = TimeSpan.FromMinutes(Options.EffectiveLicenseCheckMinutes);
                if (current != timer.Period)
                {
                    logger.LogInformation("Check interval is now {Minutes} minute(s).", current.TotalMinutes);
                    timer.Period = current;
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not read the check interval; staying on {Minutes} min.",
                    timer.Period.TotalMinutes);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient("api");
        var response = await client.PostAsJsonAsync(
            "api/license/check",
            new
            {
                license = Options.ShopLicence,
                machineFingerprint = HardwareFingerprint.Compute(),
                agentVersion = AgentVersion.Current
            },
            cancellationToken);
        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<CheckResponse>(cancellationToken)
                     ?? throw new InvalidOperationException("Empty license check response.");

        // ServerTime is the reference clock, captured with the uptime counter so grace can
        // be projected later without ever reading the local wall clock.
        cache.Save(new LicenseSnapshot(
            result.Status,
            result.ExpiresAt,
            result.ServerTime,
            result.GraceDaysRemaining,
            Environment.TickCount64));

        logger.LogInformation(
            "License {Status}, expires {ExpiresAt:u}, grace {GraceDays} day(s).",
            result.Status, result.ExpiresAt, result.GraceDaysRemaining);

        switch (result.Status)
        {
            case "machine-mismatch":
                events.RaiseLicenseExpired("This licence is registered to a different computer.");
                break;
            case "expired":
                events.RaiseLicenseExpired("The licence has expired.");
                break;
            case "grace":
                events.RaiseLicenseWarning(result.GraceDaysRemaining, result.ExpiresAt);
                break;
        }

        // Deliberately not awaited - see AgentUpdater.Consider. With the check interval down
        // in the minutes, waiting for a jitter delay here would stop the heartbeat for it.
        updater.Consider(result.TargetVersion, result.DownloadUrl, result.Sha256, cancellationToken);
    }

    private void ReportCachedState()
    {
        var snapshot = cache.Load();
        if (snapshot is null) return;

        // Rebooted since the snapshot: elapsed time is unknowable until the next check-in.
        if (LicenseCacheStore.ProjectedNow(snapshot, Environment.TickCount64) is not { } now) return;
        if (now < snapshot.ExpiresAt) return;

        var grace = LicenseCacheStore.GraceDaysRemainingNow(snapshot, Environment.TickCount64);
        if (grace is 0) events.RaiseLicenseExpired("The licence has expired.");
        else if (grace is { } remaining) events.RaiseLicenseWarning(remaining, snapshot.ExpiresAt);
    }
}
