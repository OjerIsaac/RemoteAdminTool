using System.Drawing;
using System.Windows.Forms;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.RemoteDesktop;

/// <summary>
/// Persistent, visible, top-most floating session banner shown on the Host desktop whenever
/// a Remote Desktop (VNC) session is active. Clearly displays the active access mode
/// (VIEW ONLY vs VIEW &amp; CONTROL), the operator name, and an accessible Stop button.
/// </summary>
public sealed class RemoteDesktopBannerForm : Form
{
    private readonly Label _statusLabel;
    private readonly Button _stopButton;
    public event EventHandler? StopRequested;

    public RemoteDesktopBannerForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = true;
        Text = "Remote Desktop Active";
        BackColor = Color.FromArgb(30, 30, 46);
        Padding = new Padding(12, 6, 12, 6);
        Height = 38;
        Width = 520;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(205, 214, 244),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            AutoEllipsis = true
        };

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
        layout.Controls.Add(_stopButton, 1, 0);
        Controls.Add(layout);

        PositionTopCenter();
    }

    public void UpdateSession(RemoteDesktopAccessMode mode, string? operatorDisplayName)
    {
        var op = string.IsNullOrWhiteSpace(operatorDisplayName) ? "Authorized Admin" : operatorDisplayName;
        if (mode == RemoteDesktopAccessMode.ViewAndControl)
        {
            BackColor = Color.FromArgb(60, 28, 38);
            _statusLabel.ForeColor = Color.FromArgb(249, 226, 175);
            _statusLabel.Text = $"● REMOTE DESKTOP ACTIVE — VIEW & CONTROL ({op})";
        }
        else
        {
            BackColor = Color.FromArgb(24, 38, 58);
            _statusLabel.ForeColor = Color.FromArgb(137, 180, 250);
            _statusLabel.Text = $"● REMOTE DESKTOP ACTIVE — VIEW ONLY ({op})";
        }

        PositionTopCenter();
    }

    private void PositionTopCenter()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + 4);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the banner via Alt+F4 immediately revokes the session rather than hiding the indicator.
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            StopRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        base.OnFormClosing(e);
    }
}
