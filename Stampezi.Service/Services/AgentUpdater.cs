using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Extensions.Options;
using Microsoft.Win32.TaskScheduler;

// Both namespaces define "Task"; scheduled tasks are always spelled out below.
using Task = System.Threading.Tasks.Task;

namespace Stampezi.Service;

/// <summary>What this build calls itself. Comes from &lt;Version&gt; in Directory.Build.props.</summary>
public static class AgentVersion
{
    public static string Current { get; } = Read();

    private static string Read()
    {
        var assembly = typeof(AgentVersion).Assembly;

        // Roslyn appends "+<commit sha>" to the informational version when SourceLink is on;
        // the portal wants a bare 1.2.3.
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?.Split('+')[0];

        return string.IsNullOrWhiteSpace(informational)
            ? assembly.GetName().Version?.ToString(3) ?? "0.0.0"
            : informational;
    }
}

/// <summary>
/// Installs the build the portal says this shop should be running.
///
/// A service cannot replace its own executable while it is running, so this does not try:
/// it downloads the installer, checks it, and hands the job to a one-shot Scheduled Task
/// running as SYSTEM. That task outlives the service it is about to stop, which is the only
/// reason the swap can work at all.
/// </summary>
public sealed class AgentUpdater(
    IHttpClientFactory httpClientFactory,
    IOptions<StampeziOptions> options,
    ILogger<AgentUpdater> logger)
{
    public const string TaskName = "Stampezi Update";

    /// <summary>
    /// SHA1 thumbprint of the certificate every StampeziSetup.exe is signed with. Empty
    /// until the certificate exists. Deliberately a constant and not a setup.ini key: the
    /// thing that decides whether code is trusted must not be editable by whoever might be
    /// trying to get code trusted.
    /// </summary>
    public const string ExpectedSignerThumbprint = "";

    /// <summary>
    /// Spread across a hundred shops so a rollout does not land on every DSL line in the
    /// same minute. R2 egress is free, so this is about the shops' connections, not a bill.
    /// </summary>
    public static readonly TimeSpan MaxJitter = TimeSpan.FromMinutes(30);

    private readonly StampeziOptions _options = options.Value;
    private string? _scheduledVersion;
    private Task? _running;

    /// <summary>The service runs from &lt;install root&gt;\backend, so the root is one level up.</summary>
    public static string InstallRoot =>
        Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName
        ?? @"C:\Program Files\Stampezi";

    public static string DownloadFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Stampezi", "update");

    /// <summary>
    /// Where the installer's own output goes when the scheduled task runs it. Nobody is
    /// watching that console, and without this a failed update leaves the service stopped
    /// and no way at all to find out why.
    /// </summary>
    public static string UpdateLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Stampezi", "logs", "update.log");

    /// <summary>
    /// Difference, not "newer". The portal decides what a shop runs, so pointing it at an
    /// older release is how a bad build gets pulled back - and a &lt; comparison would refuse
    /// to do it. Anything unparsable is ignored rather than guessed at.
    /// </summary>
    public static bool ShouldInstall(string currentVersion, string? targetVersion)
    {
        if (string.IsNullOrWhiteSpace(targetVersion)) return false;
        if (!Version.TryParse(currentVersion, out var current)) return false;
        if (!Version.TryParse(targetVersion, out var target)) return false;

        return current != target;
    }

    /// <summary>
    /// Starts an update if one is due, and returns at once. Deliberately not awaited by the
    /// licence check: the work below sits on a jitter delay and then pulls 230 MB, and with
    /// a check interval measured in minutes that would silence the heartbeat for all of it.
    /// </summary>
    public void Consider(
        string? targetVersion, string? downloadUrl, string? sha256, CancellationToken stoppingToken)
    {
        if (!ShouldInstall(AgentVersion.Current, targetVersion)) return;
        if (_scheduledVersion == targetVersion) return;      // Already queued this process.
        if (_running is { IsCompleted: false }) return;       // One at a time.

        _running = RunAsync(targetVersion, downloadUrl, sha256, stoppingToken);
    }

    /// <summary>Never throws: a failed update must not stop a shop receiving files.</summary>
    private async Task RunAsync(
        string? targetVersion,
        string? downloadUrl,
        string? sha256,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(sha256))
            {
                logger.LogWarning("Update to {Version} offered without a URL or digest; ignoring.", targetVersion);
                return;
            }

            logger.LogInformation(
                "Update available: {Current} -> {Target}.", AgentVersion.Current, targetVersion);

            // Never wider than the check interval itself: shops arrive spread across that
            // window anyway, so spreading further only delays the rollout. It also keeps a
            // one-minute test cadence from waiting half an hour to do anything.
            var spread = TimeSpan.FromTicks(Math.Min(
                MaxJitter.Ticks, TimeSpan.FromMinutes(_options.EffectiveLicenseCheckMinutes).Ticks));
            var jitter = TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * spread.TotalMilliseconds);
            logger.LogInformation("Waiting {Minutes:F0} min before downloading.", jitter.TotalMinutes);
            await Task.Delay(jitter, cancellationToken);

            var installer = await DownloadAsync(downloadUrl, targetVersion!, sha256!, cancellationToken);
            if (installer is null) return;
            if (!IsTrusted(installer)) return;

            ScheduleInstall(installer, targetVersion!);
            _scheduledVersion = targetVersion;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Service stopping. The instruction comes round again on the next check.
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Update to {Version} did not complete; will retry.", targetVersion);
        }
    }

    /// <summary>Returns the verified path, or null when the download or its digest failed.</summary>
    private async Task<string?> DownloadAsync(
        string downloadUrl, string version, string expectedSha256, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(DownloadFolder);
        var target = Path.Combine(DownloadFolder, $"StampeziSetup-{version}.exe");

        // A previous pass may have got this far before the service restarted.
        if (File.Exists(target) && HashMatches(target, expectedSha256))
        {
            logger.LogInformation("Installer for {Version} already downloaded.", version);
            return target;
        }

        var client = httpClientFactory.CreateClient("update");
        using (var response = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            response.EnsureSuccessStatusCode();
            await using var file = File.Create(target);
            await response.Content.CopyToAsync(file, cancellationToken);
        }

        if (!HashMatches(target, expectedSha256))
        {
            // Truncated, or not the build the portal published. Either way it must not run.
            logger.LogWarning("Installer for {Version} failed its SHA-256 check; discarding.", version);
            File.Delete(target);
            return null;
        }

        RemoveOtherDownloads(target);
        logger.LogInformation("Downloaded and verified installer for {Version}.", version);
        return target;
    }

    private static bool HashMatches(string path, string expectedSha256)
    {
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return actual == expectedSha256.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// The last gate before something runs as SYSTEM. The digest above only proves the file
    /// matches what the portal said; if the portal itself were compromised it would say
    /// whatever the attacker wanted. The signature is the check the portal cannot forge.
    /// </summary>
    private bool IsTrusted(string installerPath)
    {
        if (string.IsNullOrEmpty(ExpectedSignerThumbprint))
        {
            if (!_options.AllowUnsignedUpdates)
            {
                logger.LogWarning(
                    "Refusing to install {Path}: no signing certificate is pinned in this build. "
                    + "Set AllowUnsignedUpdates=true in setup.ini only for testing.", installerPath);
                return false;
            }

            logger.LogWarning("Installing an UNVERIFIED update - AllowUnsignedUpdates is on.");
            return true;
        }

        if (!Authenticode.IsSignatureValid(installerPath))
        {
            logger.LogWarning("Refusing {Path}: Authenticode signature is missing or invalid.", installerPath);
            return false;
        }

        var thumbprint = Authenticode.SignerThumbprint(installerPath);
        if (!string.Equals(thumbprint, ExpectedSignerThumbprint, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Refusing {Path}: signed by {Thumbprint}, not this product's certificate.",
                installerPath, thumbprint ?? "nobody");
            return false;
        }

        return true;
    }

    private void RemoveOtherDownloads(string keep)
    {
        foreach (var path in Directory.EnumerateFiles(DownloadFolder, "StampeziSetup-*.exe"))
        {
            if (string.Equals(path, keep, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(e, "Could not remove old installer {Path}.", path);
            }
        }
    }

    private void ScheduleInstall(string installerPath, string version)
    {
        using var taskService = new TaskService();
        taskService.RootFolder.RegisterTaskDefinition(
            TaskName,
            BuildTaskDefinition(taskService, installerPath, InstallerArguments()));

        logger.LogInformation(
            "Scheduled \"{TaskName}\" to install {Version} in a minute; this service will be restarted by it.",
            TaskName, version);
    }

    /// <summary>
    /// No --force, so the shop's setup.ini survives. No --gui. The licence and portal are
    /// passed because the installer validates them even when it is keeping the existing ini.
    /// </summary>
    public string InstallerArguments() =>
        $"--licence {_options.ShopLicence} --api \"{_options.ApiBaseUrl}\" "
        + $"--install-root \"{InstallRoot}\" --no-elevate";

    /// <summary>Separate from registration so the self-check can inspect the definition.</summary>
    public static TaskDefinition BuildTaskDefinition(
        TaskService taskService, string installerPath, string arguments)
    {
        var definition = taskService.NewTask();
        definition.RegistrationInfo.Description = "Installs a new Stampezi build.";
        definition.RegistrationInfo.Author = "Stampezi";

        // SYSTEM: it has to outlive the service it is about to stop, and it must not wait
        // for a UAC prompt on a machine where nobody is logged in. SID translated to a name
        // so this also works on non-English Windows.
        definition.Principal.UserId = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)
            .Translate(typeof(NTAccount)).Value;
        definition.Principal.LogonType = TaskLogonType.ServiceAccount;
        definition.Principal.RunLevel = TaskRunLevel.Highest;

        // A minute out, so the licence check that queued this can finish first. The end
        // boundary plus DeleteExpiredTaskAfter means a task that never fired - machine off,
        // say - cleans itself up instead of installing a stale build weeks later.
        var start = DateTime.Now.AddMinutes(1);
        definition.Triggers.Add(new TimeTrigger(start) { EndBoundary = start.AddMinutes(30) });

        // cmd.exe rather than the installer directly: Task Scheduler cannot redirect a
        // process's output, so run it through a shell that can. The nested quoting is cmd's
        // rule - the whole command is wrapped once more when its first token is quoted.
        definition.Actions.Add(new ExecAction(
            "cmd.exe",
            $"/c \"\"{installerPath}\" {arguments} > \"{UpdateLogPath}\" 2>&1\"",
            Path.GetDirectoryName(installerPath)));

        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = TimeSpan.FromHours(1);
        definition.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        definition.Settings.DeleteExpiredTaskAfter = TimeSpan.FromMinutes(10);

        return definition;
    }
}
