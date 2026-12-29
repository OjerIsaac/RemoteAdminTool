using System.Windows.Forms;
using RemoteAdminTool.Host.RemoteDesktop;
using RemoteAdminTool.Shared;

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
    private readonly ToolStripMenuItem _stopRemoteDesktopItem;
    private readonly SynchronizationContext? _uiSyncContext;
    private RemoteDesktopBannerForm? _remoteDesktopBanner;

    public event EventHandler? StopCameraRequested;
    public event EventHandler? StopRemoteDesktopRequested;

    public TrayApplicationContext()
    {
        _uiSyncContext = SynchronizationContext.Current;

        _notifyIcon = new NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Shield,
            Visible = true,
            Text = "Remote Admin Host: idle (no viewer connected)"
        };

        var menu = new ContextMenuStrip();
        _stopRemoteDesktopItem = new ToolStripMenuItem("Stop Remote Desktop") { Enabled = false };
        _stopRemoteDesktopItem.Click += (_, _) => StopRemoteDesktopRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_stopRemoteDesktopItem);

        _stopCameraItem = new ToolStripMenuItem("Stop camera streaming") { Enabled = false };
        _stopCameraItem.Click += (_, _) => StopCameraRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_stopCameraItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _notifyIcon.ContextMenuStrip = menu;
    }

    public void SetConnectedState(bool isConnected)
    {
        RunOnUi(() =>
        {
            SetStatus(isConnected
                ? "VIEWER CONNECTED"
                : "idle (no viewer connected)");
        });
    }

    public void SetCameraState(bool isStreaming)
    {
        RunOnUi(() =>
        {
            _stopCameraItem.Enabled = isStreaming;
            SetStatus(isStreaming ? "CAMERA ACTIVE - remote viewer authorized" : "viewer connected");
        });
    }

    public void SetRemoteDesktopState(RemoteDesktopAccessMode mode, string? operatorDisplayName)
    {
        RunOnUi(() =>
        {
            bool active = mode != RemoteDesktopAccessMode.None;
            _stopRemoteDesktopItem.Enabled = active;

            if (active)
            {
                if (_remoteDesktopBanner is null || _remoteDesktopBanner.IsDisposed)
                {
                    _remoteDesktopBanner = new RemoteDesktopBannerForm();
                    _remoteDesktopBanner.StopRequested += (_, _) =>
                        StopRemoteDesktopRequested?.Invoke(this, EventArgs.Empty);
                }

                _remoteDesktopBanner.UpdateSession(mode, operatorDisplayName);
                if (!_remoteDesktopBanner.Visible)
                    _remoteDesktopBanner.Show();

                SetStatus(mode == RemoteDesktopAccessMode.ViewAndControl
                    ? "REMOTE DESKTOP (VIEW & CONTROL)"
                    : "REMOTE DESKTOP (VIEW ONLY)");
            }
            else
            {
                if (_remoteDesktopBanner is not null && !_remoteDesktopBanner.IsDisposed)
                {
                    _remoteDesktopBanner.Hide();
                }
                SetStatus("viewer connected");
            }
        });
    }

    public void SetStatus(string status)
    {
        var full = $"Remote Admin Host: {status}";
        // WinForms NotifyIcon.Text has a strict 63-character limit
        _notifyIcon.Text = full.Length > 63 ? full[..63] : full;
    }

    private void RunOnUi(Action action)
    {
        try
        {
            if (_uiSyncContext is not null && SynchronizationContext.Current != _uiSyncContext)
                _uiSyncContext.Post(_ => { try { action(); } catch { } }, null);
            else
                action();
        }
        catch { }
    }

    private void ExitApp()
    {
        try
        {
            if (_remoteDesktopBanner is not null && !_remoteDesktopBanner.IsDisposed)
            {
                _remoteDesktopBanner.Dispose();
                _remoteDesktopBanner = null;
            }
        }
        catch { }
        _notifyIcon.Visible = false;
        System.Windows.Forms.Application.Exit();
    }
}
