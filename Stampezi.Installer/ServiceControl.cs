using System.Diagnostics;
using System.ServiceProcess;

namespace Stampezi.Installer;

/// <summary>
/// Creating, reconfiguring and deleting the service is sc.exe - the same commands an admin
/// would type, and only its exit code is ever read.
///
/// Anything that asks about STATE goes through ServiceController instead. sc.exe answers
/// that question in prose, and prose is localised: where an English Windows prints
/// "STATE : 1 STOPPED", another prints "STATO : 1 ARRESTATO". The old code looked for the
/// word "STATE", found nothing, and reported "unknown" on every poll - so an automatic
/// update waited out its entire timeout and then aborted with the service already stopped.
/// ServiceControllerStatus is an enum; there is no wording to get wrong.
/// </summary>
public static class ServiceControl
{
    public const string ServiceName = "StampeziService";
    private const string DisplayName = "Stampezi Service";
    private const string Description = "Collects customer uploads and checks the Stampezi licence.";

    // Generous on purpose. This runs unattended during an automatic update, and giving up
    // early aborts the install with the service already stopped - the worst outcome there
    // is. A healthy service stops in about five seconds; the rest is headroom for a shop PC
    // that is busy or slow.
    private static readonly TimeSpan StateTimeout = TimeSpan.FromSeconds(120);

    public static bool Exists() => Find() is not null;

    /// <summary>The current status, for the log. "not installed" when there is no service.</summary>
    public static string QueryState()
    {
        using var controller = Find();
        return controller?.Status.ToString() ?? "not installed";
    }

    public static void Create(string exePath)
    {
        // binPath needs the exe quoted inside the value, or a path with spaces is read as
        // "C:\Program" plus arguments - the classic unquoted-service-path bug.
        Check(Run("create", ServiceName, "binPath=", $"\"{exePath}\"",
                  "start=", "auto", "DisplayName=", DisplayName), "create the service");
        Check(Run("description", ServiceName, Description), "set the service description");
    }

    public static void UpdateBinaryPath(string exePath) =>
        Check(Run("config", ServiceName, "binPath=", $"\"{exePath}\"", "start=", "auto"),
              "update the service binary path");

    public static void Start()
    {
        using var controller = Find()
            ?? throw new InvalidOperationException($"{ServiceName} is not installed.");

        if (controller.Status != ServiceControllerStatus.Running) controller.Start();
        WaitFor(controller, ServiceControllerStatus.Running);
    }

    public static void StopIfRunning()
    {
        using var controller = Find();
        if (controller is null || controller.Status == ServiceControllerStatus.Stopped) return;

        if (controller.CanStop && controller.Status != ServiceControllerStatus.StopPending)
        {
            // Already stopping, or stopped between the check and here: not an error worth
            // failing on, and the wait below still has to happen either way.
            try { controller.Stop(); }
            catch (InvalidOperationException) { }
        }

        WaitFor(controller, ServiceControllerStatus.Stopped);
    }

    public static void Delete() => Check(Run("delete", ServiceName), "delete the service");

    private static ServiceController? Find() =>
        ServiceController.GetServices().FirstOrDefault(
            service => string.Equals(service.ServiceName, ServiceName, StringComparison.OrdinalIgnoreCase));

    private static void WaitFor(ServiceController controller, ServiceControllerStatus status)
    {
        try
        {
            controller.WaitForStatus(status, StateTimeout);
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            // Says what it actually is, not merely what it failed to become.
            controller.Refresh();
            throw new InvalidOperationException(
                $"{ServiceName} did not reach {status} within {StateTimeout.TotalSeconds:F0}s "
                + $"(it is {controller.Status}).");
        }
    }

    private static void Check((int ExitCode, string Output) result, string what)
    {
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"Could not {what} (sc.exe exit code {result.ExitCode}).{Environment.NewLine}{result.Output.Trim()}");
    }

    private static (int ExitCode, string Output) Run(params string[] arguments)
    {
        var info = new ProcessStartInfo("sc.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }
}
