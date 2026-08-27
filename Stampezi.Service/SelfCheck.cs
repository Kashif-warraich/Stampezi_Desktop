using System.Text.Json;

namespace Stampezi.Service;

/// <summary>
/// The logic that is easy to get wrong and painful to debug in a service: collision-free
/// file naming, and grace projected off the server clock. Run with:
/// dotnet run --project Stampezi.Service -- --self-check
/// </summary>
public static class SelfCheck
{
    public static int Run()
    {
        CheckUniqueNaming();
        CheckUntrustedNames();
        CheckGraceProjection();
        CheckEncryptedCache();
        CheckCacheLocation();
        CheckLicenseGate();
        CheckEventPayloads();
        CheckFingerprint();
        CheckRelaunchDecision();
        CheckTaskDefinition();
        CheckUpdateDecision();
        CheckUpdateTask();
        CheckAuthenticode();
        CheckSetupIni();
        Console.WriteLine(
            "ok: naming, grace projection, encrypted cache, cache location, licence gate, payloads, "
            + "fingerprint, relaunch rule, task definition, update decision, update task, "
            + "signature check, setup.ini binding");
        return 0;
    }

    // Throws in Release too, unlike Debug.Assert.
    private static void Check(bool condition, string because)
    {
        if (!condition) throw new InvalidOperationException($"self-check failed: {because}");
    }

    private static string Create(string folder, string fileName)
    {
        using var stream = IncomingFile.CreateUnique(folder, fileName);
        return Path.GetFileName(stream.Name);
    }

    private static void CheckUniqueNaming()
    {
        var folder = Directory.CreateTempSubdirectory("stampezi-check").FullName;
        try
        {
            Check(Create(folder, "quote.pdf") == "quote.pdf", "first write keeps the original name");
            Check(Create(folder, "quote.pdf") == "quote (1).pdf", "second gets (1) before the extension");
            Check(Create(folder, "quote.pdf") == "quote (2).pdf", "third gets (2)");
            Check(Create(folder, "no-extension") == "no-extension", "extension is optional");
            Check(Create(folder, "no-extension") == "no-extension (1)", "suffix works without an extension");
            Check(Directory.GetFiles(folder).Length == 5, "nothing was overwritten");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckUntrustedNames()
    {
        // The portal echoes back a customer-supplied name; none of these may escape the folder.
        Check(IncomingFile.SafeName(@"..\..\Windows\evil.exe") == "evil.exe", "windows traversal stripped");
        Check(IncomingFile.SafeName("../../etc/passwd") == "passwd", "posix traversal stripped");
        Check(IncomingFile.SafeName(@"C:\Windows\System32\hosts") == "hosts", "absolute path stripped");
        Check(IncomingFile.SafeName("in:valid?.pdf") == "in_valid_.pdf", "invalid characters replaced");
        Check(IncomingFile.SafeName("trailing.dots...") == "trailing.dots", "trailing dots trimmed");
        Check(IncomingFile.SafeName("   ") == "download", "blank name still produces a file");
        Check(IncomingFile.SafeName("plain.pdf") == "plain.pdf", "ordinary names pass through");
    }

    private static void CheckEncryptedCache()
    {
        var folder = Directory.CreateTempSubdirectory("stampezi-cache").FullName;
        var path = Path.Combine(folder, "backend", "data", "license.cache");
        try
        {
            var store = new LicenseCacheStore(path);
            var snapshot = new LicenseSnapshot(
                "grace",
                new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 9, 3, 0, 0, 0, TimeSpan.Zero),
                3,
                12345);

            store.Save(snapshot);
            Check(File.Exists(path), "cache file is created, nested folders included");

            var bytes = File.ReadAllBytes(path);
            Check(
                !System.Text.Encoding.UTF8.GetString(bytes).Contains("grace"),
                "cache is encrypted, not plaintext JSON");

            Check(store.Load() == snapshot, "round-trips through DPAPI unchanged");

            // Simulates a cache copied from another machine: DPAPI cannot open it.
            File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);
            Check(store.Load() is null, "undecryptable cache reads as no cache, not a crash");

            File.Delete(path);
            Check(store.Load() is null, "missing cache reads as no cache");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckCacheLocation()
    {
        var programData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Stampezi");

        Check(
            LicenseCacheStore.DefaultPath.StartsWith(programData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "the cache sits under the ProgramData folder the uninstaller offers to delete");
        Check(
            !LicenseCacheStore.DefaultPath.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase),
            "and never inside the install root, which an upgrade re-extracts over the top");
    }

    private static void CheckLicenseGate()
    {
        var tick = Environment.TickCount64;
        var serverNow = new DateTimeOffset(2026, 9, 3, 0, 0, 0, TimeSpan.Zero);

        // ServerTime == the captured tick, so the projected "now" is exactly serverNow.
        LicenseSnapshot At(int daysUntilExpiry) => new(
            "valid", serverNow.AddDays(daysUntilExpiry), serverNow, LicenseCacheStore.GraceDays, tick);

        Check(!PollingFallbackService.IsBlockedByLicense(null, tick), "no cache keeps delivering");
        Check(!PollingFallbackService.IsBlockedByLicense(At(30), tick), "an active licence delivers");
        Check(!PollingFallbackService.IsBlockedByLicense(At(-2), tick), "inside grace still delivers");
        Check(
            PollingFallbackService.IsBlockedByLicense(At(-LicenseCacheStore.GraceDays - 1), tick),
            "burned-through grace stops delivery");

        // A tick count below the captured one means the machine rebooted: elapsed time is
        // unknowable, and guessing must not cut off a shop that has paid.
        Check(
            !PollingFallbackService.IsBlockedByLicense(At(-LicenseCacheStore.GraceDays - 1), tick - 1),
            "a reboot never cuts a shop off");
    }

    private static void CheckEventPayloads()
    {
        // Exact shapes Stampezi.Notifier parses. Changing a key here breaks the notifier.
        var fileArrived = JsonSerializer.Serialize(EventPayloads.FileArrived(@"C:\Stampezi\quote (1).pdf"));
        Check(fileArrived.Contains("\"type\":\"file_arrived\""), "file_arrived type");
        Check(fileArrived.Contains("\"fileName\":\"quote (1).pdf\""), "file name only, no directory");
        Check(fileArrived.Contains("\"receivedAt\":\""), "receivedAt present");

        var expiresAt = new DateTimeOffset(2026, 9, 1, 10, 30, 0, TimeSpan.Zero);
        var warning = JsonSerializer.Serialize(EventPayloads.LicenseWarning(3, expiresAt));
        Check(
            warning == "{\"type\":\"license_warning\",\"daysLeft\":3,\"expiresAt\":\"2026-09-01T10:30:00.0000000Z\"}",
            $"license_warning shape, got {warning}");
        Check(!warning.Contains("\\u"), "no escaped characters in the timestamp");

        var expired = JsonSerializer.Serialize(EventPayloads.LicenseExpired());
        Check(expired == "{\"type\":\"license_expired\"}", $"license_expired shape, got {expired}");

        // One line per event: the notifier reads line by line, so no payload may contain a newline.
        foreach (var line in new[] { fileArrived, warning, expired })
            Check(!line.Contains('\n'), "payload is a single line");
    }

    private static void CheckFingerprint()
    {
        var fingerprint = HardwareFingerprint.Compute();
        Check(fingerprint.Length == 64, "SHA256 hex is 64 characters");
        Check(fingerprint.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "lower-case hex only");
        Check(fingerprint == HardwareFingerprint.Compute(), "stable across calls");
        Check(
            fingerprint != Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("|")))
                .ToLowerInvariant(),
            "not the empty-WMI constant that would collide across machines");
    }

    private static void CheckRelaunchDecision()
    {
        var quiet = TimeSpan.FromMinutes(3);
        var brief = TimeSpan.FromSeconds(30);

        Check(
            NotifierSupervisorService.ShouldRelaunch(hasClient: false, quiet, sessionActive: true),
            "quiet pipe with someone logged on -> relaunch");
        Check(
            !NotifierSupervisorService.ShouldRelaunch(hasClient: true, TimeSpan.Zero, sessionActive: true),
            "notifier already connected -> leave it alone");
        Check(
            !NotifierSupervisorService.ShouldRelaunch(hasClient: false, brief, sessionActive: true),
            "brief gap is a notifier restart, not a failure");
        Check(
            !NotifierSupervisorService.ShouldRelaunch(hasClient: false, quiet, sessionActive: false),
            "nobody logged on -> nothing to show a window to");
        Check(
            !NotifierSupervisorService.ShouldRelaunch(hasClient: false, TimeSpan.FromMinutes(2), sessionActive: true),
            "threshold is strictly greater than 2 minutes");
    }

    private static void CheckTaskDefinition()
    {
        // Registering needs admin, but building the definition does not — this catches a
        // malformed trigger, principal or action without touching the machine.
        using var taskService = new Microsoft.Win32.TaskScheduler.TaskService();
        var xml = NotifierSupervisorService
            .BuildDefinition(taskService, @"C:\Program Files\Stampezi\Stampezi.Notifier.exe")
            .XmlText;

        Check(xml.Contains("<LogonTrigger>"), "logon trigger present");
        Check(!xml.Contains("<UserId>"), "no UserId on the trigger, so it fires for any user");
        Check(xml.Contains("<RunLevel>LeastPrivilege</RunLevel>"), "least-privilege run level");
        Check(xml.Contains("<GroupId>"), "runs as the logged-on user group");
        Check(xml.Contains("Stampezi.Notifier.exe"), "action points at the notifier");
        Check(
            xml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"),
            "starts on battery too");
        Check(xml.Contains("<MultipleInstancesPolicy>IgnoreNew"), "no duplicate notifiers");
    }

    /// <summary>
    /// setup.ini is hand-edited on shop PCs, so prove the shipped template actually binds -
    /// including the keys that sit above the [StoragePaths] section.
    /// </summary>
    private static void CheckUpdateDecision()
    {
        Check(!AgentUpdater.ShouldInstall("1.0.0", null), "no target means no update");
        Check(!AgentUpdater.ShouldInstall("1.0.0", ""), "a blank target means no update");
        Check(!AgentUpdater.ShouldInstall("1.0.0", "1.0.0"), "already on target");
        Check(AgentUpdater.ShouldInstall("1.0.0", "1.0.1"), "a newer target installs");

        // The rollback path. An "is there something newer" test would refuse this, and a bad
        // release could never be pulled back off a shop.
        Check(AgentUpdater.ShouldInstall("1.0.1", "1.0.0"), "an older target installs too");

        Check(AgentUpdater.ShouldInstall("1.0.9", "1.0.10"), "1.0.10 differs from 1.0.9");
        Check(!AgentUpdater.ShouldInstall("1.0.0", "latest"), "junk from the portal is ignored");

        Check(
            Version.TryParse(AgentVersion.Current, out _),
            $"this build reports a parsable version, got \"{AgentVersion.Current}\"");
    }

    private static void CheckUpdateTask()
    {
        using var taskService = new Microsoft.Win32.TaskScheduler.TaskService();
        var definition = AgentUpdater.BuildTaskDefinition(
            taskService,
            @"C:\ProgramData\Stampezi\update\StampeziSetup-1.0.1.exe",
            "--licence 4821903775 --api \"https://portal.example.com\" --no-elevate");
        var xml = definition.XmlText;

        Check(xml.Contains("SYSTEM") || xml.Contains("S-1-5-18"),
            "runs as SYSTEM, so it outlives the service it is about to stop");
        Check(xml.Contains("<RunLevel>HighestAvailable</RunLevel>"),
            "runs elevated, with no UAC prompt to wait for");
        Check(xml.Contains("StampeziSetup-1.0.1.exe"), "action points at the downloaded installer");
        Check(xml.Contains("update.log"), "and redirects the installer's output to a log");
        Check(!xml.Contains("--force"), "never --force: that would overwrite the shop's setup.ini");
        Check(!xml.Contains("--gui"), "never --gui: nobody is there to click it");
        Check(xml.Contains("<EndBoundary>"),
            "the trigger expires, so a machine that was off does not install a stale build later");
        Check(definition.Settings.DeleteExpiredTaskAfter > TimeSpan.Zero,
            "and the expired task removes itself");
    }

    private static void CheckAuthenticode()
    {
        // Deterministic negatives first: these hold on any machine.
        var unsigned = Path.Combine(Path.GetTempPath(), $"stampezi-unsigned-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(unsigned, new byte[1024]);
        try
        {
            Check(!Authenticode.IsSignatureValid(unsigned), "an unsigned file is rejected");
            Check(Authenticode.SignerThumbprint(unsigned) is null, "and reports no signer");
        }
        finally
        {
            File.Delete(unsigned);
        }

        // The positive side needs a file carrying its OWN signature. Most of Windows is
        // catalog-signed instead, and WinVerifyTrust is deliberately not asked to consult
        // catalogs here: our installer is signed in the build, and a catalog entry sitting
        // on the shop's machine must never be able to vouch for it.
        var signed = EmbeddedSignedProbe();
        if (signed is null) return;

        Check(Authenticode.IsSignatureValid(signed), $"{Path.GetFileName(signed)} verifies");
        Check(Authenticode.SignerThumbprint(signed)?.Length == 40, "and its signer thumbprint reads back");

        // The one that matters. Modify a byte and verification must fail - proving this
        // checks the file's contents, not merely that a certificate is stapled to it.
        // Reading the certificate alone would still happily name the original signer.
        var tampered = Path.Combine(Path.GetTempPath(), $"stampezi-tampered-{Guid.NewGuid():N}.exe");
        File.Copy(signed, tampered, overwrite: true);
        try
        {
            using (var stream = File.Open(tampered, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Seek(stream.Length / 2, SeekOrigin.Begin);
                var original = stream.ReadByte();
                stream.Seek(-1, SeekOrigin.Current);
                stream.WriteByte((byte)(original ^ 0xFF));
            }

            Check(!Authenticode.IsSignatureValid(tampered), "a modified copy stops verifying");
        }
        finally
        {
            File.Delete(tampered);
        }
    }

    /// <summary>An installed file with an embedded signature, or null if none is around.</summary>
    private static string? EmbeddedSignedProbe()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
            Environment.ProcessPath ?? ""
        ];

        return candidates.FirstOrDefault(
            path => path.Length > 0 && File.Exists(path) && Authenticode.IsSignatureValid(path));
    }

    private static void CheckSetupIni()
    {
        var folder = Directory.CreateTempSubdirectory("stampezi-ini").FullName;
        var path = Path.Combine(folder, "setup.ini");
        try
        {
            File.WriteAllText(path, """
                ; comment line
                ShopLicence=4821903775
                RetentionMinutes=45
                LicenseCheckIntervalMinutes=6
                PollingIntervalSeconds=15
                ApiBaseUrl=https://portal.example.com

                [StoragePaths]
                IncomingFolder=D:\Jobs
                """);

            var options = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddIniFile(path, optional: false)
                .Build()
                .Get<StampeziOptions>()!;

            Check(options.ShopLicence == "4821903775", "licence number binds from the ini root");
            Check(options.RetentionMinutes == 45, "RetentionMinutes binds");
            Check(options.EffectiveRetentionMinutes == 45, "and is what cleanup applies");
            Check(options.LicenseCheckIntervalMinutes == 6, "LicenseCheckIntervalMinutes binds");
            Check(options.EffectiveLicenseCheckMinutes == 6, "and is what the check loop uses");
            Check(options.PollingIntervalSeconds == 15, "PollingIntervalSeconds binds");
            Check(options.StoragePaths.IncomingFolder == @"D:\Jobs", "[StoragePaths] section binds");
            Check(options.ApiBaseUrl == "https://portal.example.com", "ini can override ApiBaseUrl");

            options.Validate(); // Throws if the licence shape or intervals are wrong.

            // An ini written by an installer that predates RetentionMinutes. Getting this
            // wrong would delete a shop's files sixty times sooner than they configured.
            File.WriteAllText(path, """
                ShopLicence=4821903775
                RetentionHours=72
                LicenseCheckIntervalHours=8
                """);
            var legacy = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddIniFile(path, optional: false)
                .Build()
                .Get<StampeziOptions>()!;

            Check(legacy.RetentionMinutes == 30, "a missing RetentionMinutes falls to the default");
            Check(legacy.EffectiveRetentionMinutes == 72 * 60, "but the legacy RetentionHours still wins");
            Check(legacy.EffectiveLicenseCheckMinutes == 8 * 60, "and the legacy check interval too");
            Check(
                new StampeziOptions().EffectiveRetentionMinutes == 30,
                "and with neither key set, files go after 30 minutes");
            Check(
                new StampeziOptions().EffectiveLicenseCheckMinutes == 1,
                "and the portal is checked every minute");

            options.ShopLicence = "12345";
            var rejected = false;
            try { options.Validate(); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "a licence that is not 10 digits fails at startup");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void CheckGraceProjection()
    {
        var serverTime = new DateTimeOffset(2026, 8, 17, 12, 0, 0, TimeSpan.Zero);
        const long captured = 1_000_000;
        var day = (long)TimeSpan.FromDays(1).TotalMilliseconds;

        LicenseSnapshot At(double expiryOffsetDays) =>
            new("grace", serverTime.AddDays(expiryOffsetDays), serverTime, 5, captured);

        Check(LicenseCacheStore.GraceDaysRemainingNow(At(10), captured) == 5, "not expired");
        Check(LicenseCacheStore.GraceDaysRemainingNow(At(0), captured) == 5, "expires exactly now");
        Check(LicenseCacheStore.GraceDaysRemainingNow(At(-1), captured) == 4, "one day past expiry");
        Check(LicenseCacheStore.GraceDaysRemainingNow(At(-5), captured) == 0, "grace burned through");
        Check(LicenseCacheStore.GraceDaysRemainingNow(At(-99), captured) == 0, "never negative");

        // Uptime advances even though no new check-in happened.
        Check(
            LicenseCacheStore.GraceDaysRemainingNow(At(-1), captured + 2 * day) == 2,
            "elapsed uptime counts against grace");

        // A local clock set backwards must not matter: nothing here reads DateTime.Now.
        Check(
            LicenseCacheStore.ProjectedNow(At(-1), captured + day) == serverTime.AddDays(1),
            "projection is server time plus uptime");

        // Reboot resets TickCount64, so elapsed time is unknowable.
        Check(LicenseCacheStore.ProjectedNow(At(-1), captured - 5000) is null, "tick count went backwards");
        Check(
            LicenseCacheStore.GraceDaysRemainingNow(At(-1), captured - 5000) is null,
            "no grace answer after a reboot until the next check-in");
    }
}
