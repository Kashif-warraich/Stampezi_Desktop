using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Stampezi.Service;

/// <param name="CapturedTickCount">Environment.TickCount64 when the snapshot was taken.</param>
public sealed record LicenseSnapshot(
    string Status,
    DateTimeOffset ExpiresAt,
    DateTimeOffset ServerTime,
    int GraceDaysRemaining,
    long CapturedTickCount);

/// <summary>
/// Last known license state, so grace can still be evaluated while the API is
/// unreachable. DPAPI machine scope: readable by any process on this machine, useless
/// if copied to another one — which is the point, since the shop must not be able to
/// hand a friend a cache file that says "valid".
/// </summary>
public sealed class LicenseCacheStore
{
    public const int GraceDays = 5;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly string _path;
    private readonly object _gate = new();

    /// <summary>
    /// %ProgramData%\Stampezi\data, beside the logs. Machine-wide service state, writable by
    /// the service account, and outside the install root so an upgrade that re-extracts the
    /// payload cannot wipe it - while an uninstall, which deletes all of %ProgramData%\Stampezi,
    /// still does.
    /// </summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Stampezi", "data", "license.cache");

    public LicenseCacheStore() : this(DefaultPath)
    {
    }

    public LicenseCacheStore(string path) => _path = path;

    public void Save(LicenseSnapshot snapshot)
    {
        var plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot, Json));
        var encrypted = ProtectedData.Protect(plaintext, optionalEntropy: null, DataProtectionScope.LocalMachine);

        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(_path, encrypted);
        }
    }

    /// <summary>Null when there is no cache, or it is unreadable on this machine.</summary>
    public LicenseSnapshot? Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return null;
            try
            {
                var plaintext = ProtectedData.Unprotect(
                    File.ReadAllBytes(_path),
                    optionalEntropy: null,
                    DataProtectionScope.LocalMachine);
                return JsonSerializer.Deserialize<LicenseSnapshot>(plaintext);
            }
            // Copied from another machine, or truncated: treat as no cache at all.
            catch (Exception e) when (e is CryptographicException or JsonException or IOException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// "Now" according to the server's clock plus elapsed uptime — never the local wall
    /// clock, which the shop can set backwards. Null when the machine has rebooted since
    /// the snapshot (tick count restarted), so elapsed time is unknowable until the next
    /// successful check-in.
    /// </summary>
    public static DateTimeOffset? ProjectedNow(LicenseSnapshot snapshot, long tickCountNow)
    {
        var elapsedMs = tickCountNow - snapshot.CapturedTickCount;
        return elapsedMs < 0 ? null : snapshot.ServerTime.AddMilliseconds(elapsedMs);
    }

    /// <summary>Grace days left, or null when it cannot be projected (see ProjectedNow).</summary>
    public static int? GraceDaysRemainingNow(LicenseSnapshot snapshot, long tickCountNow)
    {
        if (ProjectedNow(snapshot, tickCountNow) is not { } now) return null;
        if (now < snapshot.ExpiresAt) return GraceDays;

        var daysSinceExpiry = (int)Math.Floor((now - snapshot.ExpiresAt).TotalDays);
        return Math.Max(0, GraceDays - daysSinceExpiry);
    }
}
