using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Stampezi.Notifier;

internal static class Program
{
    private const string PipeName = "stampezi-events";
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Must match the service's StoragePaths:IncomingFolder.</summary>
    private static string IncomingFolder =>
        Environment.GetEnvironmentVariable("STAMPEZI_INCOMING_FOLDER") is { Length: > 0 } folder
            ? folder
            : @"C:\Stampezi";

    private static async Task<int> Main(string[] args)
    {
        // Shows the alert once and exits, without a service or a pipe. For checking on a shop
        // PC that the window really does come up in front of whatever they run.
        if (args.Contains("--demo"))
        {
            FileAlert.Start();
            FileAlert.Show("demo-file.pdf", IncomingFolder);
            await Task.Delay(TimeSpan.FromMinutes(2));
            return 0;
        }

        // One notifier per session: the scheduled task, a logon trigger and a toast
        // activation can all try to start one.
        using var single = new Mutex(initiallyOwned: true, "Local\\StampeziNotifier", out var isFirst);
        if (!isFirst) return 0;

        // Logged before Register: an unpackaged app that cannot reach the Windows App Runtime
        // dies inside it, and a log that starts after the call cannot say so.
        Log("notifier starting");
        try
        {
            AppNotificationManager.Default.Register();
        }
        catch (Exception e)
        {
            Log($"FATAL: could not register for notifications: {e}");
            return 1;
        }

        // The window that new files raise lives on its own STA thread; start it before the
        // first event can arrive.
        FileAlert.Start();

        Log("notifier started");

        // Never exits: the pipe goes away every time the service restarts.
        while (true)
        {
            try
            {
                await ListenAsync();
            }
            catch (Exception e)
            {
                Log($"pipe error: {e.Message}");
            }

            await Task.Delay(ReconnectDelay);
        }
    }

    private static async Task ListenAsync()
    {
        using var pipe = new NamedPipeClientStream(
            ".",
            PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        await pipe.ConnectAsync();
        Log("connected to service");

        using var reader = new StreamReader(pipe);
        while (await reader.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                Handle(JsonSerializer.Deserialize<ShopEvent>(line, JsonOptions));
            }
            catch (JsonException e)
            {
                // One malformed line must not kill the connection.
                Log($"bad payload: {e.Message}");
            }
        }

        Log("service closed the pipe");
    }

    private static void Handle(ShopEvent? shopEvent)
    {
        // Logged before showing: "I got no toast" is the complaint this file has to answer.
        Log($"event {shopEvent?.Type ?? "(none)"}");

        switch (shopEvent?.Type)
        {
            case "file_arrived":
                ShowFileArrived(shopEvent.FileName ?? "a file");
                break;
            case "license_warning":
                ShowLicenseWarning(shopEvent.DaysLeft ?? 0);
                break;
            case "license_expired":
                ShowLicenseExpired();
                break;
            default:
                Log($"ignoring unknown event: {shopEvent?.Type ?? "(none)"}");
                break;
        }
    }

    /// <summary>
    /// A window in the middle of the screen, on top of whatever is open and holding the focus -
    /// not a corner toast that slides into the action centre while the counter is with a
    /// customer. Licence warnings stay as toasts: they are not urgent enough to interrupt.
    /// </summary>
    private static void ShowFileArrived(string fileName) => FileAlert.Show(fileName, IncomingFolder);

    private static void ShowLicenseWarning(int daysLeft)
    {
        var builder = new AppNotificationBuilder()
            .AddText(daysLeft <= 1 ? "Licence expires today" : $"Licence expires in {daysLeft} days")
            .AddText("Contact support to renew and keep receiving files.");

        // Last two days: make it interrupt rather than slide quietly into the action centre.
        if (daysLeft <= 2) builder.SetScenario(AppNotificationScenario.Urgent);

        AppNotificationManager.Default.Show(builder.BuildNotification());
    }

    private static void ShowLicenseExpired()
    {
        // Reminder keeps the toast on screen until the user acts on it; it needs a button
        // to be dismissible, hence the explicit Dismiss.
        var notification = new AppNotificationBuilder()
            .AddText("Licence expired")
            .AddText("Contact support to renew. New files will not be received.")
            .AddButton(new AppNotificationButton("Dismiss").AddArgument("action", "dismiss"))
            .SetScenario(AppNotificationScenario.Reminder)
            .BuildNotification();

        AppNotificationManager.Default.Show(notification);
    }

    /// <summary>
    /// No console to write to, so troubleshooting depends on this file.
    /// Truncates instead of rolling: one file, bounded, good enough for a tray app.
    /// </summary>
    internal static void Log(string message)
    {
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Stampezi");
            Directory.CreateDirectory(folder);

            var path = Path.Combine(folder, "notifier.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);

            File.AppendAllText(path, $"{DateTime.Now:s} {message}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Logging must never take the notifier down.
        }
    }
}

/// <summary>
/// One shape for every event; "type" says which fields are populated. Matches
/// Stampezi.Service's EventPayloads.
/// </summary>
internal sealed record ShopEvent(
    string? Type,
    string? FileName,
    DateTimeOffset? ReceivedAt,
    int? DaysLeft,
    DateTimeOffset? ExpiresAt);
