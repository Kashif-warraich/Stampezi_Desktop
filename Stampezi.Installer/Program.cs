using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows.Forms;
using Stampezi.Installer;

InstallerOptions options;
try
{
    options = InstallerOptions.Parse(args);
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    PrintUsage();
    return 2;
}

// The temp copy an uninstall runs from (see RelaunchFromTemp) cannot delete itself while
// running, so it leaves a short-lived cmd behind to do it once this process has gone.
if (Path.GetFileName(Environment.ProcessPath!).StartsWith("StampeziUninstall-", StringComparison.OrdinalIgnoreCase))
    AppDomain.CurrentDomain.ProcessExit += (_, _) => Process.Start(new ProcessStartInfo("cmd.exe")
    {
        Arguments = $"/c ping 127.0.0.1 -n 4 >nul & del /f /q \"{Environment.ProcessPath}\"",
        UseShellExecute = false,
        CreateNoWindow = true,
    })?.Dispose();

if (options.Help)
{
    PrintUsage();
    return 0;
}

try
{
    // Uninstall.exe sits inside the folder it has to delete, and Windows keeps a running exe
    // locked, so the recursive delete would always fail. Hand the job to a copy in %TEMP%.
    // Before the elevation prompt, so the temp copy is the one that gets elevated.
    if (options.Uninstall && IsInside(Environment.ProcessPath!, options.InstallRoot))
        return RelaunchFromTemp(options);

    // Registering a service and writing under Program Files both need elevation, so ask for it
    // up front rather than failing halfway through - and before the window opens, so the whole
    // install runs in one process and its progress lands in one log. --stage-only writes
    // wherever it is told and touches no service, so it does not need elevation.
    if (!options.StageOnly && !IsElevated())
    {
        if (!options.NoElevate) return RelaunchElevated(options);
        throw new InvalidOperationException(
            "Run this from an elevated prompt (or drop --no-elevate so it can ask for elevation).");
    }

    if (options.Gui) return RunWindow(options);

    Console.WriteLine("Stampezi setup");
    Console.WriteLine();
    if (!options.Uninstall) options.Validate();

    if (options.Uninstall) Installer.Uninstall(options, Console.WriteLine);
    else Installer.Install(options, Console.WriteLine);
}
catch (Exception e)
{
    Console.WriteLine();
    Console.Error.WriteLine($"FAILED: {e.Message}");
    return 1;
}

return 0;

// --------------------------------------------------------------------------------- window

int RunWindow(InstallerOptions o)
{
    // The exe stays a console app so `--licence …` in a script still writes where the caller
    // can see it. In window mode that console is dead weight, so hide it.
    HideConsoleWindow();

    ApplicationConfiguration.Initialize();
    Application.Run(new InstallerForm(o));
    return 0;
}

void HideConsoleWindow()
{
    var console = GetConsoleWindow();
    if (console != IntPtr.Zero) ShowWindow(console, SW_HIDE);
}

// ------------------------------------------------------------------------ running from temp

bool IsInside(string path, string folder) =>
    Path.GetFullPath(path).StartsWith(
        Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
        StringComparison.OrdinalIgnoreCase);

int RelaunchFromTemp(InstallerOptions o)
{
    // This exe carries the whole install payload, so each copy is a couple of hundred MB.
    // Sweep the ones earlier runs left behind before adding another; any still in use simply
    // refuses to delete.
    foreach (var stale in Directory.GetFiles(Path.GetTempPath(), "StampeziUninstall-*.exe"))
    {
        try { File.Delete(stale); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    var temp = Path.Combine(Path.GetTempPath(), $"StampeziUninstall-{Guid.NewGuid():N}.exe");
    File.Copy(Environment.ProcessPath!, temp);

    // --install-root and --incoming ride along in ToArguments(), so the copy still knows what
    // to remove even though it no longer lives there.
    var info = new ProcessStartInfo(temp)
    {
        Arguments = o.ToArguments(),
        UseShellExecute = false,   // Keeps the console, for a scripted --uninstall.
        // Double-clicking Uninstall.exe leaves the current directory set to the install root,
        // and a child inherits it. A process's current directory is an open handle on that
        // folder: the contents delete, the folder itself does not. Point it somewhere else.
        WorkingDirectory = Path.GetTempPath(),
    };

    Console.WriteLine($"Continuing from {temp} so that {o.InstallRoot} can be removed.");
    using var copy = Process.Start(info)!;

    // Deliberately not waiting: this process holds the lock on its own exe inside the folder
    // the copy is about to delete. Exiting now is what releases it. The copy stops the service
    // first, which takes seconds, and Installer.DeleteTree retries anyway.
    // The copy deletes itself on exit; the sweep above catches any that could not.
    return 0;
}

// ------------------------------------------------------------------------------- elevation

bool IsElevated() =>
    new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

int RelaunchElevated(InstallerOptions o)
{
    var info = new ProcessStartInfo(Environment.ProcessPath!)
    {
        Arguments = o.ToArguments(),
        UseShellExecute = true,   // Required for the runas verb.
        Verb = "runas",
        // Same reason as the temp relaunch: never hold a handle on a folder we may delete.
        WorkingDirectory = Path.GetTempPath(),
    };

    try
    {
        using var elevated = Process.Start(info)!;
        elevated.WaitForExit();
        return elevated.ExitCode;
    }
    catch (Exception e)
    {
        // Cancelling the UAC prompt lands here; in window mode there is no console to say so in.
        if (o.Gui)
            MessageBox.Show(
                "Stampezi Setup needs administrator rights to register the service.",
                "Stampezi Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else
            Console.Error.WriteLine($"Elevation was refused: {e.Message}");

        return 1;
    }
}

void PrintUsage() => Console.WriteLine($"""
    StampeziSetup - installs the Stampezi service and notifier.

    Double-click it for the setup window, which asks only for the licence number, or:

      StampeziSetup.exe --licence 2162783415

    Installing leaves an Uninstall.exe in the install folder: double-click it for the same
    window in uninstall mode, or run it with --uninstall from a script.

    Options
      --licence <10 digits>       the shop's licence number, from the portal
      --api <url>                 portal address, default {InstallerOptions.DefaultApiBaseUrl}
      --install-root <path>       default C:\Program Files\Stampezi
      --incoming <path>           default C:\Stampezi
      --retention-minutes <n>     default 30 (--retention-hours still accepted)
      --license-check-minutes <n> default 1 (--license-check-hours still accepted)
      --polling-seconds <n>       default 10
      --gui                       show the setup window (implied by a double-click)
      --force                     overwrite an existing setup.ini
      --stage-only                unpack files and setup.ini, leave the service alone
      --no-elevate                do not self-elevate (use from an elevated shell)
      --uninstall                 remove everything: the service, both scheduled tasks,
                                  the program files, logs, the licence cache and the
                                  customer files (or run Uninstall.exe from the folder)
    """);

partial class Program
{
    private const int SW_HIDE = 0;

    // DllImport rather than LibraryImport: the source generator needs AllowUnsafeBlocks, and
    // two calls that run once do not justify turning that on for the whole project.
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
