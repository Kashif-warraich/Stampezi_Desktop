using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Stampezi.Service;

public sealed class PollingFallbackService(
    IHttpClientFactory httpClientFactory,
    IOptions<StampeziOptions> options,
    LicenseCacheStore cache,
    ServiceEvents events,
    ILogger<PollingFallbackService> logger) : BackgroundService
{
    private sealed record PendingFilesResponse([property: JsonPropertyName("files")] PendingFile[]? Files);

    private sealed record PendingFile(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("fileName")] string FileName);

    private sealed record DownloadUrlResponse([property: JsonPropertyName("downloadUrl")] string? DownloadUrl);

    private readonly StampeziOptions _options = options.Value;

    /// <summary>Logged on the transition, not every ten seconds.</summary>
    private bool _blockedLogged;

    /// <summary>
    /// True only when the cached snapshot says the licence is definitively burned through.
    /// No cache, or one that cannot be projected because the machine rebooted since the last
    /// check-in, reads as "keep working": a shop that has paid must never be cut off by a
    /// reboot or a missing file. The portal refuses expired licences anyway - this only
    /// spares the pointless request.
    /// </summary>
    public static bool IsBlockedByLicense(LicenseSnapshot? snapshot, long tickCountNow) =>
        snapshot is not null && LicenseCacheStore.GraceDaysRemainingNow(snapshot, tickCountNow) is 0;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(_options.StoragePaths.IncomingFolder);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.PollingIntervalSeconds));
        do
        {
            try
            {
                await PollOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // A poll failure is normal (portal down, no network). Never let it stop the loop.
                logger.LogWarning(e, "Polling cycle failed; retrying next interval.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        if (IsBlockedByLicense(cache.Load(), Environment.TickCount64))
        {
            LogBlockedOnce();
            return;
        }

        var client = httpClientFactory.CreateClient("api");

        using var response = await client.GetAsync(
            $"api/pending-files?license={Uri.EscapeDataString(_options.ShopLicence)}",
            cancellationToken);

        // The portal's own expiry check, reached when it lapsed since the last licence
        // check-in and the cache still says otherwise.
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            LogBlockedOnce();
            return;
        }

        response.EnsureSuccessStatusCode();
        _blockedLogged = false;

        var pending = await response.Content.ReadFromJsonAsync<PendingFilesResponse>(cancellationToken);

        foreach (var file in pending?.Files ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ClaimAndDownloadAsync(client, file, cancellationToken);
        }
    }

    private void LogBlockedOnce()
    {
        if (_blockedLogged) return;
        _blockedLogged = true;
        logger.LogWarning("Licence has expired; file delivery is paused until it is renewed.");
    }

    private async Task ClaimAndDownloadAsync(
        HttpClient client,
        PendingFile file,
        CancellationToken cancellationToken)
    {
        // The licence number scopes the claim server-side, so a stray session id can't take
        // another shop's file.
        using var claim = await client.PostAsJsonAsync(
            $"api/files/{Uri.EscapeDataString(file.Id)}/download-url",
            new { license = _options.ShopLicence },
            cancellationToken);

        // 409 means another cycle (or the pipe-driven path) already took it.
        if (claim.StatusCode == HttpStatusCode.Conflict) return;

        if (claim.StatusCode == HttpStatusCode.Forbidden)
        {
            LogBlockedOnce();
            return;
        }

        if (!claim.IsSuccessStatusCode)
        {
            logger.LogWarning("Claim for session {SessionId} returned {Status}.", file.Id, claim.StatusCode);
            return;
        }

        var downloadUrl = (await claim.Content.ReadFromJsonAsync<DownloadUrlResponse>(cancellationToken))?.DownloadUrl;
        if (string.IsNullOrEmpty(downloadUrl))
        {
            logger.LogWarning("Claim for session {SessionId} returned no download URL.", file.Id);
            return;
        }

        string path;
        try
        {
            path = await DownloadAsync(downloadUrl, file.FileName, cancellationToken);
        }
        catch (Exception e)
        {
            // The claim above already marked the row delivered server-side. Without handing
            // it back, a dropped connection, an R2 timeout or a service restart mid-download
            // would keep the file out of every future poll and lose the customer's job.
            logger.LogWarning(e, "Download for session {SessionId} failed; releasing the claim.", file.Id);
            await ReleaseAsync(client, file.Id);

            // Shutting down: stop the cycle. Anything else costs one file, not the batch.
            if (e is OperationCanceledException) throw;
            return;
        }

        logger.LogInformation("Saved {Path} for session {SessionId}.", path, file.Id);
        events.RaiseFileArrived(path);
    }

    /// <summary>
    /// Gives a claim back after a failed download. Deliberately not on the caller's token:
    /// this runs precisely when that token was cancelled, and the release still has to land.
    /// </summary>
    private async Task ReleaseAsync(HttpClient client, string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await client.PostAsJsonAsync(
                $"api/files/{Uri.EscapeDataString(sessionId)}/release",
                new { license = _options.ShopLicence },
                timeout.Token);

            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Released session {SessionId} for a later poll.", sessionId);
                return;
            }

            logger.LogWarning(
                "Release for session {SessionId} returned {Status}; the file stays claimed.",
                sessionId, response.StatusCode);
        }
        catch (Exception e)
        {
            // ponytail: a release that never lands still loses the file. A server-side claim
            // lease would also cover a hard power cut, but it would make every deployed
            // desktop that predates this build re-download everything; add it once they are
            // all upgraded.
            logger.LogWarning(e, "Release for session {SessionId} failed; the file stays claimed.", sessionId);
        }
    }

    private async Task<string> DownloadAsync(
        string downloadUrl,
        string fileName,
        CancellationToken cancellationToken)
    {
        // Plain client: the presigned URL carries its own auth and must not get the API base address.
        var storage = httpClientFactory.CreateClient("storage");
        using var response = await storage.GetAsync(
            downloadUrl,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        var target = IncomingFile.CreateUnique(_options.StoragePaths.IncomingFolder, fileName);
        try
        {
            await using (target)
            {
                await response.Content.CopyToAsync(target, cancellationToken);
            }
            return target.Name;
        }
        catch
        {
            // Don't leave a half-written file looking like a delivered job.
            File.Delete(target.Name);
            throw;
        }
    }
}
