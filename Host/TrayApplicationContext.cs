using System.Windows.Forms;

namespace RemoteAdminTool.Host;

/// <summary>
/// Keeps a visible tray icon at all times. This is a deliberate design choice, not
/// boilerplate: a remote-access tool should never run invisibly, even on a machine
/// you own. The icon/text changes when a viewer is actively connected.
/// </summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _stopCameraItem;
    public event EventHandler? StopCameraRequested;

    public TrayApplicationContext()
    {
        _notifyIcon = new NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Shield,
            Visible = true,
            Text = "Remote Admin Host: idle (no viewer connected)"
        };

        var menu = new ContextMenuStrip();
        _stopCameraItem = new ToolStripMenuItem("Stop camera streaming") { Enabled = false };
        _stopCameraItem.Click += (_, _) => StopCameraRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_stopCameraItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _notifyIcon.ContextMenuStrip = menu;
    }

    public void SetConnectedState(bool isConnected)
    {
        SetStatus(isConnected
            ? "VIEWER CONNECTED"
            : "idle (no viewer connected)");
    }

    public void SetCameraState(bool isStreaming)
    {
        _stopCameraItem.Enabled = isStreaming;
        SetStatus(isStreaming ? "CAMERA ACTIVE - remote viewer authorized" : "viewer connected");
    }

    public void SetStatus(string status)
    {
        var full = $"Remote Admin Host: {status}";
        // WinForms NotifyIcon.Text has a strict 63-character limit
        _notifyIcon.Text = full.Length > 63 ? full[..63] : full;
    }

    private void ExitApp()
    {
        _notifyIcon.Visible = false;
        System.Windows.Forms.Application.Exit();
    }
}
