using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;

namespace Stampezi.Installer;

/// <summary>
/// The install and uninstall steps. Every progress line goes to a callback instead of
/// Console.WriteLine, so the window and the command line run exactly the same code.
/// </summary>
public static class Installer
{
    private const string PayloadResource = "Stampezi.payload.zip";
    public const string NotifierTask = "Stampezi Notifier";

    /// <summary>A copy of this exe, left in the install root so the shop can remove Stampezi
    /// without keeping the setup download. Named so that Parse() reads it as --uninstall.</summary>
    public const string UninstallerName = "Uninstall.exe";

    public static string LogRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Stampezi");

    public static void Install(InstallerOptions o, Action<string> log)
    {
        log($"Installing to {o.InstallRoot}");
        log($"  licence {o.ShopLicence}   portal {o.ApiBaseUrl}");
        log("");

        // Stop first: the service exe cannot be replaced while it is running. Inside the try,
        // because stopping is itself a step that can fail - and when it does, it has already
        // asked the service to stop, so leaving it there is the one outcome to avoid.
        var stoppedForUpgrade = !o.StageOnly && ServiceControl.Exists();

        try
        {
            if (stoppedForUpgrade)
            {
                log($"  stopping {ServiceControl.ServiceName} (upgrade)");
                ServiceControl.StopIfRunning();
            }

            InstallFiles(o, log);
        }
        catch
        {
            // Everything from here on runs with the shop's service already stopped. An
            // automatic update that fails and leaves it stopped takes the shop offline with
            // no way back in - nobody is at that PC, and the service is what would have
            // fetched the fix. An update that achieves nothing is a nuisance; one that
            // silently kills the agent is a callout.
            if (stoppedForUpgrade)
            {
                log("  install failed - restarting the previous version");
                try
                {
                    ServiceControl.Start();
                    log($"  state   {ServiceControl.QueryState()}");
                }
                catch (Exception e)
                {
                    log($"  could not restart the service: {e.Message}");
                }
            }

            throw;
        }
    }

    private static void InstallFiles(InstallerOptions o, Action<string> log)
    {
        foreach (var folder in new[] { o.InstallRoot, o.BackendDir, o.FrontendDir,
                                       Path.GetDirectoryName(o.IniPath)!, o.IncomingFolder })
        {
            var existed = Directory.Exists(folder);
            Directory.CreateDirectory(folder);
            log($"  {(existed ? "exists " : "created")} {folder}");
        }

        // Before extraction, not after: the payload writes straight over frontend\, and a
        // running notifier keeps its own exe locked.
        if (!o.StageOnly && StopNotifier() > 0) log("  stopped Stampezi.Notifier (upgrade)");

        log("");
        log($"  extracted {ExtractPayload(o.InstallRoot)} files");
        log($"  wrote   {WriteUninstaller(o.InstallRoot)}");

        if (File.Exists(o.IniPath) && !o.Force)
        {
            // An upgrade must not overwrite the shop's own settings.
            log($"  kept    {o.IniPath} (--force to overwrite)");
        }
        else
        {
            File.WriteAllText(o.IniPath, BuildSetupIni(o));
            log($"  wrote   {o.IniPath}");
        }

        if (o.StageOnly)
        {
            log("");
            log($"Staged, service untouched. Files are in {o.InstallRoot}.");
            return;
        }

        log("");
        if (ServiceControl.Exists())
        {
            ServiceControl.UpdateBinaryPath(o.ServiceExe);
            log($"  updated {ServiceControl.ServiceName}");
        }
        else
        {
            ServiceControl.Create(o.ServiceExe);
            log($"  created {ServiceControl.ServiceName} (LocalSystem, automatic)");
        }

        ServiceControl.Start();
        log($"  state   {ServiceControl.QueryState()}");

        log($"""

            Installed.
              Service    {ServiceControl.ServiceName} -> {o.ServiceExe}
              Notifier   {Path.Combine(o.FrontendDir, "Stampezi.Notifier.exe")}
              Settings   {o.IniPath}
              Incoming   {o.IncomingFolder}
              Logs       {Path.Combine(LogRoot, "logs")}
              Uninstall  {Path.Combine(o.InstallRoot, UninstallerName)}

            The notifier starts itself: the service registers the "{NotifierTask}" scheduled task
            and runs it, so the tray notifications appear without a reboot.
            """);
    }

    public static void Uninstall(InstallerOptions o, Action<string> log)
    {
        log($"Removing Stampezi from {o.InstallRoot}");
        log("");

        if (ServiceControl.Exists())
        {
            ServiceControl.StopIfRunning();
            ServiceControl.Delete();
            log($"  deleted {ServiceControl.ServiceName}");
        }
        else
        {
            log($"  absent  {ServiceControl.ServiceName}");
        }

        // The service registers this at runtime, so uninstall has to take it away again or it
        // stays behind pointing at a deleted exe.
        var task = Run("schtasks.exe", "/delete", "/tn", NotifierTask, "/f");
        log(task == 0 ? $"  deleted scheduled task \"{NotifierTask}\""
                      : $"  absent  scheduled task \"{NotifierTask}\"");

        if (StopNotifier() > 0) log("  stopped Stampezi.Notifier");

        if (Directory.Exists(o.InstallRoot))
        {
            DeleteTree(o.InstallRoot);
            log($"  deleted {o.InstallRoot}");
        }

        if (o.RemoveLogs && Directory.Exists(LogRoot))
        {
            DeleteTree(LogRoot);
            log($"  deleted {LogRoot}");
        }
        else if (Directory.Exists(LogRoot))
        {
            log($"  kept    {LogRoot} (logs and licence cache; --remove-logs to delete)");
        }

        if (o.RemoveIncomingFolder && Directory.Exists(o.IncomingFolder))
        {
            DeleteTree(o.IncomingFolder);
            log($"  deleted {o.IncomingFolder}");
        }
        else if (Directory.Exists(o.IncomingFolder))
        {
            var count = Directory.GetFiles(o.IncomingFolder).Length;
            log($"  kept    {o.IncomingFolder} ({count} customer file(s); --remove-incoming to delete)");
        }

        log("");
        log("Uninstalled.");
    }

    /// <summary>
    /// Ends any running notifier and returns how many it stopped. It lives in the user's
    /// session holding frontend\Stampezi.Notifier.exe and its DLLs open, which blocks an
    /// upgrade from writing over them and an uninstall from deleting the folder. Nothing
    /// needs to put it back: the service registers and runs its scheduled task at startup.
    /// </summary>
    private static int StopNotifier()
    {
        var stopped = 0;

        foreach (var process in Process.GetProcessesByName("Stampezi.Notifier"))
        {
            using (process)
            {
                process.Kill(entireProcessTree: true);
                // Kill returns before Windows has released the handles; extraction happens
                // immediately after and would still hit a sharing violation.
                process.WaitForExit(5000);
            }
            stopped++;
        }

        return stopped;
    }

    /// <summary>
    /// Copies the running setup exe into the install root as Uninstall.exe. It carries the
    /// embedded payload too, which is dead weight but keeps this to one file copy - the
    /// alternative is publishing and embedding a second executable.
    /// </summary>
    private static string WriteUninstaller(string installRoot)
    {
        var target = Path.Combine(installRoot, UninstallerName);

        // Re-running Uninstall.exe with install arguments would otherwise copy a file onto itself.
        if (!string.Equals(Environment.ProcessPath, target, StringComparison.OrdinalIgnoreCase))
            File.Copy(Environment.ProcessPath!, target, overwrite: true);

        return target;
    }

    /// <summary>
    /// Deleting races the processes just stopped: Windows releases an exe a moment after the
    /// process dies, and a scanner may still hold a handle. Retry for a few seconds rather
    /// than failing an otherwise complete uninstall.
    /// </summary>
    private static void DeleteTree(string folder)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 10)
            {
                Thread.Sleep(500);
            }
        }
    }

    private static int ExtractPayload(string installRoot)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource)
            ?? throw new InvalidOperationException(
                $"This build carries no payload ({PayloadResource} missing). Only Release builds embed "
                + "the apps: dotnet publish Stampezi.Installer -c Release -o dist");

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var files = 0;

        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;   // Directory entry.

            var target = Path.GetFullPath(Path.Combine(installRoot, entry.FullName));

            // Belt and braces against a zip entry trying to escape the install root.
            if (!target.StartsWith(Path.GetFullPath(installRoot), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Refusing to write outside the install root: {entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
            files++;
        }

        return files;
    }

    private static string BuildSetupIni(InstallerOptions o) => $"""
        ShopLicence={o.ShopLicence}
        ApiBaseUrl={o.ApiBaseUrl}
        RetentionMinutes={o.RetentionMinutes}
        LicenseCheckIntervalMinutes={o.LicenseCheckIntervalMinutes}
        PollingIntervalSeconds={o.PollingIntervalSeconds}

        ; No signing certificate exists yet, so AgentUpdater.ExpectedSignerThumbprint is empty
        ; and updates would otherwise download 230 MB and then refuse to install. Until the
        ; certificate arrives, a shop trusts whatever the portal points it at.
        ; Delete this line - and the key from every deployed ini - once the thumbprint is
        ; pinned. Not urgent: a pinned build ignores this flag entirely (see IsTrusted).
        AllowUnsignedUpdates=true

        [StoragePaths]
        IncomingFolder={o.IncomingFolder}

        """;

    private static int Run(string exe, params string[] arguments)
    {
        var info = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        using var process = Process.Start(info)!;
        process.WaitForExit();
        return process.ExitCode;
    }
}
