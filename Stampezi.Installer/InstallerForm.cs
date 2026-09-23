using System.Drawing;
using System.Windows.Forms;

namespace Stampezi.Installer;

/// <summary>
/// The whole UI: one window that installs or removes, depending on how it was started.
/// Built in code rather than a designer file - the layout is short enough to read, and a
/// .Designer.cs would be another file to keep in step.
/// </summary>
public sealed class InstallerForm : Form
{
    private static readonly Color Accent = Color.FromArgb(15, 108, 189);
    private static readonly Color AccentHover = Color.FromArgb(11, 90, 158);
    private static readonly Color Danger = Color.FromArgb(176, 42, 55);
    private static readonly Color Success = Color.FromArgb(16, 124, 16);
    private static readonly Color Body = Color.FromArgb(250, 250, 250);
    private static readonly Color Line = Color.FromArgb(225, 225, 225);
    private static readonly Color Muted = Color.FromArgb(96, 96, 96);

    /// <summary>Seconds the finished window waits before closing itself.</summary>
    private const int AutoCloseSeconds = 8;

    private readonly InstallerOptions _options;
    private readonly TextBox _licence = new();
    private readonly TextBox _log = new();
    private readonly ProgressBar _progress = new();
    private readonly Button _action = new();
    private readonly Button _close = new();
    private readonly Label _status = new();

    // One timer, only ever running after a successful finish.
    private readonly System.Windows.Forms.Timer _autoClose = new() { Interval = 1000 };
    private int _secondsLeft = AutoCloseSeconds;
    private bool _busy;

    public InstallerForm(InstallerOptions options)
    {
        _options = options;
        var removing = options.Uninstall;

        Text = removing ? "Stampezi - Uninstall" : "Stampezi - Setup";
        ClientSize = new Size(600, 508);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Body;
        Font = new Font("Segoe UI", 9F);

        Controls.Add(BuildHeader(removing));

        if (removing) BuildRemoveList();
        else BuildLicenceRow();

        BuildSummary();
        BuildProgress();
        BuildLog();
        BuildFooter(removing);

        // Any deliberate interaction cancels the countdown - reading the log should not be a race.
        KeyPreview = true;
        KeyDown += (_, _) => CancelAutoClose();
        _autoClose.Tick += (_, _) => Tick();

        UpdateActionState();
    }

    // ------------------------------------------------------------------------------- layout

    private Panel BuildHeader(bool removing)
    {
        var header = new Panel
        {
            Location = new Point(0, 0),
            Size = new Size(ClientSize.Width, 78),
            BackColor = Color.White,
        };

        var title = new Label
        {
            Text = removing ? "Remove Stampezi" : "Set up Stampezi",
            Font = new Font("Segoe UI Semibold", 15F, FontStyle.Regular),
            ForeColor = removing ? Danger : Accent,
            Location = new Point(24, 14),
            AutoSize = true,
        };

        var subtitle = new Label
        {
            Text = removing
                ? "Removes Stampezi and everything it stored from this PC."
                : "Installs the background service and the notifier that shows new files.",
            ForeColor = Muted,
            Location = new Point(26, 46),
            AutoSize = true,
        };

        // A hairline instead of a border: the same separator Windows' own wizards use.
        var rule = new Panel
        {
            Location = new Point(0, 77),
            Size = new Size(ClientSize.Width, 1),
            BackColor = Line,
        };

        header.Controls.AddRange([title, subtitle, rule]);
        return header;
    }

    private void BuildLicenceRow()
    {
        var label = new Label
        {
            Text = "Shop licence",
            Font = new Font("Segoe UI Semibold", 9F),
            Location = new Point(24, 100),
            AutoSize = true,
        };

        _licence.Location = new Point(24, 122);
        _licence.Size = new Size(170, 30);
        _licence.Font = new Font("Segoe UI", 12F);
        _licence.MaxLength = 10;
        _licence.Text = _options.ShopLicence;
        _licence.PlaceholderText = "10 digits";
        // Digits only: the portal never issues anything else, so reject at the keystroke.
        _licence.KeyPress += (_, e) => e.Handled = !char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar);
        _licence.TextChanged += (_, _) => UpdateActionState();

        var hint = new Label
        {
            Text = "Find it on the shop's page in the portal.",
            ForeColor = Muted,
            Location = new Point(206, 130),
            AutoSize = true,
        };

        Controls.AddRange([label, _licence, hint]);
    }

    /// <summary>No choices: uninstall removes everything, and this says what that means.</summary>
    private void BuildRemoveList()
    {
        var label = new Label
        {
            Text = "Will be deleted",
            Font = new Font("Segoe UI Semibold", 9F),
            Location = new Point(24, 100),
            AutoSize = true,
        };

        // One fixed-width line each, not one label: the incoming folder is a full path, and
        // wrapped it pushes the lines after it out of sight. The tooltip still shows it whole.
        var items = new[]
        {
            "The service, the notifier and settings",
            $"Customer files in {_options.IncomingFolder}",
            "Logs and the licence cache",
        }.Select((text, i) => new Label
        {
            Text = text,
            Location = new Point(24, 122 + i * 18),
            Size = new Size(552, 18),
            AutoEllipsis = true,
        }).ToArray();
        new ToolTip().SetToolTip(items[1], _options.IncomingFolder);

        Controls.Add(label);
        Controls.AddRange(items);
    }

    private void BuildSummary()
    {
        var summary = new Label
        {
            Text = _options.Uninstall
                ? $"Folder    {_options.InstallRoot}"
                : $"Portal    {_options.ApiBaseUrl}\nFolder    {_options.InstallRoot}",
            ForeColor = Muted,
            Font = new Font("Segoe UI", 8.5F),
            Location = new Point(24, _options.Uninstall ? 184 : 168),
            // Fixed width with an ellipsis: an install path can be long enough to run off the
            // window, and AutoSize would happily let it.
            Size = new Size(552, _options.Uninstall ? 18 : 34),
            AutoEllipsis = true,
        };

        Controls.Add(summary);
    }

    private void BuildProgress()
    {
        // Marquee, not a wait cursor: UseWaitCursor only re-evaluates when the mouse moves, so
        // the hourglass sticks on a window nobody is touching and the install looks hung.
        _progress.Location = new Point(24, 214);
        _progress.Size = new Size(552, 4);
        _progress.Style = ProgressBarStyle.Marquee;
        _progress.MarqueeAnimationSpeed = 25;
        _progress.Visible = false;

        Controls.Add(_progress);
    }

    private void BuildLog()
    {
        _log.Location = new Point(24, 228);
        _log.Size = new Size(552, 190);
        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.BackColor = Color.White;
        _log.BorderStyle = BorderStyle.FixedSingle;
        _log.Font = new Font("Consolas", 8.5F);
        _log.MouseDown += (_, _) => CancelAutoClose();
        _log.Text = _options.Uninstall
            ? "Ready. Nothing has been removed yet."
            : "Ready. Enter the licence number, then choose Install.";

        Controls.Add(_log);
    }

    private void BuildFooter(bool removing)
    {
        _status.Location = new Point(24, 438);
        _status.Size = new Size(320, 24);
        _status.Font = new Font("Segoe UI Semibold", 9F);
        _status.Text = "";

        _action.Text = removing ? "Uninstall" : "Install";
        Style(_action, primary: true, removing);
        _action.Location = new Point(352, 434);
        _action.Click += async (_, _) =>
        {
            if (removing && !ConfirmUninstall()) return;
            await RunAsync();
        };

        _close.Text = "Close";
        Style(_close, primary: false, removing);
        _close.Location = new Point(468, 434);
        _close.Click += (_, _) => Close();

        Controls.AddRange([_status, _action, _close]);
        AcceptButton = _action;
    }

    /// <summary>Flat buttons, because the 1990s bevel is most of what makes a dialog look old.</summary>
    private static void Style(Button button, bool primary, bool removing)
    {
        var fill = removing ? Danger : Accent;

        button.Size = new Size(108, 34);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Line;
        button.BackColor = primary ? fill : Color.White;
        button.ForeColor = primary ? Color.White : Color.FromArgb(32, 32, 32);
        button.Cursor = Cursors.Hand;
        button.UseVisualStyleBackColor = false;

        if (!primary) return;

        button.FlatAppearance.MouseOverBackColor = removing ? Danger : AccentHover;
        // A flat button greys out to an unreadable smear on its own; repaint it by hand.
        button.EnabledChanged += (_, _) =>
        {
            button.BackColor = button.Enabled ? fill : Color.FromArgb(205, 205, 205);
            button.ForeColor = button.Enabled ? Color.White : Color.FromArgb(130, 130, 130);
        };
    }

    // -------------------------------------------------------------------------------- state

    private void UpdateActionState() =>
        _action.Enabled = _options.Uninstall || InstallerOptions.IsLicence(_licence.Text.Trim());

    private void Log(string line)
    {
        // Called from the worker thread; controls belong to the UI thread.
        if (InvokeRequired) { BeginInvoke(() => Log(line)); return; }

        _log.AppendText(line + Environment.NewLine);
        // Keep the newest line in view without stealing focus from the buttons.
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private async Task RunAsync()
    {
        _options.ShopLicence = _licence.Text.Trim();

        SetBusy(true);
        _log.Clear();
        _status.ForeColor = Muted;
        _status.Text = _options.Uninstall ? "Removing..." : "Installing...";

        try
        {
            // Off the UI thread: sc.exe waits up to 30s for the service to start, and a frozen
            // window during that looks like a crash.
            await Task.Run(() =>
            {
                if (_options.Uninstall) Installer.Uninstall(_options, Log);
                else Installer.Install(_options, Log);
            });

            SetBusy(false);
            _action.Visible = false;   // Nothing left to do twice.
            _status.ForeColor = Success;
            _status.Text = _options.Uninstall ? "Uninstalled."
                : _options.StageOnly ? "Files staged - the service was not touched."
                : "Installed and running.";
            StartAutoClose();
        }
        catch (Exception e)
        {
            SetBusy(false);
            Log("");
            Log($"FAILED: {e.Message}");
            _status.ForeColor = Danger;
            _status.Text = "Failed - nothing else was changed.";
            _licence.Enabled = !_options.Uninstall;
            UpdateActionState();
            // Deliberately no auto-close: a failure has to stay on screen to be read.
        }
    }

    /// <summary>
    /// The one question uninstall asks. Customer files cannot be recovered, so it names the
    /// folder and how many are in it, and No is the default.
    /// </summary>
    private bool ConfirmUninstall()
    {
        var folder = _options.IncomingFolder;
        var files = Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length
            : 0;

        return MessageBox.Show(
            this,
            "Remove Stampezi from this PC?\n\n"
            + "This deletes the service, the notifier, its settings, logs and licence cache, and "
            + $"{(files == 1 ? "the 1 customer file" : $"all {files} customer files")} in {folder}.\n\n"
            + "This cannot be undone.",
            "Stampezi - Uninstall",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    private void SetBusy(bool busy)
    {
        _progress.Visible = busy;
        _action.Enabled = !busy && (_options.Uninstall || InstallerOptions.IsLicence(_licence.Text.Trim()));
        _licence.Enabled = !busy && !_options.Uninstall;
        // Closing halfway through would leave a half-registered service behind.
        _close.Enabled = !busy;
        _busy = busy;
    }

    /// <summary>
    /// The title bar X, blocked while work is in flight. Toggling ControlBox instead would
    /// recreate the window handle mid-install and make the window flash.
    /// </summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        else base.OnFormClosing(e);
    }

    // --------------------------------------------------------------------------- auto close

    private void StartAutoClose()
    {
        _secondsLeft = AutoCloseSeconds;
        _close.Text = $"Close ({_secondsLeft})";
        _autoClose.Start();
    }

    private void Tick()
    {
        if (--_secondsLeft <= 0)
        {
            _autoClose.Stop();
            Close();
            return;
        }

        _close.Text = $"Close ({_secondsLeft})";
    }

    /// <summary>Stops the countdown for good once someone shows they are still reading.</summary>
    private void CancelAutoClose()
    {
        if (!_autoClose.Enabled) return;

        _autoClose.Stop();
        _close.Text = "Close";
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        CancelAutoClose();
        base.OnMouseDown(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _autoClose.Dispose();
        base.Dispose(disposing);
    }
}
