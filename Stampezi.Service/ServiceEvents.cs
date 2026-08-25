namespace Stampezi.Service;

/// <summary>
/// In-process fan-out between the background services and PipeServerService, which
/// forwards them to Stampezi.Notifier. Singleton.
/// </summary>
public sealed class ServiceEvents
{
    /// <summary>Full path of a file that just landed in the incoming folder.</summary>
    public event Action<string>? FileArrived;

    /// <summary>License is in grace: days remaining (1-5) and the expiry it is counting from.</summary>
    public event Action<int, DateTimeOffset>? LicenseWarning;

    /// <summary>License is expired, or bound to a different machine.</summary>
    public event Action<string>? LicenseExpired;

    public void RaiseFileArrived(string fullPath) => FileArrived?.Invoke(fullPath);

    public void RaiseLicenseWarning(int graceDaysRemaining, DateTimeOffset expiresAt) =>
        LicenseWarning?.Invoke(graceDaysRemaining, expiresAt);

    public void RaiseLicenseExpired(string reason) => LicenseExpired?.Invoke(reason);
}
