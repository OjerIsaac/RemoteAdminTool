using System.Drawing;
using System.Windows.Forms;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.RemoteDesktop;

/// <summary>
/// Movable, minimizable Host Session Control Window displayed while a Remote Desktop (VNC)
/// session is active. Stays visible in the Windows taskbar so the Host user can minimize it
/// out of their way while working, downgrade control to VIEW ONLY in 1 click, or close the
/// window (X) / click 'Stop &amp; Revoke Access' to immediately terminate remote access.
/// </summary>
public sealed class RemoteDesktopBannerForm : Form
{
    private readonly Label _modeBadge;
    private readonly Label _operatorLabel;
    private readonly Label _scopeLabel;
    private readonly Label _timerLabel;
    private readonly Button _viewOnlyButton;
    private readonly Button _stopButton;
    private readonly System.Windows.Forms.Timer _elapsedTimer;
    private DateTime _sessionStartedUtc = DateTime.UtcNow;
    private bool _allowProgrammaticHide;

    public event EventHandler? StopRequested;
    public event EventHandler? DowngradeToViewOnlyRequested;

    public RemoteDesktopBannerForm()
    {
        Text = "Remote Desktop Session Active — Close to Revoke";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        StartPosition = FormStartPosition.Manual;
        MinimizeBox = true;
        MaximizeBox = false;
        ShowInTaskbar = true;
        TopMost = false;
        ClientSize = new Size(420, 176);
        BackColor = Color.FromArgb(30, 30, 46);
        ForeColor = Color.FromArgb(205, 214, 244);

        _modeBadge = new Label
        {
            Text = "● VIEW ONLY",
            AutoSize = false,
            Size = new Size(384, 28),
            Location = new Point(18, 14),
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            BackColor = Color.FromArgb(137, 180, 250),
            ForeColor = Color.FromArgb(30, 30, 46)
        };

        _operatorLabel = new Label
        {
            Text = "Operator: Authorized Admin",
            Location = new Point(18, 52),
            Size = new Size(270, 20),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(205, 214, 244),
            AutoEllipsis = true
        };

        _timerLabel = new Label
        {
            Text = "00:00:00",
            Location = new Point(296, 52),
            Size = new Size(106, 20),
            TextAlign = ContentAlignment.MiddleRight,
            Font = new Font("Consolas", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(166, 173, 200)
        };

        _scopeLabel = new Label
        {
            Text = "Sharing: Full Screen (Entire Desktop)",
            Location = new Point(18, 76),
            Size = new Size(384, 20),
            Font = new Font("Segoe UI", 9f),
            ForeColor = Color.FromArgb(166, 173, 200),
            AutoEllipsis = true
        };

        var hintLabel = new Label
        {
            Text = "You can minimize this window while working. Closing it (X) immediately revokes access.",
            Location = new Point(18, 100),
            Size = new Size(384, 20),
            Font = new Font("Segoe UI", 8f),
            ForeColor = Color.FromArgb(108, 112, 134),
            AutoEllipsis = true
        };

        _viewOnlyButton = new Button
        {
            Text = "Switch to View Only",
            Location = new Point(18, 130),
            Size = new Size(176, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(137, 180, 250),
            ForeColor = Color.FromArgb(30, 30, 46),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _viewOnlyButton.FlatAppearance.BorderSize = 0;
        _viewOnlyButton.Click += (_, _) => DowngradeToViewOnlyRequested?.Invoke(this, EventArgs.Empty);

        _stopButton = new Button
        {
            Text = "Stop & Revoke Access",
            Location = new Point(206, 130),
            Size = new Size(196, 32),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(243, 139, 168),
            ForeColor = Color.FromArgb(30, 30, 46),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _stopButton.FlatAppearance.BorderSize = 0;
        _stopButton.Click += (_, _) => StopRequested?.Invoke(this, EventArgs.Empty);

        Controls.Add(_modeBadge);
        Controls.Add(_operatorLabel);
        Controls.Add(_timerLabel);
        Controls.Add(_scopeLabel);
        Controls.Add(hintLabel);
        Controls.Add(_viewOnlyButton);
        Controls.Add(_stopButton);

        _elapsedTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _elapsedTimer.Tick += (_, _) => UpdateElapsedLabel();

        PositionBottomRight();
    }

    public void UpdateSession(RemoteDesktopAccessMode mode, string? operatorDisplayName, string? sharedWindowTitle, bool resetTimer)
    {
        var op = string.IsNullOrWhiteSpace(operatorDisplayName) ? "Authorized Admin" : operatorDisplayName;
        _operatorLabel.Text = $"Operator: {op}";
        _scopeLabel.Text = string.IsNullOrWhiteSpace(sharedWindowTitle)
            ? "Sharing: Full Screen (Entire Desktop)"
            : $"Sharing Window: {sharedWindowTitle}";

        if (mode == RemoteDesktopAccessMode.ViewAndControl)
        {
            _modeBadge.BackColor = Color.FromArgb(249, 226, 175);
            _modeBadge.ForeColor = Color.FromArgb(30, 30, 46);
            _modeBadge.Text = "● REMOTE DESKTOP ACTIVE — VIEW & CONTROL";
            _viewOnlyButton.Enabled = true;
            _viewOnlyButton.BackColor = Color.FromArgb(137, 180, 250);
        }
        else
        {
            _modeBadge.BackColor = Color.FromArgb(137, 180, 250);
            _modeBadge.ForeColor = Color.FromArgb(30, 30, 46);
            _modeBadge.Text = "● REMOTE DESKTOP ACTIVE — VIEW ONLY";
            _viewOnlyButton.Enabled = false;
            _viewOnlyButton.BackColor = Color.FromArgb(69, 71, 90);
        }

        if (resetTimer)
        {
            _sessionStartedUtc = DateTime.UtcNow;
            UpdateElapsedLabel();
        }
        if (!_elapsedTimer.Enabled) _elapsedTimer.Start();
    }

    public void HideForInactiveSession()
    {
        _allowProgrammaticHide = true;
        try
        {
            _elapsedTimer.Stop();
            Hide();
        }
        finally
        {
            _allowProgrammaticHide = false;
        }
    }

    private void UpdateElapsedLabel()
    {
        var elapsed = DateTime.UtcNow - _sessionStartedUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        _timerLabel.Text = elapsed.ToString(@"hh\:mm\:ss");
    }

    private void PositionBottomRight()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(
            Math.Max(area.Left + 12, area.Right - Width - 16),
            Math.Max(area.Top + 12, area.Bottom - Height - 16));
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing this session window (clicking X or Alt+F4) immediately revokes remote access.
        if (e.CloseReason == CloseReason.UserClosing && !_allowProgrammaticHide)
        {
            e.Cancel = true;
            StopRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _elapsedTimer.Stop();
            _elapsedTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
