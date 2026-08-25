using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.TaskScheduler;

// Both namespaces define "Task"; scheduled tasks are always spelled out below.
using Task = System.Threading.Tasks.Task;

namespace Stampezi.Service;

/// <summary>
/// Keeps Stampezi.Notifier running in the interactive session. The service cannot launch
/// a UI process itself (session 0 isolation), so a Scheduled Task does it: registered
/// once with a logon trigger, and run on demand when the notifier has gone quiet.
/// </summary>
public sealed class NotifierSupervisorService(
    PipeServerService pipeServer,
    ILogger<NotifierSupervisorService> logger) : BackgroundService
{
    public const string TaskName = "Stampezi Notifier";

    /// <summary>The deploy layout is fixed; change this one line if it ever moves.</summary>
    public const string NotifierPath = @"C:\Program Files\Stampezi\frontend\Stampezi.Notifier.exe";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QuietThreshold = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Relaunch only when nobody is on the pipe, it has been quiet long enough that this
    /// is not just a notifier restart, and there is a session for the UI to appear in.
    /// </summary>
    public static bool ShouldRelaunch(bool hasClient, TimeSpan timeWithoutClient, bool sessionActive) =>
        !hasClient && timeWithoutClient > QuietThreshold && sessionActive;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        EnsureTaskRegistered();

        // Registering alone leaves a fresh install with no notifier until the first supervision
        // pass five minutes from now, which reads as "the installer did nothing". IgnoreNew makes
        // this a no-op when one is already running. Wrapped: an exception out of ExecuteAsync
        // stops the whole host, and a notifier that will not start must not take the service down.
        try
        {
            if (IsUserSessionActive()) RunTask();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not start the notifier now; the supervision loop will retry.");
        }

        using var timer = new PeriodicTimer(CheckInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!ShouldRelaunch(pipeServer.HasClient, pipeServer.TimeWithoutClient, IsUserSessionActive()))
                    continue;

                logger.LogInformation(
                    "No notifier on the pipe for {Minutes:F0} min; running the scheduled task.",
                    pipeServer.TimeWithoutClient.TotalMinutes);
                RunTask();
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Notifier supervision pass failed; retrying next interval.");
            }
        }
    }

    private void EnsureTaskRegistered()
    {
        if (!File.Exists(NotifierPath))
        {
            logger.LogWarning("Notifier not found at {Path}; skipping task registration.", NotifierPath);
            return;
        }

        try
        {
            using var taskService = new TaskService();
            if (taskService.GetTask(TaskName) is not null) return;

            taskService.RootFolder.RegisterTaskDefinition(
                TaskName,
                BuildDefinition(taskService, NotifierPath));
            logger.LogInformation("Registered scheduled task \"{TaskName}\" for {Path}.", TaskName, NotifierPath);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or COMException)
        {
            // Not admin (dev runs), or policy forbids it. The service still works; the
            // user just has to start the notifier manually.
            logger.LogWarning(e, "Could not register the notifier scheduled task.");
        }
    }

    /// <summary>Separate from registration so the self-check can inspect the definition.</summary>
    public static TaskDefinition BuildDefinition(TaskService taskService, string notifierPath)
    {
        var definition = taskService.NewTask();
        definition.RegistrationInfo.Description = "Starts the Stampezi notifier for the logged-in user.";
        definition.RegistrationInfo.Author = "Stampezi";

        // Runs as whoever is logged on, with no elevation: the notifier only needs to read a
        // pipe and show a window. SID translated to a name so this also works on non-English
        // Windows, where "Users" is spelled differently.
        definition.Principal.GroupId = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)
            .Translate(typeof(NTAccount)).Value;
        definition.Principal.LogonType = TaskLogonType.Group;
        definition.Principal.RunLevel = TaskRunLevel.LUA;

        definition.Triggers.Add(new LogonTrigger());  // No UserId set => any user.
        definition.Actions.Add(new ExecAction(
            $"\"{notifierPath}\"",
            arguments: null,
            workingDirectory: Path.GetDirectoryName(notifierPath)));

        // Shop machines are often laptops; the defaults would refuse to start on battery.
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = TimeSpan.Zero; // Long-running tray app.
        definition.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;

        return definition;
    }

    private void RunTask()
    {
        using var taskService = new TaskService();
        var task = taskService.GetTask(TaskName);
        if (task is null)
        {
            logger.LogWarning("Scheduled task \"{TaskName}\" is missing; re-registering.", TaskName);
            EnsureTaskRegistered();
            return;
        }

        // IgnoreNew: if the notifier is already running, this is a no-op rather than a duplicate.
        task.Run();
    }

    /// <summary>
    /// Is anyone logged on for a UI to appear to? explorer.exe runs once per interactive
    /// session, console or RDP.
    /// ponytail: process sniff instead of WTSEnumerateSessions; swap in the P/Invoke if
    /// shells other than Explorer need supporting.
    /// </summary>
    private static bool IsUserSessionActive()
    {
        var shells = Process.GetProcessesByName("explorer");
        foreach (var shell in shells) shell.Dispose();
        return shells.Length > 0;
    }
}
