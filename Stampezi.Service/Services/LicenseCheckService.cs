using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Stampezi.Service;

public sealed class LicenseCheckService(
    IHttpClientFactory httpClientFactory,
    IOptions<StampeziOptions> options,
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

    private readonly StampeziOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(_options.LicenseCheckIntervalHours));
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
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient("api");
        var response = await client.PostAsJsonAsync(
            "api/license/check",
            new
            {
                license = _options.ShopLicence,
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

        // Last, and only after the cache is saved: this can sit on a jitter delay for half
        // an hour, and ends by scheduling a task that restarts this service.
        await updater.ConsiderAsync(
            result.TargetVersion, result.DownloadUrl, result.Sha256, cancellationToken);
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
