namespace Stampezi.Service;

public sealed class StampeziOptions
{
    private const string DefaultSetupIniPath = @"C:\Program Files\Stampezi\ini\setup.ini";

    /// <summary>
    /// Where the setup.ini carrying the per-shop settings lives. STAMPEZI_SETUP_INI overrides
    /// it, so the service can be run against a test copy without writing to Program Files.
    /// A relative path is taken from the exe's folder, not the working directory, which is
    /// what lets launchSettings.json say just "setup.dev.ini".
    /// </summary>
    public static string SetupIniPath =>
        Environment.GetEnvironmentVariable("STAMPEZI_SETUP_INI") is { Length: > 0 } custom
            ? Path.GetFullPath(custom, AppContext.BaseDirectory)
            : DefaultSetupIniPath;

    public string ApiBaseUrl { get; set; } = "";

    /// <summary>The shop's permanent 10-digit licence number, from setup.ini.</summary>
    public string ShopLicence { get; set; } = "";

    public StoragePathOptions StoragePaths { get; set; } = new();

    /// <summary>
    /// How long a delivered file stays in the incoming folder before cleanup deletes it.
    /// Minutes rather than hours: a shop wants a customer's documents gone shortly after
    /// they come off the printer, not the next day.
    /// </summary>
    public int RetentionMinutes { get; set; } = 30;

    /// <summary>
    /// What this setting was called before it was expressed in minutes. Still honoured when
    /// an ini written by an older installer carries it, so upgrading cannot silently start
    /// deleting a shop's files ninety-six times sooner than they configured. Zero = not set.
    /// </summary>
    public int RetentionHours { get; set; }

    /// <summary>The retention actually applied, legacy key included.</summary>
    public int EffectiveRetentionMinutes => RetentionHours > 0 ? RetentionHours * 60 : RetentionMinutes;
    /// <summary>
    /// How often the portal is asked about the licence - and, riding along in that same
    /// call, which build this shop should be running. Minutes, so a rollout can be watched
    /// happening instead of waited out overnight.
    /// </summary>
    public int LicenseCheckIntervalMinutes { get; set; } = 1;

    /// <summary>
    /// What this was called before it was expressed in minutes. Still honoured when an ini
    /// written by an older installer carries it, so an upgrade does not silently start
    /// hitting the portal seven hundred times more often than the shop was configured for.
    /// Zero = not set.
    /// </summary>
    public int LicenseCheckIntervalHours { get; set; }

    /// <summary>The interval actually used, legacy key included.</summary>
    public int EffectiveLicenseCheckMinutes =>
        LicenseCheckIntervalHours > 0 ? LicenseCheckIntervalHours * 60 : LicenseCheckIntervalMinutes;

    /// <summary>
    /// Installs an update whose signature cannot be pinned, because this build carries no
    /// expected certificate thumbprint yet. Testing only - it turns the update channel into
    /// "run whatever the portal points at".
    /// </summary>
    public bool AllowUnsignedUpdates { get; set; }
    public int PollingIntervalSeconds { get; set; } = 10;

    /// <summary>Throws at startup rather than failing silently every polling cycle.</summary>
    public void Validate()
    {
        if (!Uri.TryCreate(ApiBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("ApiBaseUrl must be an absolute URL.");

        if (!System.Text.RegularExpressions.Regex.IsMatch(ShopLicence, "^[1-9][0-9]{9}$"))
            throw new InvalidOperationException(
                $"ShopLicence must be the shop's 10-digit licence number. Set it in {SetupIniPath}.");

        if (string.IsNullOrWhiteSpace(StoragePaths.IncomingFolder))
            throw new InvalidOperationException("StoragePaths:IncomingFolder is not configured.");
        if (PollingIntervalSeconds < 1 || EffectiveRetentionMinutes < 1 || EffectiveLicenseCheckMinutes < 1)
            throw new InvalidOperationException("Intervals and RetentionMinutes must be at least 1.");
    }
}

public sealed class StoragePathOptions
{
    public string IncomingFolder { get; set; } = @"C:\Stampezi";
}
