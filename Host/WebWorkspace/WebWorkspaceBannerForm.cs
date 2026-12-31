using System.Drawing;
using System.Windows.Forms;

namespace RemoteAdminTool.Host.WebWorkspace;

/// <summary>
/// Always-visible control strip docked directly above the side-by-side Web Workspace browser window.
/// Shows the authenticated remote operator, current URL, an instant 'Pause Input' (View Only) toggle,
/// and a prominent 'Stop &amp; Close' button so the Host user always stays in full control.
///
/// KILL SWITCH: WebWorkspaceSwitches.ShowBanner = false makes this form permanently invisible.
/// The override of SetVisibleCore intercepts EVERY external Show()/visibility call, so no changes
/// are needed in whatever manager constructs and shows this banner.
/// </summary>
public sealed class WebWorkspaceBannerForm : Form
{
    private readonly Label _statusLabel;
    private readonly Button _pauseButton;
    private readonly Button _stopButton;
    private bool _allowProgrammaticHide;
    private bool _inputEnabled = true;

    public event EventHandler? StopRequested;
    public event EventHandler? ToggleInputRequested;

    public WebWorkspaceBannerForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        Text = "Remote Web Workspace Active";
        BackColor = Color.FromArgb(24, 38, 58);
        Padding = new Padding(12, 5, 12, 5);
        Height = 42;
        Width = 680;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(166, 227, 161),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            AutoEllipsis = true
        };

        _pauseButton = new Button
        {
            Text = "Pause Input",
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(249, 226, 175),
            ForeColor = Color.FromArgb(30, 30, 46),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Padding = new Padding(8, 2, 8, 2),
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 0, 0, 0)
        };
        _pauseButton.FlatAppearance.BorderSize = 0;
        _pauseButton.Click += (_, _) => ToggleInputRequested?.Invoke(this, EventArgs.Empty);

        _stopButton = new Button
        {
            Text = "Stop & Close",
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(243, 139, 168),
            ForeColor = Color.FromArgb(30, 30, 46),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Padding = new Padding(8, 2, 8, 2),
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 0, 0, 0)
        };
        _stopButton.FlatAppearance.BorderSize = 0;
        _stopButton.Click += (_, _) => StopRequested?.Invoke(this, EventArgs.Empty);

        layout.Controls.Add(_statusLabel, 0, 0);
        layout.Controls.Add(_pauseButton, 1, 0);
        layout.Controls.Add(_stopButton, 2, 0);
        Controls.Add(layout);

        PositionTopRight();
    }

    /// <summary>
    /// Central kill switch: when false, this form can never become visible on the Host
    /// desktop, regardless of which external code calls Show(), Visible = true, etc.
    /// Enforced in SetVisibleCore so it covers every visibility path WinForms has.
    /// </summary>
    private static bool GloballyEnabled => WebWorkspaceSwitches.ShowBanner;

    public void UpdateState(string? operatorDisplayName, string? currentUrl, bool inputEnabled)
    {
        if (!GloballyEnabled)
            return; // Banner disabled: swallow all state updates, never surface anything

        _inputEnabled = inputEnabled;
        var op = string.IsNullOrWhiteSpace(operatorDisplayName) ? "Authorized Admin" : operatorDisplayName;
        var url = string.IsNullOrWhiteSpace(currentUrl) ? "Loading..." : currentUrl;

        if (_inputEnabled)
        {
            BackColor = Color.FromArgb(24, 46, 42);
            _statusLabel.ForeColor = Color.FromArgb(166, 227, 161);
            _statusLabel.Text = $"● WEB WORKSPACE (LIVE) · {op} · {url}";
            _pauseButton.Text = "Pause Input";
            _pauseButton.BackColor = Color.FromArgb(249, 226, 175);
        }
        else
        {
            BackColor = Color.FromArgb(24, 38, 58);
            _statusLabel.ForeColor = Color.FromArgb(137, 180, 250);
            _statusLabel.Text = $"● WEB WORKSPACE (INPUT PAUSED) · {op} · {url}";
            _pauseButton.Text = "Resume Input";
            _pauseButton.BackColor = Color.FromArgb(166, 227, 161);
        }

        PositionTopRight();
    }

    public void HideForInactiveSession()
    {
        _allowProgrammaticHide = true;
        try { Hide(); }
        finally { _allowProgrammaticHide = false; }
    }

    private void PositionTopRight()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int targetWidth = Math.Clamp(area.Width / 2, 560, area.Width - 16);
        Width = targetWidth;
        Location = new Point(area.Right - Width - 4, area.Top + 4);
    }

    protected override void SetVisibleCore(bool value)
    {
        // Kill switch: block every external attempt to make the banner visible
        // (Show(), Visible = true, ShowForActiveSession, etc.) while ShowBanner = false.
        if (value && !GloballyEnabled)
            value = false;

        base.SetVisibleCore(value);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !_allowProgrammaticHide)
        {
            e.Cancel = true;
            StopRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        base.OnFormClosing(e);
    }
}
