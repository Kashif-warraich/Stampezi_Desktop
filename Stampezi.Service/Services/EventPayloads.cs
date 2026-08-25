namespace Stampezi.Service;

/// <summary>
/// The wire contract with Stampezi.Notifier. Kept apart from the pipe plumbing so the
/// self-check can assert the exact JSON the notifier will parse.
/// </summary>
public static class EventPayloads
{
    // UTC ("…Z") rather than a local offset: System.Text.Json escapes "+" as +,
    // which is valid but unreadable in logs. The notifier formats for display.
    public static object FileArrived(string fullPath) => new
    {
        type = "file_arrived",
        fileName = Path.GetFileName(fullPath),
        receivedAt = DateTime.UtcNow.ToString("o"),
    };

    public static object LicenseWarning(int daysLeft, DateTimeOffset expiresAt) => new
    {
        type = "license_warning",
        daysLeft,
        // UtcDateTime, not ToUniversalTime(): only a DateTime with Kind=Utc formats as "…Z".
        expiresAt = expiresAt.UtcDateTime.ToString("o"),
    };

    public static object LicenseExpired() => new { type = "license_expired" };
}
