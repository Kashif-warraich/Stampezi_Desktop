using System.Text.RegularExpressions;

namespace Stampezi.Installer;

/// <summary>Everything the installer needs, from the command line or from prompts.</summary>
public sealed class InstallerOptions
{
    /// <summary>The one portal every shop talks to. --api overrides it for a test deployment.</summary>
    public const string DefaultApiBaseUrl = "https://stampezi-portal.onrender.com";

    public string ShopLicence { get; set; } = "";
    public string ApiBaseUrl { get; set; } = DefaultApiBaseUrl;
    public string InstallRoot { get; set; } = @"C:\Program Files\Stampezi";
    public string IncomingFolder { get; set; } = @"C:\Stampezi";
    public int RetentionMinutes { get; set; } = 30;
    public int LicenseCheckIntervalMinutes { get; set; } = 1;
    public int PollingIntervalSeconds { get; set; } = 10;

    public bool Uninstall { get; set; }
    public bool Force { get; set; }

    /// <summary>
    /// Lay down folders, files and setup.ini but do not touch the service. For pre-staging an
    /// image, or for checking a payload into a writable folder without elevation.
    /// </summary>
    public bool StageOnly { get; set; }
    public bool NoElevate { get; set; }
    public bool RemoveIncomingFolder { get; set; }
    public bool RemoveLogs { get; set; }
    public bool Help { get; set; }

    /// <summary>
    /// Show the setup window. Implied when nothing was passed, so a double-click gets the
    /// window and a script with arguments stays on the command line.
    /// </summary>
    public bool Gui { get; set; }

    public string BackendDir => Path.Combine(InstallRoot, "backend");
    public string FrontendDir => Path.Combine(InstallRoot, "frontend");
    public string IniPath => Path.Combine(InstallRoot, "ini", "setup.ini");
    public string ServiceExe => Path.Combine(BackendDir, "Stampezi.Service.exe");

    public static bool IsLicence(string value) => Regex.IsMatch(value, "^[1-9][0-9]{9}$");

    /// <summary>
    /// The uninstaller is a copy of this exe called Uninstall.exe, left in the install root.
    /// Running it means "uninstall", and its own folder is the install root - so an install
    /// that went somewhere other than the default removes itself without being told where.
    /// </summary>
    public static bool RunningAsUninstaller =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "")
            .StartsWith("uninstall", StringComparison.OrdinalIgnoreCase);

    public static InstallerOptions Parse(string[] args)
    {
        var options = new InstallerOptions { Gui = args.Length == 0 };

        if (RunningAsUninstaller)
        {
            options.Uninstall = true;
            options.InstallRoot = Path.GetDirectoryName(Environment.ProcessPath!)!;
        }

        // Arguments are read after that, so an explicit --install-root still wins.
        for (var i = 0; i < args.Length; i++)
        {
            string Next(string name) =>
                i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{name} needs a value.");

            switch (args[i].ToLowerInvariant())
            {
                case "--licence" or "--license": options.ShopLicence = Next(args[i]); break;
                case "--api": options.ApiBaseUrl = Next(args[i]); break;
                case "--install-root": options.InstallRoot = Next(args[i]); break;
                case "--incoming": options.IncomingFolder = Next(args[i]); break;
                case "--retention-minutes": options.RetentionMinutes = int.Parse(Next(args[i])); break;
                // The name this took before retention was expressed in minutes; still accepted
                // so a shop's existing deployment script does not break on upgrade.
                case "--retention-hours": options.RetentionMinutes = int.Parse(Next(args[i])) * 60; break;
                case "--license-check-minutes": options.LicenseCheckIntervalMinutes = int.Parse(Next(args[i])); break;
                // The name this took before the interval was expressed in minutes.
                case "--license-check-hours": options.LicenseCheckIntervalMinutes = int.Parse(Next(args[i])) * 60; break;
                case "--polling-seconds": options.PollingIntervalSeconds = int.Parse(Next(args[i])); break;
                case "--gui": options.Gui = true; break;
                case "--uninstall": options.Uninstall = true; break;
                case "--stage-only": options.StageOnly = true; break;
                case "--force": options.Force = true; break;
                case "--no-elevate": options.NoElevate = true; break;
                case "--remove-incoming": options.RemoveIncomingFolder = true; break;
                case "--remove-logs": options.RemoveLogs = true; break;
                case "-h" or "--help" or "/?": options.Help = true; break;
                default: throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }

        if (options.Uninstall) options.ReadIncomingFolderFromIni();

        return options;
    }

    /// <summary>
    /// setup.ini is the only record of where a custom install put customer files. Read it so
    /// an uninstall reports - and with --remove-incoming deletes - the folder actually in use
    /// rather than the default. A regex, not the INI configuration provider: one key, and the
    /// installer carries no configuration packages.
    /// </summary>
    public void ReadIncomingFolderFromIni()
    {
        if (!File.Exists(IniPath)) return;

        var match = Regex.Match(
            File.ReadAllText(IniPath),
            @"^\s*IncomingFolder\s*=\s*(.+?)\s*$",
            RegexOptions.Multiline);

        if (match.Success) IncomingFolder = match.Groups[1].Value;
    }

    public void Validate()
    {
        if (!IsLicence(ShopLicence))
            throw new ArgumentException("--licence must be the shop's 10-digit licence number.");
        if (!Uri.IsWellFormedUriString(ApiBaseUrl, UriKind.Absolute))
            throw new ArgumentException("--api must be an absolute URL, e.g. https://portal.example.com");
        if (RetentionMinutes < 1 || LicenseCheckIntervalMinutes < 1 || PollingIntervalSeconds < 1)
            throw new ArgumentException("Intervals and retention must be at least 1.");
    }

    /// <summary>
    /// Rebuilt for the elevated relaunch, so the child does the same work. The licence is
    /// omitted when empty - in window mode it has not been typed yet, and passing a bare
    /// --licence would swallow the next argument as its value.
    /// </summary>
    public string ToArguments() =>
        string.Join(' ', new[]
        {
            Gui ? "--gui" : "",
            Uninstall ? "--uninstall" : "",
            !Uninstall && IsLicence(ShopLicence) ? $"--licence {ShopLicence}" : "",
            Uninstall ? "" : $"--api \"{ApiBaseUrl}\"",
            $"--install-root \"{InstallRoot}\"",
            $"--incoming \"{IncomingFolder}\"",
            Uninstall ? "" : $"--retention-minutes {RetentionMinutes}",
            Uninstall ? "" : $"--license-check-minutes {LicenseCheckIntervalMinutes}",
            Uninstall ? "" : $"--polling-seconds {PollingIntervalSeconds}",
            Force ? "--force" : "",
            // Carried over so a relaunch does not ask for elevation the caller opted out of.
            NoElevate ? "--no-elevate" : "",
            StageOnly ? "--stage-only" : "",
            RemoveIncomingFolder ? "--remove-incoming" : "",
            RemoveLogs ? "--remove-logs" : "",
        }.Where(part => part.Length > 0));
}
