using System.Drawing;
using System.Windows.Forms;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.RemoteDesktop;

/// <summary>
/// Sleek, lightweight, non-freezing top-center banner displayed on the Host desktop whenever
/// a Consent-Based Remote Desktop (VNC) session is active. Clearly shows the access mode,
/// operator name, share scope, and instant 'View Only' / 'Stop Remote Desktop' buttons.
/// </summary>
public sealed class RemoteDesktopBannerForm : Form
{
    private readonly Label _statusLabel;
    private readonly Button _viewOnlyButton;
    private readonly Button _stopButton;
    private bool _allowProgrammaticHide;

    public event EventHandler? StopRequested;
    public event EventHandler? DowngradeToViewOnlyRequested;

    public RemoteDesktopBannerForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        Text = "Remote Desktop Active";
        BackColor = Color.FromArgb(24, 38, 58);
        Padding = new Padding(12, 5, 12, 5);
        Height = 40;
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
            ForeColor = Color.FromArgb(205, 214, 244),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            AutoEllipsis = true
        };

        _viewOnlyButton = new Button
        {
            Text = "Switch to View Only",
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(137, 180, 250),
            ForeColor = Color.FromArgb(30, 30, 46),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Padding = new Padding(8, 2, 8, 2),
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 0, 0, 0),
            Visible = false
        };
        _viewOnlyButton.FlatAppearance.BorderSize = 0;
        _viewOnlyButton.Click += (_, _) => DowngradeToViewOnlyRequested?.Invoke(this, EventArgs.Empty);

        _stopButton = new Button
        {
            Text = "Stop Remote Desktop",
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
        layout.Controls.Add(_viewOnlyButton, 1, 0);
        layout.Controls.Add(_stopButton, 2, 0);
        Controls.Add(layout);

        PositionTopCenter();
    }

    public void UpdateSession(RemoteDesktopAccessMode mode, string? operatorDisplayName, string? sharedWindowTitle)
    {
        var op = string.IsNullOrWhiteSpace(operatorDisplayName) ? "Authorized Admin" : operatorDisplayName;
        var scope = string.IsNullOrWhiteSpace(sharedWindowTitle) ? "Full Screen" : sharedWindowTitle;

        if (mode == RemoteDesktopAccessMode.ViewAndControl)
        {
            BackColor = Color.FromArgb(60, 28, 38);
            _statusLabel.ForeColor = Color.FromArgb(249, 226, 175);
            _statusLabel.Text = $"● REMOTE DESKTOP — VIEW & CONTROL · {op} · {scope}";
            _viewOnlyButton.Visible = true;
        }
        else
        {
            BackColor = Color.FromArgb(24, 38, 58);
            _statusLabel.ForeColor = Color.FromArgb(137, 180, 250);
            _statusLabel.Text = $"● REMOTE DESKTOP — VIEW ONLY · {op} · {scope}";
            _viewOnlyButton.Visible = false;
        }

        PositionTopCenter();
    }

    public void HideForInactiveSession()
    {
        _allowProgrammaticHide = true;
        try { Hide(); }
        finally { _allowProgrammaticHide = false; }
    }

    private void PositionTopCenter()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + 4);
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
