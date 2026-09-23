using System.Drawing;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Stampezi.Notifier;

/// <summary>
/// The alert a new customer file raises: a dimmed sheet over every monitor with a card in the
/// middle, staying in front of everything until someone opens the folder or closes it. A
/// corner toast slides into the action centre while the counter is busy with a customer, and
/// a plain top-most window still loses to whatever else claims to be top-most.
/// </summary>
internal static class FileAlert
{
    // Marshalling target living on the UI thread; every Show goes through it.
    private static Control? _marshal;
    private static FileAlertForm? _open;

    /// <summary>
    /// Starts the one UI thread the notifier owns. WinForms needs an STA thread with a message
    /// pump, and the pipe loop must never be the thread that blocks on a window.
    /// </summary>
    public static void Start()
    {
        using var ready = new ManualResetEventSlim();

        var thread = new Thread(() =>
        {
            _marshal = new Control();
            _ = _marshal.Handle;   // Forces the handle so BeginInvoke works before anything is shown.
            ready.Set();
            Application.Run();     // Pump with no main form; the alert comes and goes.
        })
        {
            IsBackground = true,   // Never keeps the process alive on its own.
            Name = "Stampezi alerts",
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
    }

    /// <summary>
    /// Called from the pipe loop. A second file while the alert is still up joins the list
    /// rather than stacking another sheet on top.
    /// </summary>
    public static void Show(string fileName, string incomingFolder)
    {
        if (_marshal is not { IsDisposed: false }) return;

        _marshal.BeginInvoke(() =>
        {
            if (_open is { IsDisposed: false })
            {
                _open.Add(fileName);
                _open.Reassert();
                return;
            }

            _open = new FileAlertForm(fileName, incomingFolder);
            _open.FormClosed += (_, _) => _open = null;
            _open.ShowBlocking();
        });
    }

    private static FileAlertForm? _licence;

    /// <summary>
    /// The licence alert: the same sheet and card as a new file, kept apart from it so a file
    /// arriving never overwrites the licence message. One still open in the same colour is
    /// updated and brought back to the front rather than stacked; a change of colour replaces it.
    /// </summary>
    public static void ShowLicence(string heading, string detail, AlertColours colours)
    {
        if (_marshal is not { IsDisposed: false }) return;

        _marshal.BeginInvoke(() =>
        {
            if (_licence is { IsDisposed: false } open)
            {
                if (open.Colours == colours)
                {
                    open.SetMessage(heading, detail);
                    open.Reassert();
                    return;
                }

                open.Close();
            }

            var form = new FileAlertForm(heading, detail, colours);
            // Only clears the field if it still points here: the replaced form closes after
            // its successor is already stored.
            form.FormClosed += (_, _) => { if (_licence == form) _licence = null; };
            _licence = form;
            form.ShowBlocking();
        });
    }
}

/// <summary>
/// The card's colours. White card throughout; the accent is the top band, the heading and the
/// main button. Light is pale enough that its heading and button text must be dark.
/// </summary>
internal sealed record AlertColours(Color Accent, Color Hover, Color Heading, Color ButtonText)
{
    public static readonly AlertColours Blue = new(
        Color.FromArgb(15, 108, 189), Color.FromArgb(11, 90, 158), Color.FromArgb(15, 108, 189), Color.White);

    public static readonly AlertColours Light = new(
        Color.FromArgb(247, 214, 110), Color.FromArgb(240, 199, 72), Color.FromArgb(138, 104, 0), Color.FromArgb(32, 32, 32));

    public static readonly AlertColours Amber = new(
        Color.FromArgb(230, 126, 0), Color.FromArgb(196, 107, 0), Color.FromArgb(196, 107, 0), Color.White);

    public static readonly AlertColours Red = new(
        Color.FromArgb(196, 43, 28), Color.FromArgb(164, 36, 23), Color.FromArgb(196, 43, 28), Color.White);
}

/// <summary>
/// The dimmed sheet. Covers every monitor, swallows the clicks aimed at whatever is behind it,
/// and owns the card so the card can never end up underneath.
/// </summary>
internal sealed class AlertOverlay : Form
{
    /// <summary>Dark enough to say "deal with this", light enough to see what is behind.</summary>
    private const byte Alpha = 140;   // Out of 255.

    public AlertOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        // The whole virtual desktop, so a second monitor is covered too.
        Bounds = SystemInformation.VirtualScreen;
        BackColor = Color.Black;
        ShowInTaskbar = false;
        TopMost = true;
    }

    /// <summary>Never steals the activation from the card it owns.</summary>
    protected override bool ShowWithoutActivation => true;

    /// <summary>
    /// Layered and non-activating from the moment the window is created. Form.Opacity would do
    /// the same thing, but only by flipping AllowTransparency, which recreates the handle and
    /// loses the top-most style with it - the overlay then ends up under the next window that
    /// opens. WS_EX_TOOLWINDOW keeps a full-screen sheet out of Alt-Tab.
    /// </summary>
    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExLayered | WsExNoActivate | WsExToolWindow;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetLayeredWindowAttributes(Handle, 0, Alpha, LwaAlpha);
    }

    /// <summary>
    /// Fills the sheet by hand. A layered window composites whatever it painted, and a window
    /// that never painted composites nothing - which looks exactly like no overlay at all.
    /// </summary>
    protected override void OnPaintBackground(PaintEventArgs e) =>
        e.Graphics.FillRectangle(Brushes.Black, e.ClipRectangle);

    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int LwaAlpha = 0x2;

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, int flags);
}

internal sealed class FileAlertForm : Form
{
    private static readonly Color Line = Color.FromArgb(225, 225, 225);

    public AlertColours Colours { get; }
    // Null for a licence alert: there is no folder to open, just the one button to close it.
    private readonly string? _incomingFolder;
    private readonly List<string> _files = [];
    private readonly Label _heading = new();
    private readonly Label _detail = new();
    private readonly AlertOverlay _overlay = new();

    // Other applications do claim top-most; re-taking it on a slow timer costs nothing and
    // means the alert cannot be buried by something that appears after it.
    private readonly System.Windows.Forms.Timer _stayOnTop = new() { Interval = 2000 };

    public FileAlertForm(string fileName, string incomingFolder) : this(AlertColours.Blue, incomingFolder)
    {
        _files.Add(fileName);
        Render();
    }

    public FileAlertForm(string heading, string detail, AlertColours colours)
        : this(colours, incomingFolder: null)
    {
        SetMessage(heading, detail);
    }

    private FileAlertForm(AlertColours colours, string? incomingFolder)
    {
        Colours = colours;
        _incomingFolder = incomingFolder;

        Text = "Stampezi";
        ClientSize = new Size(460, 232);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = true;
        BackColor = Color.White;
        Font = new Font("Segoe UI", 9F);

        BuildContent();

        _stayOnTop.Tick += (_, _) => KeepInFront();
    }

    private void BuildContent()
    {
        var band = new Panel
        {
            Location = new Point(0, 0),
            Size = new Size(ClientSize.Width, 4),
            BackColor = Colours.Accent,
        };

        _heading.Location = new Point(28, 34);
        _heading.Size = new Size(404, 34);
        _heading.Font = new Font("Segoe UI Semibold", 15F);
        _heading.ForeColor = Colours.Heading;

        _detail.Location = new Point(28, 74);
        _detail.Size = new Size(404, 78);
        _detail.ForeColor = Color.FromArgb(32, 32, 32);
        _detail.Font = new Font("Segoe UI", 10F);
        // Long or numerous file names must not push the buttons off the card.
        _detail.AutoEllipsis = true;

        var rule = new Panel
        {
            Location = new Point(0, 170),
            Size = new Size(ClientSize.Width, 1),
            BackColor = Line,
        };

        Controls.AddRange([band, _heading, _detail, rule]);

        if (_incomingFolder is null)
        {
            var ok = Button("OK", primary: true, new Point(332, 184));
            ok.Click += (_, _) => Close();
            Controls.Add(ok);
            AcceptButton = ok;
            CancelButton = ok;   // Esc dismisses it.
            return;
        }

        var open = Button("Open folder", primary: true, new Point(212, 184));
        open.Click += (_, _) => OpenFolder();

        var close = Button("Close", primary: false, new Point(332, 184));
        close.Click += (_, _) => Close();

        Controls.AddRange([open, close]);
        AcceptButton = open;
        CancelButton = close;   // Esc dismisses it.
    }

    private Button Button(string text, bool primary, Point location)
    {
        var button = new Button
        {
            Text = text,
            Location = location,
            Size = new Size(112, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Colours.Accent : Color.White,
            ForeColor = primary ? Colours.ButtonText : Color.FromArgb(32, 32, 32),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
        };

        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Line;
        if (primary) button.FlatAppearance.MouseOverBackColor = Colours.Hover;
        return button;
    }

    /// <summary>Raises the sheet, then the card on top of it, then takes the foreground.</summary>
    public void ShowBlocking()
    {
        _overlay.Show();
        _overlay.Refresh();   // Paint now, not whenever the queue gets round to it.
        Owner = _overlay;   // An owned window can never fall behind its owner.
        Show();
        _stayOnTop.Start();
        Reassert();
    }

    /// <summary>A file that lands while the alert is still open joins this one.</summary>
    public void Add(string fileName)
    {
        _files.Add(fileName);
        Render();
    }

    public void SetMessage(string heading, string detail)
    {
        _heading.Text = heading;
        _detail.Text = detail;
    }

    private void Render()
    {
        _heading.Text = _files.Count == 1 ? "New file received" : $"{_files.Count} new files received";

        // Newest first, and only the last few: the folder itself is the full list.
        var shown = _files.AsEnumerable().Reverse().Take(3).ToArray();
        var more = _files.Count - shown.Length;

        _detail.Text = string.Join(Environment.NewLine, shown)
                       + (more > 0 ? $"{Environment.NewLine}and {more} more" : "");
    }

    /// <summary>
    /// Puts the alert in front and gives it the keyboard, even though the notifier is not the
    /// foreground application. Windows refuses a plain SetForegroundWindow from a background
    /// process, so drop the foreground lock timeout and borrow the foreground thread's input
    /// state for the moment it takes.
    /// </summary>
    public void Reassert()
    {
        SystemSounds.Exclamation.Play();

        KeepInFront();
        BringToFront();
        Activate();

        var foreground = GetForegroundWindow();
        if (foreground == Handle) return;

        // Zero, act, restore: with a non-zero lock timeout Windows only flashes the taskbar
        // button instead of handing the foreground over.
        SystemParametersInfo(SpiGetForegroundLockTimeout, 0, out var previous, 0);
        SystemParametersInfo(SpiSetForegroundLockTimeout, 0, IntPtr.Zero, SpifSendChange);

        var theirs = GetWindowThreadProcessId(foreground, out _);
        var ours = GetCurrentThreadId();
        var attached = theirs != ours && AttachThreadInput(ours, theirs, true);

        try
        {
            SetForegroundWindow(Handle);
            Focus();
        }
        finally
        {
            if (attached) AttachThreadInput(ours, theirs, false);
            SystemParametersInfo(SpiSetForegroundLockTimeout, 0, previous, SpifSendChange);
        }
    }

    /// <summary>Re-takes the top of the z-order for the sheet and then the card above it.</summary>
    private void KeepInFront()
    {
        if (IsDisposed) return;

        if (!_overlay.IsDisposed)
            SetWindowPos(_overlay.Handle, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);

        SetWindowPos(Handle, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private void OpenFolder()
    {
        if (_incomingFolder is null) return;

        try
        {
            Directory.CreateDirectory(_incomingFolder);
            // explorer.exe, not ShellExecute on the path: same result, no shell surprises if
            // the folder name looks like something else.
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{_incomingFolder}\""));
        }
        catch (Exception e)
        {
            Program.Log($"could not open folder: {e.Message}");
        }

        Close();
    }

    /// <summary>The sheet exists only for this card; it goes when the card does.</summary>
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _stayOnTop.Stop();
        _stayOnTop.Dispose();
        Owner = null;
        if (!_overlay.IsDisposed) _overlay.Close();
        _overlay.Dispose();
        base.OnFormClosed(e);
    }

    private const int SpiGetForegroundLockTimeout = 0x2000;
    private const int SpiSetForegroundLockTimeout = 0x2001;
    private const int SpifSendChange = 0x02;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool join);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(
        IntPtr window, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(
        int action, int param, out IntPtr result, int flags);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(
        int action, int param, IntPtr value, int flags);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
