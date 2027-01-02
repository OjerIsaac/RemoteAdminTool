using System.Windows.Forms;
using RemoteAdminTool.Host.RemoteDesktop;
using RemoteAdminTool.Host.WebWorkspace;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host;

/// <summary>
/// Keeps a visible tray icon at all times and provides a guaranteed WinForms STA UI-thread
/// marshaling handle so all dialogs and banners run on the live message pump (zero freezing).
/// </summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    private static Control? _globalUiMarshal;

    private readonly Control _uiMarshal;
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _stopRemoteDesktopItem;
    private readonly ToolStripMenuItem _stopTunnelsItem;
    private readonly ToolStripMenuItem _stopWebWorkspaceItem;
    private readonly ToolStripMenuItem _stopChildDesktopItem;
    private readonly ToolStripMenuItem _stopCameraItem;
    private RemoteDesktopBannerForm? _remoteDesktopBanner;
    private WebWorkspaceBannerForm? _webWorkspaceBanner;

    // ======================================================================
    // REMOTE DESKTOP BANNER SWITCH
    //   true  -> original top-center banner shown while a session is active.
    //   false -> no banner or window ever appears on the Host desktop.
    // Tray tooltip + "Stop Remote Desktop" tray menu item keep working either way.
    // static readonly (not const) so the compiler emits no CS0162 warnings.
    // ======================================================================
    private static readonly bool ShowRemoteDesktopBanner = false;

    public event EventHandler? StopCameraRequested;
    public event EventHandler? StopRemoteDesktopRequested;
    public event EventHandler? DowngradeRemoteDesktopToViewOnlyRequested;
    public event EventHandler? StopTunnelsRequested;
    public event EventHandler? StopWebWorkspaceRequested;
    public event EventHandler? ToggleWebWorkspaceInputRequested;
    public event EventHandler? StopChildDesktopRequested;

    public TrayApplicationContext()
    {
        // Force creation of a Win32 HWND on the main STA thread BEFORE Application.Run().
        // This guarantees Invoke/BeginInvoke always marshal onto the live WinForms message loop.
        _uiMarshal = new Control();
        _ = _uiMarshal.Handle;
        _globalUiMarshal = _uiMarshal;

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

        _stopTunnelsItem = new ToolStripMenuItem("Stop Active Tunnels") { Enabled = false };
        _stopTunnelsItem.Click += (_, _) => StopTunnelsRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_stopTunnelsItem);

        _stopWebWorkspaceItem = new ToolStripMenuItem("Stop Active Web Workspace") { Enabled = false };
        _stopWebWorkspaceItem.Click += (_, _) => StopWebWorkspaceRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_stopWebWorkspaceItem);

        _stopChildDesktopItem = new ToolStripMenuItem("Stop Active Child Desktop") { Enabled = false };
        _stopChildDesktopItem.Click += (_, _) => StopChildDesktopRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_stopChildDesktopItem);

        _stopCameraItem = new ToolStripMenuItem("Stop camera streaming") { Enabled = false };
        _stopCameraItem.Click += (_, _) => StopCameraRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_stopCameraItem);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _notifyIcon.ContextMenuStrip = menu;
    }

    /// <summary>
    /// Marshals a synchronous UI callback (such as a consent dialog) onto the live WinForms STA thread.
    /// </summary>
    public static T InvokeOnUiThread<T>(Func<T> func)
    {
        var marshal = _globalUiMarshal;
        if (marshal is not null && !marshal.IsDisposed && marshal.IsHandleCreated)
        {
            if (marshal.InvokeRequired)
                return (T)marshal.Invoke(func)!;
            return func();
        }
        return func();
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

    public void SetTunnelsState(int activeTunnelCount)
    {
        RunOnUi(() =>
        {
            _stopTunnelsItem.Enabled = activeTunnelCount > 0;
            _stopTunnelsItem.Text = activeTunnelCount > 0
                ? $"Stop Active Tunnels ({activeTunnelCount})"
                : "Stop Active Tunnels";
            if (activeTunnelCount > 0)
                SetStatus($"TUNNEL ACTIVE ({activeTunnelCount})");
            else
                SetStatus("viewer connected");
        });
    }

    public void SetWebWorkspaceState(bool isActive, string? operatorDisplayName, string? currentUrl, bool inputEnabled)
    {
        RunOnUi(() =>
        {
            _stopWebWorkspaceItem.Enabled = isActive;

            if (isActive)
            {
                if (_webWorkspaceBanner is null || _webWorkspaceBanner.IsDisposed)
                {
                    _webWorkspaceBanner = new WebWorkspaceBannerForm();
                    _webWorkspaceBanner.StopRequested += (_, _) =>
                        StopWebWorkspaceRequested?.Invoke(this, EventArgs.Empty);
                    _webWorkspaceBanner.ToggleInputRequested += (_, _) =>
                        ToggleWebWorkspaceInputRequested?.Invoke(this, EventArgs.Empty);
                }

                _webWorkspaceBanner.UpdateState(operatorDisplayName, currentUrl, inputEnabled);
                if (!_webWorkspaceBanner.Visible)
                    _webWorkspaceBanner.Show();

                SetStatus(inputEnabled ? "WEB WORKSPACE ACTIVE" : "WEB WORKSPACE (PAUSED)");
            }
            else
            {
                if (_webWorkspaceBanner is not null && !_webWorkspaceBanner.IsDisposed)
                    _webWorkspaceBanner.HideForInactiveSession();
                SetStatus("viewer connected");
            }
        });
    }

    public void SetChildDesktopState(bool isActive, int childWindowsSessionId, bool inputEnabled)
    {
        RunOnUi(() =>
        {
            _stopChildDesktopItem.Enabled = isActive;
            if (isActive)
                SetStatus(inputEnabled ? $"CHILD DESKTOP ACTIVE (#{childWindowsSessionId})" : $"CHILD DESKTOP PAUSED (#{childWindowsSessionId})");
            else
                SetStatus("viewer connected");
        });
    }

    public void SetRemoteDesktopState(RemoteDesktopAccessMode mode, string? operatorDisplayName, string? sharedWindowTitle = null)
    {
        RunOnUi(() =>
        {
            bool active = mode != RemoteDesktopAccessMode.None;
            _stopRemoteDesktopItem.Enabled = active;

            if (active)
            {
                if (ShowRemoteDesktopBanner)
                {
                    if (_remoteDesktopBanner is null || _remoteDesktopBanner.IsDisposed)
                    {
                        _remoteDesktopBanner = new RemoteDesktopBannerForm();
                        _remoteDesktopBanner.StopRequested += (_, _) =>
                            StopRemoteDesktopRequested?.Invoke(this, EventArgs.Empty);
                        _remoteDesktopBanner.DowngradeToViewOnlyRequested += (_, _) =>
                            DowngradeRemoteDesktopToViewOnlyRequested?.Invoke(this, EventArgs.Empty);
                    }

                    _remoteDesktopBanner.UpdateSession(mode, operatorDisplayName, sharedWindowTitle);
                    if (!_remoteDesktopBanner.Visible)
                        _remoteDesktopBanner.Show();
                }

                SetStatus(mode == RemoteDesktopAccessMode.ViewAndControl
                    ? "REMOTE DESKTOP (VIEW & CONTROL)"
                    : "REMOTE DESKTOP (VIEW ONLY)");
            }
            else
            {
                if (_remoteDesktopBanner is not null && !_remoteDesktopBanner.IsDisposed)
                {
                    _remoteDesktopBanner.HideForInactiveSession();
                }
                SetStatus("viewer connected");
            }
        });
    }

    public void SetStatus(string status)
    {
        RunOnUi(() =>
        {
            var full = $"Remote Admin Host: {status}";
            // WinForms NotifyIcon.Text has a strict 63-character limit
            _notifyIcon.Text = full.Length > 63 ? full[..63] : full;
        });
    }

    private void RunOnUi(Action action)
    {
        try
        {
            if (!_uiMarshal.IsDisposed && _uiMarshal.IsHandleCreated && _uiMarshal.InvokeRequired)
                _uiMarshal.BeginInvoke(action);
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
            if (_webWorkspaceBanner is not null && !_webWorkspaceBanner.IsDisposed)
            {
                _webWorkspaceBanner.Dispose();
                _webWorkspaceBanner = null;
            }
            if (!_uiMarshal.IsDisposed)
                _uiMarshal.Dispose();
            _globalUiMarshal = null;
        }
        catch { }
        _notifyIcon.Visible = false;
        System.Windows.Forms.Application.Exit();
    }
}
