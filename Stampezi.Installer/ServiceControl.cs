using System.Diagnostics;

namespace Stampezi.Installer;

/// <summary>
/// sc.exe rather than P/Invoke to the service control manager: the same commands an admin
/// would type, and the output is worth showing when something goes wrong.
/// </summary>
public static class ServiceControl
{
    public const string ServiceName = "StampeziService";
    private const string DisplayName = "Stampezi Service";
    private const string Description = "Collects customer uploads and checks the Stampezi licence.";

    public static bool Exists() => Run("query", ServiceName).ExitCode == 0;

    public static string QueryState()
    {
        var result = Run("query", ServiceName);
        var line = result.Output.Split('\n').FirstOrDefault(l => l.Contains("STATE"));
        return line?.Split(':').Last().Trim() ?? "unknown";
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
        Check(Run("start", ServiceName), "start the service");
        WaitForState("RUNNING");
    }

    public static void StopIfRunning()
    {
        if (!Exists() || QueryState().Contains("STOPPED")) return;
        Run("stop", ServiceName);   // Already-stopped is not an error worth failing on.
        WaitForState("STOPPED");
    }

    public static void Delete() => Check(Run("delete", ServiceName), "delete the service");

    private static void WaitForState(string state)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (QueryState().Contains(state)) return;
            Thread.Sleep(500);
        }
        throw new InvalidOperationException($"{ServiceName} did not reach {state} within 30s.");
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
