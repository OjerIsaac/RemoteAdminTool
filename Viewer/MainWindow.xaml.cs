using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Viewer;

public partial class MainWindow : Window
{
    private ViewerClient? _client;
    private string? _activeSessionMachineId;
    private int _remoteWidth;
    private int _remoteHeight;
    private byte[]? _lastCameraSnapshot;
    private DateTime _cameraFpsWindowUtc = DateTime.UtcNow;
    private int _cameraFramesInWindow;
    private bool _cameraUiUpdating;

    // Consent-Based Remote Desktop (VNC) UI state
    private readonly RemoteAdminTool.Viewer.RemoteDesktop.RemoteDesktopFrameCompositor _rdCompositor = new();
    private string? _rdSessionId;
    private RemoteDesktopAccessMode _rdActiveMode = RemoteDesktopAccessMode.None;
    private int _rdDesktopWidth;
    private int _rdDesktopHeight;
    private DateTime _rdLastMouseMoveUtc = DateTime.MinValue;
    private DateTime _rdFpsWindowUtc = DateTime.UtcNow;
    private int _rdFramesInWindow;
    private int _rdDirtyFramesInWindow;
    private bool _suppressRdMonitorSelection;

    // Consented TCP Tunnels state
    private readonly RemoteAdminTool.Viewer.Tunnels.ViewerTunnelService _tunnelService = new();
    public ObservableCollection<TunnelItemViewModel> ActiveTunnels { get; } = new();

    // Consented Side-by-Side Web Workspace state
    private string? _webWsId;
    private bool _webWsActive;
    private bool _webWsInputEnabled = true;
    private int _webWsViewportWidth = 960;
    private int _webWsViewportHeight = 680;
    private DateTime _webWsLastMouseMoveUtc = DateTime.MinValue;
    private DateTime _webWsFpsWindowUtc = DateTime.UtcNow;
    private int _webWsFramesInWindow;

    // Consented Side-by-Side Child Desktop (Windows Child Session) state
    private string? _childDesktopSessionId;
    private bool _childDesktopActive;
    private bool _childDesktopInputEnabled = true;
    private int _childDesktopWidth = 1024;
    private int _childDesktopHeight = 720;
    private int _childDesktopWindowsSessionId;
    private DateTime _childDesktopLastMouseMoveUtc = DateTime.MinValue;
    private DateTime _childDesktopFpsWindowUtc = DateTime.UtcNow;
    private int _childDesktopFramesInWindow;
    private sealed record CameraFormatOption(CameraFormatData Format)
    {
        public string Label => $"{Format.Width} × {Format.Height} @ {Format.Fps} FPS ({Format.SubType})";
        public override string ToString() => Label;
    }

    // Auto-reconnect
    private string? _savedRelayUrl;
    private string? _savedAdminToken;
    private string? _savedLicenseKey;
    private bool _autoReconnecting;

    // Terminal history
    private readonly List<string> _consoleHistory = new();
    private int _historyIndex = -1;

    // File manager
    private string _currentRemotePath = "\\";

    // View-model collections (full backing lists + paged observable views)
    private readonly List<NodeViewModel> Nodes = new();
    private readonly List<TenantViewModel> Tenants = new();
    public ObservableCollection<NodeViewModel> PagedNodes { get; } = new();
    public ObservableCollection<TenantViewModel> PagedTenants { get; } = new();
    public ObservableCollection<RemoteFileEntry> RemoteFiles { get; } = new();
    private MonitorViewModel _monitorViewModel = new();

    // Pagination & filtering state
    private int _nodePageIndex = 1;
    private int _nodePageSize = 10;     // 0 = All
    private int _tenantPageIndex = 1;
    private int _tenantPageSize = 10;   // 0 = All
    private string _nodeFilterMode = "ALL"; // ALL | SUPERADMIN_ONLY | LOCALLY_HIDDEN | TENANT
    private string? _nodeFilterTenantId;
    private bool _suppressNodeFilterCombo;
    private bool _ignoreNextNodeSelection;
    private readonly HashSet<string> _locallyHiddenMachineIds = new(StringComparer.OrdinalIgnoreCase);

    private sealed record NodeFilterOption(string Mode, string? TenantId, string Label)
    {
        public override string ToString() => Label;
    }

    public MainWindow()
    {
        InitializeComponent();
        LoadLocalHiddenNodes();
        NodeList.ItemsSource    = PagedNodes;
        TenantList.ItemsSource  = PagedTenants;
        RemoteFileList.ItemsSource = RemoteFiles;
        ActiveTunnelsList.ItemsSource = ActiveTunnels;
        MonitorPanel.DataContext = _monitorViewModel;

        _tunnelService.TunnelErrorOccurred += OnTunnelErrorOccurred;
        _tunnelService.TunnelStatsUpdated  += OnTunnelStatsUpdated;

        RelayUrlBox.Text = ViewerConstants.RelayUrl;
    }

    private void ClearListsAndFilters()
    {
        Nodes.Clear();
        Tenants.Clear();
        PagedNodes.Clear();
        PagedTenants.Clear();
        _nodePageIndex = 1;
        _tenantPageIndex = 1;
        _nodeFilterMode = "ALL";
        _nodeFilterTenantId = null;
        if (SuperAdminNodeFilters is not null)
            SuperAdminNodeFilters.Visibility = Visibility.Collapsed;
        if (SubAdminSeatQuotaBanner is not null)
            SubAdminSeatQuotaBanner.Visibility = Visibility.Collapsed;
        if (UnhideAllNodesBtn is not null)
            UnhideAllNodesBtn.Visibility = Visibility.Collapsed;
        RefreshNodesView();
        RefreshTenantsView();
    }

    // ---- Connection ----

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
            _client = null;
            ClearListsAndFilters();
            ConnectButton.Content = "Connect to Relay";
            StatusText.Text = "Disconnected";
            SetStatusColor("#f38ba8");
            TabTenantsButton.Visibility = Visibility.Collapsed;
            return;
        }

        await ConnectInternalAsync(RelayUrlBox.Text, AdminTokenBox.Password, LicenseKeyBox.Text.Trim());
    }

    private async Task ConnectInternalAsync(string relayUrl, string adminToken, string licenseKey)
    {
        _savedRelayUrl   = relayUrl;
        _savedAdminToken = adminToken;
        _savedLicenseKey = licenseKey;

        _client = new ViewerClient();
        _client.HostListReceived    += OnHostListReceived;
        _client.HostCameOnline      += OnHostCameOnline;
        _client.HostWentOffline     += OnHostWentOffline;
        _client.SessionStarted      += OnSessionStarted;
        _client.FrameReceived       += OnFrameReceived;
        _client.MonitorListReceived += OnMonitorListReceived;
        _client.Disconnected        += OnDisconnected;
        _client.TenantListReceived  += OnTenantListReceived;
        _client.TenantCreated       += OnTenantCreated;
        _client.TenantSeatQuotaReceived += OnTenantSeatQuotaReceived;
        _client.ShellOutputReceived += OnShellOutputReceived;
        _client.ShellStarted        += OnShellStarted;
        _client.ShellEnded          += OnShellEnded;
        _client.SystemStatsReceived += OnSystemStatsReceived;
        _client.SystemInventoryReceived += OnSystemInventoryReceived;
        _client.DeviceInfoReceived  += OnDeviceInfoReceived;
        _client.DirectoryListReceived += OnDirectoryListReceived;
        _client.CameraListReceived += OnCameraListReceived;
        _client.CameraFrameReceived += OnCameraFrameReceived;
        _client.CameraSnapshotReceived += OnCameraSnapshotReceived;
        _client.CameraStatusReceived += OnCameraStatusReceived;
        _client.RemoteDesktopApprovalReceived += OnRemoteDesktopApprovalReceived;
        _client.RemoteDesktopDenialReceived += OnRemoteDesktopDenialReceived;
        _client.RemoteDesktopStopReceived += OnRemoteDesktopStopReceived;
        _client.RemoteDesktopFrameReceived += OnRemoteDesktopFrameReceived;
        _client.RemoteDesktopStatusReceived += OnRemoteDesktopStatusReceived;
        _client.TunnelApprovalReceived += OnTunnelApprovalReceived;
        _client.TunnelDenialReceived += OnTunnelDenialReceived;
        _client.TunnelStopReceived += OnTunnelStopReceived;
        _client.TunnelConnAckReceived += OnTunnelConnAckReceived;
        _client.TunnelConnDataReceived += OnTunnelConnDataReceived;
        _client.TunnelConnCloseReceived += OnTunnelConnCloseReceived;
        _client.WebWorkspaceApprovalReceived += OnWebWorkspaceApprovalReceived;
        _client.WebWorkspaceDenialReceived += OnWebWorkspaceDenialReceived;
        _client.WebWorkspaceStopReceived += OnWebWorkspaceStopReceived;
        _client.WebWorkspaceFrameReceived += OnWebWorkspaceFrameReceived;
        _client.WebWorkspaceStatusReceived += OnWebWorkspaceStatusReceived;
        _client.ChildDesktopApprovalReceived += OnChildDesktopApprovalReceived;
        _client.ChildDesktopDenialReceived += OnChildDesktopDenialReceived;
        _client.ChildDesktopStopReceived += OnChildDesktopStopReceived;
        _client.ChildDesktopFrameReceived += OnChildDesktopFrameReceived;
        _client.ChildDesktopStatusReceived += OnChildDesktopStatusReceived;

        _tunnelService.ConfigureTransport(
            sendOpen: msg => _client is not null ? _client.SendTunnelConnOpenAsync(msg) : Task.CompletedTask,
            sendData: data => _client is not null ? _client.SendTunnelConnDataAsync(data) : Task.CompletedTask,
            sendClose: msg => _client is not null ? _client.SendTunnelConnCloseAsync(msg) : Task.CompletedTask);

        try
        {
            StatusText.Text = "Connecting...";
            SetStatusColor("#f9e2af");

            var (accepted, reason, isSuperAdmin) = await _client.ConnectAsync(relayUrl, adminToken, licenseKey);

            if (!accepted)
            {
                _autoReconnecting = false;
                LoginForm.Visibility   = Visibility.Visible;
                LoggedInBar.Visibility = Visibility.Collapsed;
                ClearListsAndFilters();
                TabTenantsButton.Visibility = Visibility.Collapsed;
                StatusText.Text = $"Rejected: {reason}";
                SetStatusColor("#f38ba8");
                await _client.DisposeAsync();
                _client = null;
                return;
            }

            StatusText.Text = isSuperAdmin ? "Connected (Super Admin)" : "Connected (Sub-Admin)";
            SetStatusColor("#a6e3a1");
            ConnectButton.Content = "Connect to Relay";

            LoginForm.Visibility  = Visibility.Collapsed;
            LoggedInBar.Visibility = Visibility.Visible;
            LoggedInLabel.Text = isSuperAdmin ? "Super Admin" : "Sub-Admin";
            LoggedInRole.Text  = isSuperAdmin ? "Full access" : "Tenant access";
            _autoReconnecting  = false;

            if (isSuperAdmin)
            {
                TabTenantsButton.Visibility = Visibility.Visible;
                SuperAdminNodeFilters.Visibility = Visibility.Visible;
                RebuildNodeTenantFilterOptions();
                await _client.RequestTenantListAsync();
            }
            else
            {
                TabTenantsButton.Visibility = Visibility.Collapsed;
                SuperAdminNodeFilters.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Failed: {ex.Message}";
            SetStatusColor("#f38ba8");
            if (_client is not null) await _client.DisposeAsync();
            _client = null;
        }
    }

    private void SetStatusColor(string hex)
    {
        StatusText.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(hex));
    }

    // ---- Auto-reconnect ----

    private void OnDisconnected(object? sender, string reason)
    {
        Dispatcher.Invoke(async () =>
        {
            EndSessionUI();

            if (!string.IsNullOrEmpty(_savedAdminToken) && !_autoReconnecting)
            {
                _autoReconnecting = true;
                StatusText.Text = "Reconnecting...";
                SetStatusColor("#f9e2af");

                await Task.Delay(4000); // brief wait before retry

                int attempts = 0;
                while (_autoReconnecting && attempts < 20)
                {
                    attempts++;
                    try
                    {
                        StatusText.Text = $"Reconnecting... ({attempts})";
                        await ConnectInternalAsync(_savedRelayUrl!, _savedAdminToken!, _savedLicenseKey ?? "");
                        if (_client is not null || !_autoReconnecting) return; // success or explicitly rejected (e.g. suspended)
                    }
                    catch { }
                    await Task.Delay(5000);
                }

                // Give up after 20 attempts
                _autoReconnecting = false;
                LoginForm.Visibility   = Visibility.Visible;
                LoggedInBar.Visibility = Visibility.Collapsed;
                StatusText.Text = $"Disconnected: {reason}";
                SetStatusColor("#f38ba8");
                ClearListsAndFilters();
                TabTenantsButton.Visibility = Visibility.Collapsed;
                _client = null;
            }
            else
            {
                LoginForm.Visibility   = Visibility.Visible;
                LoggedInBar.Visibility = Visibility.Collapsed;
                StatusText.Text = $"Disconnected: {reason}";
                SetStatusColor("#f38ba8");
                ClearListsAndFilters();
                TabTenantsButton.Visibility = Visibility.Collapsed;
                _client = null;
            }
        });
    }

    // ---- Sidebar tab switching ----

    private void TabNodesButton_Click(object sender, RoutedEventArgs e)
    {
        NodePanel.Visibility   = Visibility.Visible;
        TenantPanel.Visibility = Visibility.Collapsed;
        TabNodesButton.BorderBrush  = ColorBrush("#a6e3a1");
        TabNodesButton.Foreground   = ColorBrush("#a6e3a1");
        TabTenantsButton.BorderBrush = Brushes.Transparent;
        TabTenantsButton.Foreground  = ColorBrush("#6c7086");
    }

    private async void TabTenantsButton_Click(object sender, RoutedEventArgs e)
    {
        NodePanel.Visibility   = Visibility.Collapsed;
        TenantPanel.Visibility = Visibility.Visible;
        TabTenantsButton.BorderBrush = ColorBrush("#cba6f7");
        TabTenantsButton.Foreground  = ColorBrush("#cba6f7");
        TabNodesButton.BorderBrush   = Brushes.Transparent;
        TabNodesButton.Foreground    = ColorBrush("#6c7086");
        if (_client is not null) await _client.RequestTenantListAsync();
    }

    private static SolidColorBrush ColorBrush(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));

    // ---- Host list events ----

    private string ResolveTenantDisplayName(string tenantId, string? serverTenantName)
    {
        if (!string.IsNullOrWhiteSpace(serverTenantName) &&
            !string.Equals(serverTenantName, tenantId, StringComparison.OrdinalIgnoreCase))
            return serverTenantName;

        var match = Tenants.FirstOrDefault(t => string.Equals(t.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));
        return match is not null && !string.IsNullOrWhiteSpace(match.DisplayName)
            ? match.DisplayName
            : (serverTenantName ?? "");
    }

    private void OnHostListReceived(object? sender, HostInfoMessage[] hosts)
    {
        Dispatcher.Invoke(() =>
        {
            var isSuperAdmin = _client?.IsSuperAdmin == true;
            var prevStates = Nodes.ToDictionary(
                n => n.MachineId,
                n => (n.IsConnected, n.WasSessionDisconnected));

            Nodes.Clear();
            foreach (var host in hosts)
            {
                var resolvedName = isSuperAdmin ? ResolveTenantDisplayName(host.TenantId, host.TenantName) : host.TenantName;
                var enriched = string.Equals(resolvedName, host.TenantName, StringComparison.Ordinal)
                    ? host
                    : host with { TenantName = resolvedName };
                var vm = new NodeViewModel(enriched, isSuperAdmin, _locallyHiddenMachineIds.Contains(host.MachineId));
                if (prevStates.TryGetValue(host.MachineId, out var prev))
                {
                    vm.IsConnected            = host.IsOnline && prev.IsConnected;
                    vm.WasSessionDisconnected = host.IsOnline && prev.WasSessionDisconnected;
                }
                Nodes.Add(vm);
            }

            if (isSuperAdmin) RebuildNodeTenantFilterOptions();
            RefreshNodesView();
        });
    }

    private void OnHostCameOnline(object? sender, HostOnlineMessage msg)
    {
        Dispatcher.Invoke(() =>
        {
            var isSuperAdmin = _client?.IsSuperAdmin == true;
            var resolvedName = isSuperAdmin ? ResolveTenantDisplayName(msg.TenantId, msg.TenantName) : msg.TenantName;
            var existing = Nodes.FirstOrDefault(n => n.MachineId == msg.MachineId);
            if (existing is not null)
            {
                existing.IsOnline = true;
                existing.LastSeen = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(resolvedName))
                    existing.TenantName = resolvedName;
                existing.HiddenFromSubAdmin = msg.HiddenFromSubAdmin;
                existing.PendingSeatUpgrade = msg.PendingSeatUpgrade;
            }
            else
            {
                Nodes.Insert(0, new NodeViewModel(
                    new HostInfoMessage(msg.MachineId, msg.MachineName, "", true, DateTime.UtcNow,
                        msg.TenantId, resolvedName, msg.HiddenFromSubAdmin, msg.PendingSeatUpgrade),
                    isSuperAdmin,
                    _locallyHiddenMachineIds.Contains(msg.MachineId)));
            }

            if (isSuperAdmin) RebuildNodeTenantFilterOptions();
            RefreshNodesView();
        });
    }

    private void OnHostWentOffline(object? sender, HostOfflineMessage msg)
    {
        Dispatcher.Invoke(() =>
        {
            var existing = Nodes.FirstOrDefault(n => n.MachineId == msg.MachineId);
            if (existing is not null)
            {
                existing.IsConnected            = false;
                existing.WasSessionDisconnected = false;
                existing.IsOnline               = false;
                existing.LastSeen               = DateTime.UtcNow;
            }
            if (_activeSessionMachineId == msg.MachineId) EndSessionUI();
            if (_pendingConnectMachineId == msg.MachineId)
            {
                CancelPendingConnect();
                var display = existing?.MachineName ?? msg.MachineName;
                MessageBox.Show(
                    $"'{display}' is offline or disconnected before the session could start.",
                    "Host Offline",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            RefreshNodesView();
        });
    }

    // ---- Tenant events ----

    private void OnTenantListReceived(object? sender, TenantInfoMessage[] tenants)
    {
        Dispatcher.Invoke(() =>
        {
            Tenants.Clear();
            foreach (var t in tenants) Tenants.Add(new TenantViewModel(t));

            // Backfill human-readable Sub-Admin names on all loaded nodes
            var nameMap = Tenants.ToDictionary(t => t.TenantId, t => t.DisplayName, StringComparer.OrdinalIgnoreCase);
            foreach (var n in Nodes)
            {
                if (nameMap.TryGetValue(n.TenantId, out var displayName) && !string.IsNullOrWhiteSpace(displayName))
                    n.TenantName = displayName;
            }

            RebuildNodeTenantFilterOptions();
            RefreshNodesView();
            RefreshTenantsView();
        });
    }

    private void OnTenantSeatQuotaReceived(object? sender, TenantSeatQuotaMessage quota)
    {
        Dispatcher.Invoke(() =>
        {
            if (_client?.IsSuperAdmin == true || SubAdminSeatQuotaBanner is null)
                return;

            SubAdminSeatQuotaBanner.Visibility = Visibility.Visible;

            if (quota.MaxHosts <= 0)
            {
                SubAdminSeatQuotaBanner.Background  = ColorBrush("#1e293b");
                SubAdminSeatQuotaBanner.BorderBrush = ColorBrush("#313244");
                SubAdminSeatQuotaTitle.Foreground   = ColorBrush("#a6e3a1");
                SubAdminSeatQuotaTitle.Text         = $"Seats: {quota.UsedSeats} active (Unlimited)";
                SubAdminSeatQuotaHint.Visibility    = Visibility.Collapsed;
            }
            else if (quota.PendingSeatCount > 0)
            {
                var pcWord = quota.PendingSeatCount == 1 ? "PC" : "PCs";
                SubAdminSeatQuotaBanner.Background  = ColorBrush("#3b1f2b");
                SubAdminSeatQuotaBanner.BorderBrush = ColorBrush("#f38ba8");
                SubAdminSeatQuotaTitle.Foreground   = ColorBrush("#f38ba8");
                SubAdminSeatQuotaTitle.Text         = $"⚠ {quota.UsedSeats} / {quota.MaxHosts} seats full · {quota.PendingSeatCount} extra {pcWord} waiting";
                SubAdminSeatQuotaHint.Foreground    = ColorBrush("#f9e2af");
                SubAdminSeatQuotaHint.Text          = "Contact your admin to upgrade your plan and unlock waiting machines.";
                SubAdminSeatQuotaHint.Visibility    = Visibility.Visible;
            }
            else if (quota.UsedSeats >= quota.MaxHosts)
            {
                SubAdminSeatQuotaBanner.Background  = ColorBrush("#3b321d");
                SubAdminSeatQuotaBanner.BorderBrush = ColorBrush("#f9e2af");
                SubAdminSeatQuotaTitle.Foreground   = ColorBrush("#f9e2af");
                SubAdminSeatQuotaTitle.Text         = $"⚠ Seats: {quota.UsedSeats} / {quota.MaxHosts} (Limit Reached)";
                SubAdminSeatQuotaHint.Foreground    = ColorBrush("#cdd6f4");
                SubAdminSeatQuotaHint.Text          = "Contact your admin to upgrade before adding more machines.";
                SubAdminSeatQuotaHint.Visibility    = Visibility.Visible;
            }
            else
            {
                int remaining = Math.Max(0, quota.MaxHosts - quota.UsedSeats);
                SubAdminSeatQuotaBanner.Background  = ColorBrush("#1e293b");
                SubAdminSeatQuotaBanner.BorderBrush = ColorBrush("#313244");
                SubAdminSeatQuotaTitle.Foreground   = ColorBrush("#89b4fa");
                SubAdminSeatQuotaTitle.Text         = $"Seats: {quota.UsedSeats} / {quota.MaxHosts} used ({remaining} open)";
                SubAdminSeatQuotaHint.Visibility    = Visibility.Collapsed;
            }
        });
    }

    private string _pendingCreatedName     = string.Empty;
    private string _pendingCreatedEmail    = string.Empty;
    private int    _pendingCreatedMaxHosts = 25;

    private void OnTenantCreated(object? sender, CreateTenantAckMessage ack)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (!ack.Success)
            {
                MessageBox.Show($"Failed to create tenant: {ack.Error}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // Immediately insert the newly created tenant into the list so it is visible right away
            if (!string.IsNullOrEmpty(ack.TenantId) && Tenants.All(t => t.TenantId != ack.TenantId))
            {
                var newInfo = new TenantInfoMessage(
                    ack.TenantId!,
                    _pendingCreatedName,
                    _pendingCreatedEmail,
                    0,
                    0,
                    true,
                    DateTime.UtcNow,
                    ack.LicenseKey ?? "",
                    ack.AdminToken ?? "",
                    ack.HostToken ?? "",
                    _pendingCreatedMaxHosts);
                Tenants.Insert(0, new TenantViewModel(newInfo));
                RebuildNodeTenantFilterOptions();
                RefreshTenantsView();
            }

            TenantCredentialsDialog.ShowNewTenant(this, _client, ack.TenantId!, ack.LicenseKey!, ack.AdminToken!, ack.HostToken ?? "", _pendingCreatedMaxHosts);
            if (_client is not null)
                await _client.RequestTenantListAsync();
        });
    }

    private async void CreateTenantButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || !_client.IsSuperAdmin) return;
        var dialog = new CreateTenantDialog();
        if (dialog.ShowDialog() == true)
        {
            _pendingCreatedName     = dialog.DisplayName;
            _pendingCreatedEmail    = dialog.AdminEmail;
            _pendingCreatedMaxHosts = dialog.MaxHosts;
            await _client.CreateTenantAsync(dialog.DisplayName, dialog.AdminEmail, dialog.MaxHosts);
        }
    }

    private void TenantList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Keep selection cleared so clicking a Sub-Admin row stays on the Tenants tab
        if (TenantList.SelectedIndex != -1)
            TenantList.SelectedIndex = -1;
    }

    private async void SuspendTenantButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || !_client.IsSuperAdmin) return;
        if (sender is Button btn && btn.Tag is string tenantId)
        {
            var tenant = Tenants.FirstOrDefault(t => t.TenantId == tenantId);
            var action = tenant?.IsActive == true ? "suspend" : "resume";
            var result = MessageBox.Show(
                $"Are you sure you want to {action} '{tenant?.DisplayName}'?",
                $"{char.ToUpper(action[0]) + action[1..]} Tenant",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result == MessageBoxResult.Yes)
            {
                if (tenant?.IsActive == true) await _client.SuspendTenantAsync(tenantId);
                else await _client.ResumeTenantAsync(tenantId);
                await _client.RequestTenantListAsync();
            }
        }
    }

    private void ViewTenantDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TenantViewModel vm)
            TenantCredentialsDialog.ShowExisting(this, _client, vm.DisplayName, vm.TenantId, vm.LicenseKey, vm.AdminToken, vm.HostToken, vm.MaxHosts);
    }

    private void ViewTenantNodes_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not TenantViewModel vm) return;
        _nodeFilterMode = "TENANT";
        _nodeFilterTenantId = vm.TenantId;
        _nodePageIndex = 1;
        TabNodesButton_Click(TabNodesButton, new RoutedEventArgs());
        RebuildNodeTenantFilterOptions();
        RefreshNodesView();
    }

    // ---- Super Admin Node Takeover, Local Hide & Pagination ----

    private void NodeCardAction_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _ignoreNextNodeSelection = true;
    }

    private async void ToggleNodeSubAdminVisibility_Click(object sender, RoutedEventArgs e)
    {
        _ignoreNextNodeSelection = false;
        if (_client is null || !_client.IsSuperAdmin) return;
        if (sender is not Button btn || btn.Tag is not NodeViewModel node) return;

        bool hideFromSubAdmin = !node.HiddenFromSubAdmin;
        var prompt = hideFromSubAdmin
            ? $"Switch over '{node.MachineName}' from '{node.TenantDisplayName}'?\n\n" +
              "• The Sub-Admin will no longer see or be able to connect to this node.\n" +
              "• Any active Sub-Admin session on this node will be ended immediately.\n" +
              "• You (Super Admin) will retain full access and can restore it anytime."
            : $"Restore '{node.MachineName}' back to Sub-Admin '{node.TenantDisplayName}'?\n\n" +
              "• The Sub-Admin will be able to see and connect to this node again.";

        var title = hideFromSubAdmin ? "Switch over Node (Super Admin Only)" : "Restore Node to Sub-Admin";
        var res = MessageBox.Show(prompt, title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res != MessageBoxResult.Yes) return;

        await _client.SetHostVisibilityAsync(node.TenantId, node.MachineId, hideFromSubAdmin);
    }

    private void ToggleNodeLocalHide_Click(object sender, RoutedEventArgs e)
    {
        _ignoreNextNodeSelection = false;
        if (_client is null || !_client.IsSuperAdmin) return;
        if (sender is not Button btn || btn.Tag is not NodeViewModel node) return;

        if (_locallyHiddenMachineIds.Contains(node.MachineId))
        {
            _locallyHiddenMachineIds.Remove(node.MachineId);
            node.IsLocallyHidden = false;
        }
        else
        {
            _locallyHiddenMachineIds.Add(node.MachineId);
            node.IsLocallyHidden = true;
        }

        SaveLocalHiddenNodes();
        RebuildNodeTenantFilterOptions();
        RefreshNodesView();
    }

    private void UnhideAllNodesBtn_Click(object sender, RoutedEventArgs e)
    {
        _locallyHiddenMachineIds.Clear();
        foreach (var n in Nodes) n.IsLocallyHidden = false;
        SaveLocalHiddenNodes();
        if (_nodeFilterMode == "LOCALLY_HIDDEN")
        {
            _nodeFilterMode = "ALL";
            _nodeFilterTenantId = null;
        }
        RebuildNodeTenantFilterOptions();
        RefreshNodesView();
    }

    private void NodeFilter_Changed(object sender, TextChangedEventArgs e)
    {
        _nodePageIndex = 1;
        RefreshNodesView();
    }

    private void NodeTenantFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNodeFilterCombo) return;
        if (NodeTenantFilterCombo.SelectedItem is NodeFilterOption opt)
        {
            _nodeFilterMode = opt.Mode;
            _nodeFilterTenantId = opt.TenantId;
            _nodePageIndex = 1;
            RefreshNodesView();
        }
    }

    private void NodePageSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NodePageSizeCombo?.SelectedItem is ComboBoxItem item)
        {
            var txt = item.Content?.ToString() ?? "10";
            _nodePageSize = int.TryParse(txt, out var parsed) ? parsed : 0;
            _nodePageIndex = 1;
            RefreshNodesView();
        }
    }

    private void NodePrevPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_nodePageIndex > 1)
        {
            _nodePageIndex--;
            RefreshNodesView();
        }
    }

    private void NodeNextPageBtn_Click(object sender, RoutedEventArgs e)
    {
        _nodePageIndex++;
        RefreshNodesView();
    }

    private void TenantFilter_Changed(object sender, TextChangedEventArgs e)
    {
        _tenantPageIndex = 1;
        RefreshTenantsView();
    }

    private void TenantPageSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TenantPageSizeCombo?.SelectedItem is ComboBoxItem item)
        {
            var txt = item.Content?.ToString() ?? "10";
            _tenantPageSize = int.TryParse(txt, out var parsed) ? parsed : 0;
            _tenantPageIndex = 1;
            RefreshTenantsView();
        }
    }

    private void TenantPrevPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_tenantPageIndex > 1)
        {
            _tenantPageIndex--;
            RefreshTenantsView();
        }
    }

    private void TenantNextPageBtn_Click(object sender, RoutedEventArgs e)
    {
        _tenantPageIndex++;
        RefreshTenantsView();
    }

    private void RebuildNodeTenantFilterOptions()
    {
        if (NodeTenantFilterCombo is null) return;

        var options = new List<NodeFilterOption>();
        int visibleCount = Nodes.Count(n => !_locallyHiddenMachineIds.Contains(n.MachineId));
        int superAdminOnlyCount = Nodes.Count(n => n.HiddenFromSubAdmin && !n.PendingSeatUpgrade && !_locallyHiddenMachineIds.Contains(n.MachineId));
        int pendingUpgradeCount = Nodes.Count(n => n.PendingSeatUpgrade && !_locallyHiddenMachineIds.Contains(n.MachineId));
        int locallyHiddenCount = Nodes.Count(n => _locallyHiddenMachineIds.Contains(n.MachineId));

        options.Add(new NodeFilterOption("ALL", null, $"All Tenants ({visibleCount})"));
        options.Add(new NodeFilterOption("SUPERADMIN_ONLY", null, $"🔒 Super Admin Only ({superAdminOnlyCount})"));
        if (pendingUpgradeCount > 0 || _nodeFilterMode == "PENDING_UPGRADE")
            options.Add(new NodeFilterOption("PENDING_UPGRADE", null, $"⏳ Over Seat Limit ({pendingUpgradeCount})"));
        if (locallyHiddenCount > 0 || _nodeFilterMode == "LOCALLY_HIDDEN")
            options.Add(new NodeFilterOption("LOCALLY_HIDDEN", null, $"👁 Hidden From My Sight ({locallyHiddenCount})"));

        // Include every known tenant (from Tenants list or Nodes)
        var tenantMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in Tenants) tenantMap[t.TenantId] = t.DisplayName;
        foreach (var n in Nodes)
        {
            if (!tenantMap.ContainsKey(n.TenantId))
                tenantMap[n.TenantId] = n.TenantDisplayName;
        }

        foreach (var kv in tenantMap.OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase))
        {
            int count = Nodes.Count(n => n.TenantId == kv.Key && !_locallyHiddenMachineIds.Contains(n.MachineId));
            options.Add(new NodeFilterOption("TENANT", kv.Key, $"🏢 {kv.Value} ({count})"));
        }

        _suppressNodeFilterCombo = true;
        try
        {
            NodeTenantFilterCombo.Items.Clear();
            foreach (var opt in options) NodeTenantFilterCombo.Items.Add(opt);

            var match = options.FirstOrDefault(o =>
                o.Mode == _nodeFilterMode &&
                (o.Mode != "TENANT" || o.TenantId == _nodeFilterTenantId)) ?? options[0];

            _nodeFilterMode = match.Mode;
            _nodeFilterTenantId = match.TenantId;
            NodeTenantFilterCombo.SelectedItem = match;
        }
        finally
        {
            _suppressNodeFilterCombo = false;
        }
    }

    private void RefreshNodesView()
    {
        if (NodePageInfoText is null) return;

        bool isSuperAdmin = _client?.IsSuperAdmin == true;
        string search = NodeSearchBox?.Text?.Trim() ?? "";

        IEnumerable<NodeViewModel> filtered = Nodes;

        if (isSuperAdmin)
        {
            filtered = _nodeFilterMode switch
            {
                "LOCALLY_HIDDEN"  => filtered.Where(n => _locallyHiddenMachineIds.Contains(n.MachineId)),
                "SUPERADMIN_ONLY" => filtered.Where(n => n.HiddenFromSubAdmin && !n.PendingSeatUpgrade && !_locallyHiddenMachineIds.Contains(n.MachineId)),
                "PENDING_UPGRADE" => filtered.Where(n => n.PendingSeatUpgrade && !_locallyHiddenMachineIds.Contains(n.MachineId)),
                "TENANT"          => filtered.Where(n => n.TenantId == _nodeFilterTenantId && !_locallyHiddenMachineIds.Contains(n.MachineId)),
                _                 => filtered.Where(n => !_locallyHiddenMachineIds.Contains(n.MachineId))
            };
        }

        if (!string.IsNullOrEmpty(search))
        {
            filtered = filtered.Where(n =>
                n.MachineName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                n.ShortId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                n.OsVersion.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (isSuperAdmin && n.TenantDisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)));
        }

        var list = filtered.ToList();
        int total = list.Count;
        int totalPages = (_nodePageSize <= 0 || total == 0)
            ? 1
            : (int)Math.Ceiling(total / (double)_nodePageSize);

        if (_nodePageIndex > totalPages) _nodePageIndex = totalPages;
        if (_nodePageIndex < 1) _nodePageIndex = 1;

        var pageItems = _nodePageSize <= 0
            ? list
            : list.Skip((_nodePageIndex - 1) * _nodePageSize).Take(_nodePageSize).ToList();

        PagedNodes.Clear();
        foreach (var item in pageItems) PagedNodes.Add(item);

        NodePageInfoText.Text = total == 0
            ? "0 nodes"
            : $"Pg {_nodePageIndex}/{totalPages} ({total})";
        NodePrevPageBtn.IsEnabled = _nodePageIndex > 1;
        NodeNextPageBtn.IsEnabled = _nodePageIndex < totalPages;

        if (UnhideAllNodesBtn is not null)
        {
            int hiddenCount = Nodes.Count(n => _locallyHiddenMachineIds.Contains(n.MachineId));
            UnhideAllNodesBtn.Visibility = (isSuperAdmin && hiddenCount > 0)
                ? Visibility.Visible
                : Visibility.Collapsed;
            UnhideAllNodesBtn.Content = $"Show All Hidden ({hiddenCount})";
        }
    }

    private void RefreshTenantsView()
    {
        if (TenantPageInfoText is null) return;

        string search = TenantSearchBox?.Text?.Trim() ?? "";
        IEnumerable<TenantViewModel> filtered = Tenants;

        if (!string.IsNullOrEmpty(search))
        {
            filtered = filtered.Where(t =>
                t.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.AdminEmail.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.TenantId.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.ToList();
        int total = list.Count;
        int totalPages = (_tenantPageSize <= 0 || total == 0)
            ? 1
            : (int)Math.Ceiling(total / (double)_tenantPageSize);

        if (_tenantPageIndex > totalPages) _tenantPageIndex = totalPages;
        if (_tenantPageIndex < 1) _tenantPageIndex = 1;

        var pageItems = _tenantPageSize <= 0
            ? list
            : list.Skip((_tenantPageIndex - 1) * _tenantPageSize).Take(_tenantPageSize).ToList();

        PagedTenants.Clear();
        foreach (var item in pageItems) PagedTenants.Add(item);

        TenantPageInfoText.Text = total == 0
            ? "0 tenants"
            : $"Pg {_tenantPageIndex}/{totalPages} ({total})";
        TenantPrevPageBtn.IsEnabled = _tenantPageIndex > 1;
        TenantNextPageBtn.IsEnabled = _tenantPageIndex < totalPages;
    }

    private static string GetLocalHiddenNodesPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RemoteAdminTool");
        return Path.Combine(dir, "superadmin_hidden_nodes.json");
    }

    private void LoadLocalHiddenNodes()
    {
        try
        {
            var path = GetLocalHiddenNodesPath();
            if (!File.Exists(path)) return;
            var ids = System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(path));
            if (ids is null) return;
            _locallyHiddenMachineIds.Clear();
            foreach (var id in ids)
                if (!string.IsNullOrWhiteSpace(id)) _locallyHiddenMachineIds.Add(id);
        }
        catch { }
    }

    private void SaveLocalHiddenNodes()
    {
        try
        {
            var path = GetLocalHiddenNodesPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(_locallyHiddenMachineIds.ToArray()));
        }
        catch { }
    }

    // ---- Session events ----

    private bool _suppressMonitorSelectionChanged;
    private DateTime _lastMouseMoveSentUtc = DateTime.MinValue;
    private bool _isSidebarCollapsed;
    private double _savedSidebarWidth = 280;

    private void ToggleSidebarBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(!_isSidebarCollapsed);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_activeSessionMachineId is not null)
        {
            if (e.NewSize.Width < 920 && !_isSidebarCollapsed)
                SetSidebarCollapsed(true);
            else if (e.NewSize.Width >= 1080 && _isSidebarCollapsed)
                SetSidebarCollapsed(false);
        }
    }

    private void SetSidebarCollapsed(bool collapsed)
    {
        if (_isSidebarCollapsed == collapsed) return;
        _isSidebarCollapsed = collapsed;
        if (collapsed)
        {
            if (SidebarColumn.ActualWidth > 100)
                _savedSidebarWidth = SidebarColumn.ActualWidth;
            SidebarColumn.MinWidth = 0;
            SidebarColumn.Width = new GridLength(0);
            SplitterColumn.Width = new GridLength(0);
            SidebarBorder.Visibility = Visibility.Collapsed;
            SidebarSplitter.Visibility = Visibility.Collapsed;
        }
        else
        {
            SidebarBorder.Visibility = Visibility.Visible;
            SidebarSplitter.Visibility = Visibility.Visible;
            SidebarColumn.MinWidth = 210;
            SidebarColumn.Width = new GridLength(_savedSidebarWidth >= 210 ? _savedSidebarWidth : 280);
            SplitterColumn.Width = new GridLength(4);
        }
    }

    private void OnSessionStarted(object? sender, SessionStartedMessage msg)
    {
        Dispatcher.Invoke(() =>
        {
            _connectTimeoutCts?.Cancel();
            _connectTimeoutCts?.Dispose();
            _connectTimeoutCts = null;
            _pendingConnectMachineId = null;

            _activeSessionMachineId = msg.MachineId;
        _lastCameraSnapshot = null;
        CameraPreviewImage.Source = null;
        CameraPreviewPlaceholder.Visibility = Visibility.Visible;
        CameraStatusText.Text = "Idle - local approval required on host";
        CameraFpsText.Text = "";
            _remoteWidth  = msg.ScreenWidth;
            _remoteHeight = msg.ScreenHeight;
            SessionHostName.Text = $"  {msg.MachineName}";
            ConnectingOverlay.Visibility      = Visibility.Collapsed;
            SessionToolbar.Visibility         = Visibility.Visible;
            NoSessionPlaceholder.Visibility   = Visibility.Collapsed;
            if (ActualWidth < 960)
                SetSidebarCollapsed(true);
            _currentRemotePath = "\\";
            SetSessionTab(0);
            // Pre-initialize interactive PowerShell session so Terminal tab is ready immediately
            var shellType = ShellTypeCombo.SelectedIndex == 1 ? "cmd" : "powershell";
            _ = _client?.SendShellInputAsync($"##SHELL_TYPE:{shellType}");
            // Mark the active node as connected
            foreach (var n in Nodes)
            {
                if (n.MachineId == msg.MachineId)
                {
                    n.WasSessionDisconnected = false;
                    n.IsConnected            = true;
                    n.IsOnline               = true;
                }
                else
                {
                    n.IsConnected = false;
                }
            }
        });
    }

    private void OnFrameReceived(object? sender, byte[] jpegBytes)
    {
        Dispatcher.Invoke(() =>
        {
            using var ms = new MemoryStream(jpegBytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = ms;
            bitmap.EndInit();
            bitmap.Freeze();
            RemoteScreenImage.Source = bitmap;
            if (_remoteWidth == 0 || _remoteHeight == 0)
            {
                _remoteWidth  = bitmap.PixelWidth;
                _remoteHeight = bitmap.PixelHeight;
            }
        });
    }

    // ---- Logout ----

    private async void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        _autoReconnecting = false;
        _savedAdminToken  = null;
        if (_client is not null) { await _client.DisposeAsync(); _client = null; }
        LoginForm.Visibility   = Visibility.Visible;
        LoggedInBar.Visibility = Visibility.Collapsed;
        StatusText.Text = "Not connected";
        SetStatusColor("#f38ba8");
        ClearListsAndFilters();
        TabTenantsButton.Visibility = Visibility.Collapsed;
        EndSessionUI();
    }

    // ---- Camera ----

    private async void CameraRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        CameraStatusText.Text = "Refreshing camera list…";
        if (_client is not null) await _client.RequestCameraListAsync();
    }

    private void OnCameraListReceived(object? sender, CameraListResponseMessage response)
    {
        Dispatcher.Invoke(() =>
        {
            _cameraUiUpdating = true;
            try
            {
                CameraDeviceSelector.Items.Clear();
                CameraFormatSelector.Items.Clear();
                if (!string.IsNullOrWhiteSpace(response.Error))
                {
                    CameraStatusText.Text = response.Error;
                    return;
                }
                var devices = response.Devices ?? Array.Empty<CameraDeviceData>();
                CameraDeviceSelector.DisplayMemberPath = "Name";
                foreach (var device in devices)
                    CameraDeviceSelector.Items.Add(device);
                if (CameraDeviceSelector.Items.Count > 0)
                {
                    var defaultIndex = Array.FindIndex(devices, d => d.IsDefault);
                    CameraDeviceSelector.SelectedIndex = defaultIndex >= 0 ? defaultIndex : 0;
                    if (CameraDeviceSelector.SelectedItem is CameraDeviceData selectedDevice)
                    {
                        foreach (var format in selectedDevice.Formats ?? Array.Empty<CameraFormatData>())
                            CameraFormatSelector.Items.Add(new CameraFormatOption(format));
                        if (CameraFormatSelector.Items.Count > 0) CameraFormatSelector.SelectedIndex = 0;
                    }
                    CameraStatusText.Text = $"{CameraDeviceSelector.Items.Count} camera(s) found - host approval required";
                }
                else
                {
                    CameraStatusText.Text = "No cameras detected on the Host.";
                }
            }
            finally { _cameraUiUpdating = false; }
        });
    }

    private void CameraDeviceSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_cameraUiUpdating) return;
        CameraFormatSelector.Items.Clear();
        if (CameraDeviceSelector.SelectedItem is not CameraDeviceData device) return;
        foreach (var format in device.Formats ?? Array.Empty<CameraFormatData>())
            CameraFormatSelector.Items.Add(new CameraFormatOption(format));
        if (CameraFormatSelector.Items.Count > 0) CameraFormatSelector.SelectedIndex = 0;
    }

    private void CameraFormatSelector_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private async void CameraStartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null) return;
        if (CameraDeviceSelector.SelectedItem is not CameraDeviceData device ||
            CameraFormatSelector.SelectedItem is not CameraFormatOption option)
        {
            CameraStatusText.Text = "Select a camera and format first.";
            return;
        }
        _lastCameraSnapshot = null;
        CameraPreviewImage.Source = null;
        CameraPreviewPlaceholder.Visibility = Visibility.Visible;
        CameraStatusText.Text = "Waiting for local approval on Host…";
        await _client.StartCameraAsync(device.Id, option.Format.Width, option.Format.Height, option.Format.Fps);
    }

    private async void CameraStopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not null) await _client.StopCameraAsync();
        _lastCameraSnapshot = null;
        CameraPreviewImage.Source = null;
        CameraPreviewPlaceholder.Visibility = Visibility.Visible;
        CameraStatusText.Text = "Camera stopped; host authorization revoked.";
        CameraFpsText.Text = "";
    }

    private void CameraSaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var jpeg = _lastCameraSnapshot;
        if (jpeg is null || jpeg.Length == 0)
        {
            CameraStatusText.Text = "Start the camera stream first to save a snapshot.";
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JPEG image|*.jpg", FileName = $"camera-{DateTime.Now:yyyyMMdd-HHmmss}.jpg" };
        if (dialog.ShowDialog() == true)
        {
            File.WriteAllBytes(dialog.FileName, jpeg);
            CameraStatusText.Text = $"Snapshot saved: {dialog.FileName}";
        }
    }

    private void OnCameraFrameReceived(object? sender, byte[] payload)
    {
        try
        {
            var frame = CameraFrameCodec.Unpack(payload);
            _lastCameraSnapshot = frame.Jpeg;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                using var ms = new MemoryStream(frame.Jpeg);
                var bitmap = new BitmapImage();
                bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = ms; bitmap.EndInit(); bitmap.Freeze();
                CameraPreviewImage.Source = bitmap;
                CameraPreviewPlaceholder.Visibility = Visibility.Collapsed;
                _cameraFramesInWindow++;
                var now = DateTime.UtcNow;
                if ((now - _cameraFpsWindowUtc).TotalSeconds >= 1)
                {
                    CameraFpsText.Text = $"{_cameraFramesInWindow} FPS · {frame.Width}×{frame.Height}";
                    _cameraFramesInWindow = 0; _cameraFpsWindowUtc = now;
                }
            }));
        }
        catch (Exception ex) { Dispatcher.BeginInvoke(new Action(() => CameraStatusText.Text = $"Invalid camera frame: {ex.Message}")); }
    }

    private void OnCameraSnapshotReceived(object? sender, CameraSnapshotResponseMessage response)
    {
        Dispatcher.Invoke(() =>
        {
            if (response.Jpeg is null || response.Jpeg.Length == 0)
            {
                CameraStatusText.Text = response.Error ?? "Snapshot failed.";
                return;
            }
            _lastCameraSnapshot = response.Jpeg;
            using var ms = new MemoryStream(response.Jpeg);
            var bitmap = new BitmapImage(); bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = ms;
            bitmap.EndInit(); bitmap.Freeze();
            CameraPreviewImage.Source = bitmap;
            CameraPreviewPlaceholder.Visibility = Visibility.Collapsed;
            CameraStatusText.Text = "Snapshot received. Use Save Snapshot to store it.";
        });
    }

    private void OnCameraStatusReceived(object? sender, CameraStatusMessage status)
    {
        Dispatcher.Invoke(() =>
        {
            CameraStatusText.Text = status.Streaming
                ? "LIVE - authorized by local user on Host"
                : (status.Error ?? "Camera stopped.");
            if (!status.Streaming)
            {
                _lastCameraSnapshot = null;
                CameraFpsText.Text = "";
                CameraPreviewImage.Source = null;
                CameraPreviewPlaceholder.Visibility = Visibility.Visible;
            }
        });
    }

    // ---- Consent-Based Remote Desktop (VNC) ----

    private async void RdRequestViewOnlyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null) return;
        await RequestRemoteDesktopModeAsync(RemoteDesktopAccessMode.ViewOnly, isEscalation: false);
    }

    private async void RdRequestControlBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null) return;
        bool isEscalation = _rdActiveMode == RemoteDesktopAccessMode.ViewOnly && !string.IsNullOrWhiteSpace(_rdSessionId);
        await RequestRemoteDesktopModeAsync(RemoteDesktopAccessMode.ViewAndControl, isEscalation);
    }

    private async Task RequestRemoteDesktopModeAsync(RemoteDesktopAccessMode mode, bool isEscalation)
    {
        if (_client is null) return;

        int monIdx = RdMonitorSelector.SelectedItem is MonitorComboItem m ? m.Index : 0;

        if (!isEscalation)
        {
            if (!string.IsNullOrWhiteSpace(_rdSessionId) && _rdActiveMode != RemoteDesktopAccessMode.None)
                await _client.StopRemoteDesktopAsync(_rdSessionId, "Switching Remote Desktop session.");

            _rdCompositor.Clear();
            RdPreviewImage.Source = null;
            RdPlaceholderOverlay.Visibility = Visibility.Visible;
            _rdSessionId = Guid.NewGuid().ToString("D");
            _rdActiveMode = RemoteDesktopAccessMode.None;
            _rdDesktopWidth = 0;
            _rdDesktopHeight = 0;
            UpdateRemoteDesktopModeUi(RemoteDesktopSessionState.PendingApproval, RemoteDesktopAccessMode.None,
                $"Waiting for local Host user to approve {RemoteDesktopProtocol.FormatAccessMode(mode)}…");
        }
        else
        {
            RdStateText.Text = "Escalation requested - waiting for local Host user to approve VIEW_AND_CONTROL…";
        }

        await _client.RequestRemoteDesktopAsync(_rdSessionId!, mode, isEscalation, monIdx);
    }

    private async void RdDisconnectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not null && !string.IsNullOrWhiteSpace(_rdSessionId))
            await _client.StopRemoteDesktopAsync(_rdSessionId, "Disconnected by Viewer.");

        ResetRemoteDesktopUI("Disconnected cleanly by Viewer.", sendStopToHost: false);
    }

    private async void RdMonitorSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRdMonitorSelection) return;
        if (_client is null || string.IsNullOrWhiteSpace(_rdSessionId) || _rdActiveMode == RemoteDesktopAccessMode.None) return;
        if (RdMonitorSelector.SelectedItem is not MonitorComboItem item) return;

        await _client.StartRemoteDesktopAsync(_rdSessionId, item.Index, targetFps: 15, quality: 60);
    }

    private void OnRemoteDesktopApprovalReceived(object? sender, RemoteDesktopApprovalMessage approval)
    {
        Dispatcher.Invoke(() =>
        {
            _rdSessionId = approval.SessionId;
            _rdActiveMode = approval.GrantedMode;
            _rdDesktopWidth = approval.DesktopWidth;
            _rdDesktopHeight = approval.DesktopHeight;
            _rdFpsWindowUtc = DateTime.UtcNow;
            _rdFramesInWindow = 0;
            _rdDirtyFramesInWindow = 0;

            var state = approval.GrantedMode == RemoteDesktopAccessMode.ViewAndControl
                ? RemoteDesktopSessionState.ActiveViewAndControl
                : RemoteDesktopSessionState.ActiveViewOnly;

            var msg = approval.GrantedMode == RemoteDesktopAccessMode.ViewAndControl
                ? $"Approved for VIEW & CONTROL ({approval.DesktopWidth}×{approval.DesktopHeight}) - click viewport to focus keyboard"
                : $"Approved for VIEW ONLY ({approval.DesktopWidth}×{approval.DesktopHeight}) - mouse & keyboard blocked by Host";

            UpdateRemoteDesktopModeUi(state, approval.GrantedMode, msg);
        });
    }

    private void OnRemoteDesktopDenialReceived(object? sender, RemoteDesktopDenialMessage denial)
    {
        Dispatcher.Invoke(() =>
        {
            // If an escalation was denied while VIEW_ONLY is still active, keep VIEW_ONLY running.
            if (_rdActiveMode == RemoteDesktopAccessMode.ViewOnly &&
                string.Equals(_rdSessionId, denial.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                RdStateText.Text = denial.Reason;
                return;
            }

            _rdSessionId = null;
            _rdActiveMode = RemoteDesktopAccessMode.None;
            _rdCompositor.Clear();
            RdPreviewImage.Source = null;
            RdPlaceholderOverlay.Visibility = Visibility.Visible;
            RdPlaceholderTitle.Text = "Remote Desktop Request Denied";
            RdPlaceholderSubtitle.Text = denial.Reason;
            UpdateRemoteDesktopModeUi(RemoteDesktopSessionState.Denied, RemoteDesktopAccessMode.None, denial.Reason);
        });
    }

    private void OnRemoteDesktopStopReceived(object? sender, RemoteDesktopStopMessage stop)
    {
        Dispatcher.Invoke(() =>
        {
            var reason = string.IsNullOrWhiteSpace(stop.Reason)
                ? (stop.RevokedByHost ? "Remote Desktop stopped by local user on Host." : "Remote Desktop disconnected.")
                : stop.Reason;

            _rdSessionId = null;
            _rdActiveMode = RemoteDesktopAccessMode.None;
            _rdDesktopWidth = 0;
            _rdDesktopHeight = 0;
            _rdCompositor.Clear();
            RdPreviewImage.Source = null;
            RdPlaceholderOverlay.Visibility = Visibility.Visible;
            RdPlaceholderTitle.Text = stop.RevokedByHost ? "Stopped by Host User" : "Remote Desktop Disconnected";
            RdPlaceholderSubtitle.Text = reason;
            RdTelemetryText.Text = "";
            UpdateRemoteDesktopModeUi(
                stop.RevokedByHost ? RemoteDesktopSessionState.Revoked : RemoteDesktopSessionState.Disconnected,
                RemoteDesktopAccessMode.None,
                reason);
        });
    }

    private void OnRemoteDesktopStatusReceived(object? sender, RemoteDesktopStatusMessage status)
    {
        Dispatcher.Invoke(() =>
        {
            if (status.DesktopWidth > 0 && status.DesktopHeight > 0)
            {
                _rdDesktopWidth = status.DesktopWidth;
                _rdDesktopHeight = status.DesktopHeight;
            }

            if (status.State is RemoteDesktopSessionState.Revoked or RemoteDesktopSessionState.Disconnected or RemoteDesktopSessionState.Idle)
            {
                _rdSessionId = null;
                _rdActiveMode = RemoteDesktopAccessMode.None;
                _rdCompositor.Clear();
                RdPreviewImage.Source = null;
                RdPlaceholderOverlay.Visibility = Visibility.Visible;
                RdTelemetryText.Text = "";
            }
            else if (status.ActiveMode != RemoteDesktopAccessMode.None)
            {
                _rdActiveMode = status.ActiveMode;
                if (RemoteDesktopProtocol.IsValidSessionId(status.SessionId))
                    _rdSessionId = status.SessionId;
            }

            UpdateRemoteDesktopModeUi(status.State, _rdActiveMode, status.Message);
        });
    }

    private void OnRemoteDesktopFrameReceived(object? sender, byte[] payload)
    {
        if (!RemoteDesktopFrameCodec.TryUnpack(payload, out var frame, out _))
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_rdActiveMode == RemoteDesktopAccessMode.None ||
                string.IsNullOrWhiteSpace(_rdSessionId) ||
                !Guid.TryParse(_rdSessionId, out var activeGuid) ||
                frame.SessionId != activeGuid)
                return;

            try
            {
                var surface = _rdCompositor.ApplyFrame(frame);
                if (!ReferenceEquals(RdPreviewImage.Source, surface))
                    RdPreviewImage.Source = surface;

                _rdDesktopWidth = frame.DesktopWidth;
                _rdDesktopHeight = frame.DesktopHeight;
                RdPlaceholderOverlay.Visibility = Visibility.Collapsed;

                _rdFramesInWindow++;
                if (frame.IsDirtyRegion) _rdDirtyFramesInWindow++;

                var now = DateTime.UtcNow;
                if ((now - _rdFpsWindowUtc).TotalSeconds >= 1.0)
                {
                    RdTelemetryText.Text = $"{_rdFramesInWindow} FPS ({_rdDirtyFramesInWindow} dirty) · {frame.DesktopWidth}×{frame.DesktopHeight}";
                    _rdFramesInWindow = 0;
                    _rdDirtyFramesInWindow = 0;
                    _rdFpsWindowUtc = now;
                }
            }
            catch (Exception ex)
            {
                RdStateText.Text = $"Frame decode warning: {ex.Message}";
            }
        }));
    }

    private void ResetRemoteDesktopUI(string message, bool sendStopToHost)
    {
        if (sendStopToHost && _client is not null && !string.IsNullOrWhiteSpace(_rdSessionId))
            _ = _client.StopRemoteDesktopAsync(_rdSessionId, message);

        _rdSessionId = null;
        _rdActiveMode = RemoteDesktopAccessMode.None;
        _rdDesktopWidth = 0;
        _rdDesktopHeight = 0;
        _rdCompositor.Clear();
        RdPreviewImage.Source = null;
        RdPlaceholderOverlay.Visibility = Visibility.Visible;
        RdPlaceholderTitle.Text = "Consent-Based Remote Desktop (VNC)";
        RdPlaceholderSubtitle.Text = "Choose 'Request View Only' or 'Request View & Control' above to request explicit local approval from the Host user.";
        RdTelemetryText.Text = "";
        UpdateRemoteDesktopModeUi(RemoteDesktopSessionState.Idle, RemoteDesktopAccessMode.None, message);
    }

    private void UpdateRemoteDesktopModeUi(RemoteDesktopSessionState state, RemoteDesktopAccessMode mode, string message)
    {
        RdStateText.Text = message;

        switch (mode)
        {
            case RemoteDesktopAccessMode.ViewAndControl:
                RdModeBadge.Background = ColorBrush("#a6e3a1");
                RdModeBadgeText.Foreground = ColorBrush("#1e1e2e");
                RdModeBadgeText.Text = "🖱 VIEW & CONTROL";
                RdRequestViewOnlyBtn.IsEnabled = true;
                RdRequestControlBtn.Content = "Request View & Control";
                RdRequestControlBtn.IsEnabled = false;
                RdDisconnectBtn.IsEnabled = true;
                break;

            case RemoteDesktopAccessMode.ViewOnly:
                RdModeBadge.Background = ColorBrush("#89b4fa");
                RdModeBadgeText.Foreground = ColorBrush("#1e1e2e");
                RdModeBadgeText.Text = "👁 VIEW ONLY";
                RdRequestViewOnlyBtn.IsEnabled = false;
                RdRequestControlBtn.Content = "Upgrade to Control";
                RdRequestControlBtn.IsEnabled = true;
                RdDisconnectBtn.IsEnabled = true;
                break;

            default:
                RdModeBadge.Background = state switch
                {
                    RemoteDesktopSessionState.PendingApproval => ColorBrush("#f9e2af"),
                    RemoteDesktopSessionState.Denied or RemoteDesktopSessionState.Revoked => ColorBrush("#f38ba8"),
                    _ => ColorBrush("#313244")
                };
                RdModeBadgeText.Foreground = state is RemoteDesktopSessionState.PendingApproval
                    or RemoteDesktopSessionState.Denied
                    or RemoteDesktopSessionState.Revoked
                    ? ColorBrush("#1e1e2e")
                    : ColorBrush("#a6adc8");
                RdModeBadgeText.Text = state switch
                {
                    RemoteDesktopSessionState.PendingApproval => "⏳ AWAITING HOST APPROVAL",
                    RemoteDesktopSessionState.Denied          => "⛔ DENIED BY HOST",
                    RemoteDesktopSessionState.Revoked         => "🛑 REVOKED BY HOST",
                    RemoteDesktopSessionState.Disconnected    => "DISCONNECTED",
                    _                                         => "IDLE - NO ACCESS"
                };
                RdRequestViewOnlyBtn.IsEnabled = state != RemoteDesktopSessionState.PendingApproval;
                RdRequestControlBtn.Content = "Request View & Control";
                RdRequestControlBtn.IsEnabled = state != RemoteDesktopSessionState.PendingApproval;
                RdDisconnectBtn.IsEnabled = state == RemoteDesktopSessionState.PendingApproval;
                break;
        }
    }

    private bool TryGetRemoteDesktopPoint(MouseEventArgs e, out int remoteX, out int remoteY)
    {
        var pos = e.GetPosition(RdViewportHost);
        return RemoteAdminTool.Viewer.RemoteDesktop.RemoteDesktopViewportMapper.TryMapPoint(
            pos.X, pos.Y,
            RdViewportHost.ActualWidth, RdViewportHost.ActualHeight,
            _rdDesktopWidth, _rdDesktopHeight,
            out remoteX, out remoteY);
    }

    private void RdViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (_client is null || _rdActiveMode != RemoteDesktopAccessMode.ViewAndControl || string.IsNullOrWhiteSpace(_rdSessionId))
            return;
        var now = DateTime.UtcNow;
        if ((now - _rdLastMouseMoveUtc).TotalMilliseconds < 33) return;
        if (!TryGetRemoteDesktopPoint(e, out int rx, out int ry)) return;

        _rdLastMouseMoveUtc = now;
        _ = _client.SendRemoteDesktopInputAsync(new RemoteDesktopInputMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            _rdSessionId,
            RemoteDesktopInputKind.MouseMove,
            X: rx, Y: ry));
    }

    private void RdViewport_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_client is null || _rdActiveMode != RemoteDesktopAccessMode.ViewAndControl || string.IsNullOrWhiteSpace(_rdSessionId))
            return;

        RdViewportHost.Focus();
        Keyboard.Focus(RdViewportHost);
        if (!TryGetRemoteDesktopPoint(e, out int rx, out int ry)) return;

        var kind = e.ChangedButton switch
        {
            MouseButton.Right  => MouseButtonKind.Right,
            MouseButton.Middle => MouseButtonKind.Middle,
            _                  => MouseButtonKind.Left
        };
        _ = _client.SendRemoteDesktopInputAsync(new RemoteDesktopInputMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            _rdSessionId,
            RemoteDesktopInputKind.MouseButton,
            X: rx, Y: ry,
            Button: kind,
            ButtonAction: MouseButtonAction.Down));
    }

    private void RdViewport_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_client is null || _rdActiveMode != RemoteDesktopAccessMode.ViewAndControl || string.IsNullOrWhiteSpace(_rdSessionId))
            return;
        if (!TryGetRemoteDesktopPoint(e, out int rx, out int ry)) return;

        var kind = e.ChangedButton switch
        {
            MouseButton.Right  => MouseButtonKind.Right,
            MouseButton.Middle => MouseButtonKind.Middle,
            _                  => MouseButtonKind.Left
        };
        _ = _client.SendRemoteDesktopInputAsync(new RemoteDesktopInputMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            _rdSessionId,
            RemoteDesktopInputKind.MouseButton,
            X: rx, Y: ry,
            Button: kind,
            ButtonAction: MouseButtonAction.Up));
    }

    private void RdViewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_client is null || _rdActiveMode != RemoteDesktopAccessMode.ViewAndControl || string.IsNullOrWhiteSpace(_rdSessionId))
            return;

        _ = _client.SendRemoteDesktopInputAsync(new RemoteDesktopInputMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            _rdSessionId,
            RemoteDesktopInputKind.MouseWheel,
            WheelDelta: e.Delta));
    }

    private void RdViewport_KeyDown(object sender, KeyEventArgs e)
    {
        if (_client is null || _rdActiveMode != RemoteDesktopAccessMode.ViewAndControl || string.IsNullOrWhiteSpace(_rdSessionId))
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0 || vk > 0xFE) return;

        e.Handled = true;
        _ = _client.SendRemoteDesktopInputAsync(new RemoteDesktopInputMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            _rdSessionId,
            RemoteDesktopInputKind.Key,
            VirtualKeyCode: vk,
            KeyAction: KeyAction.Down));
    }

    private void RdViewport_KeyUp(object sender, KeyEventArgs e)
    {
        if (_client is null || _rdActiveMode != RemoteDesktopAccessMode.ViewAndControl || string.IsNullOrWhiteSpace(_rdSessionId))
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0 || vk > 0xFE) return;

        e.Handled = true;
        _ = _client.SendRemoteDesktopInputAsync(new RemoteDesktopInputMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            _rdSessionId,
            RemoteDesktopInputKind.Key,
            VirtualKeyCode: vk,
            KeyAction: KeyAction.Up));
    }

    // ---- Consented TCP Tunnels (Web / Intranet / Multi-Session RDP) ----

    private void TunnelPresetLocalWeb_Click(object sender, RoutedEventArgs e)
    {
        TunnelTargetHostBox.Text = "127.0.0.1";
        TunnelTargetPortBox.Text = "8080";
        TunnelLocalPortBox.Text  = "18080";
        TunnelLabelBox.Text      = "Local Web App";
    }

    private void TunnelPresetRouter_Click(object sender, RoutedEventArgs e)
    {
        TunnelTargetHostBox.Text = "192.168.1.1";
        TunnelTargetPortBox.Text = "80";
        TunnelLocalPortBox.Text  = "18081";
        TunnelLabelBox.Text      = "LAN / Router Portal";
    }

    private void TunnelPresetRdp_Click(object sender, RoutedEventArgs e)
    {
        TunnelTargetHostBox.Text = "127.0.0.1";
        TunnelTargetPortBox.Text = "3389";
        TunnelLocalPortBox.Text  = "13389";
        TunnelLabelBox.Text      = "Multi-Session RDP / VM";
    }

    private async void RequestTunnelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null) return;

        var targetHost = TunnelTargetHostBox.Text.Trim();
        var label      = TunnelLabelBox.Text.Trim();

        if (!int.TryParse(TunnelTargetPortBox.Text.Trim(), out int targetPort) || targetPort < 1 || targetPort > 65535)
        {
            TunnelStatusText.Text = "Target Port must be between 1 and 65535.";
            return;
        }
        if (!int.TryParse(TunnelLocalPortBox.Text.Trim(), out int localPort) || localPort < 1024 || localPort > 65535)
        {
            TunnelStatusText.Text = "Local Port must be between 1024 and 65535.";
            return;
        }
        if (string.IsNullOrWhiteSpace(targetHost))
        {
            TunnelStatusText.Text = "Enter a Target Host (e.g. 127.0.0.1 or 192.168.1.1).";
            return;
        }
        if (ActiveTunnels.Any(t => t.LocalPort == localPort))
        {
            TunnelStatusText.Text = $"Local port {localPort} is already in use by another tunnel.";
            return;
        }

        var tunnelId = Guid.NewGuid().ToString("D");
        var vm = new TunnelItemViewModel(tunnelId, label, targetHost, targetPort, localPort)
        {
            StatusLabel = "⏳ Waiting for explicit local approval on Host…",
            StatusColor = "#f9e2af",
            IsActive = false
        };
        ActiveTunnels.Insert(0, vm);
        UpdateTunnelsPlaceholder();
        TunnelStatusText.Text = $"Requested tunnel to {targetHost}:{targetPort} - awaiting approval on Host…";

        await _client.RequestTunnelAsync(tunnelId, targetHost, targetPort, localPort, label);
    }

    private void OnTunnelApprovalReceived(object? sender, TunnelApprovalMessage app)
    {
        Dispatcher.Invoke(() =>
        {
            var vm = ActiveTunnels.FirstOrDefault(t => string.Equals(t.TunnelId, app.TunnelId, StringComparison.OrdinalIgnoreCase));
            if (vm is null)
            {
                vm = new TunnelItemViewModel(app.TunnelId, "", app.TargetHost, app.TargetPort, app.LocalPort);
                ActiveTunnels.Insert(0, vm);
            }

            string? bindErr = null;
            if (Guid.TryParse(app.TunnelId, out var tid) &&
                _tunnelService.StartLocalListener(tid, app.LocalPort, out bindErr))
            {
                vm.IsActive = true;
                vm.StatusLabel = $"● ACTIVE - Ready at 127.0.0.1:{app.LocalPort}";
                vm.StatusColor = "#a6e3a1";
                TunnelStatusText.Text = $"Tunnel approved! Listening on 127.0.0.1:{app.LocalPort} → {app.TargetHost}:{app.TargetPort}";
            }
            else
            {
                vm.IsActive = false;
                vm.StatusLabel = $"Failed: {bindErr ?? "Could not bind local port"}";
                vm.StatusColor = "#f38ba8";
                TunnelStatusText.Text = vm.StatusLabel;
                _ = _client?.StopTunnelAsync(app.TunnelId, "Viewer failed to bind local port.");
            }
            UpdateTunnelsPlaceholder();
        });
    }

    private void OnTunnelDenialReceived(object? sender, TunnelDenialMessage denial)
    {
        Dispatcher.Invoke(() =>
        {
            var vm = ActiveTunnels.FirstOrDefault(t => string.Equals(t.TunnelId, denial.TunnelId, StringComparison.OrdinalIgnoreCase));
            if (vm is not null) ActiveTunnels.Remove(vm);
            UpdateTunnelsPlaceholder();
            TunnelStatusText.Text = $"Tunnel denied ({denial.TargetHost}:{denial.TargetPort}): {denial.Reason}";
        });
    }

    private void OnTunnelStopReceived(object? sender, TunnelStopMessage stop)
    {
        Dispatcher.Invoke(() =>
        {
            if (Guid.TryParse(stop.TunnelId, out var tid) && tid != Guid.Empty)
            {
                _tunnelService.StopTunnel(tid);
                var vm = ActiveTunnels.FirstOrDefault(t => string.Equals(t.TunnelId, stop.TunnelId, StringComparison.OrdinalIgnoreCase));
                if (vm is not null) ActiveTunnels.Remove(vm);
            }
            else
            {
                _tunnelService.StopAll();
                ActiveTunnels.Clear();
            }
            UpdateTunnelsPlaceholder();
            TunnelStatusText.Text = string.IsNullOrWhiteSpace(stop.Reason)
                ? (stop.RevokedByHost ? "Active tunnels were stopped by the local Host user." : "Tunnels stopped.")
                : stop.Reason;
        });
    }

    private void OnTunnelConnAckReceived(object? sender, TunnelConnAckMessage ack) =>
        _tunnelService.HandleConnAck(ack);

    private void OnTunnelConnDataReceived(object? sender, byte[] payload) =>
        _tunnelService.HandleConnData(payload);

    private void OnTunnelConnCloseReceived(object? sender, TunnelConnCloseMessage close) =>
        _tunnelService.HandleConnClose(close);

    private void OnTunnelErrorOccurred(Guid tunnelId, string error)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var idStr = tunnelId.ToString("D");
            var vm = ActiveTunnels.FirstOrDefault(t => string.Equals(t.TunnelId, idStr, StringComparison.OrdinalIgnoreCase));
            if (vm is not null)
            {
                vm.StatusLabel = $"⚠ {error}";
                vm.StatusColor = "#f9e2af";
            }
            TunnelStatusText.Text = error;
        }));
    }

    private void OnTunnelStatsUpdated(Guid tunnelId, int activeConns, long totalBytes)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var idStr = tunnelId.ToString("D");
            var vm = ActiveTunnels.FirstOrDefault(t => string.Equals(t.TunnelId, idStr, StringComparison.OrdinalIgnoreCase));
            if (vm is not null && vm.IsActive)
            {
                var sizeText = totalBytes >= 1024 * 1024
                    ? $"{totalBytes / (1024.0 * 1024.0):F2} MB"
                    : $"{totalBytes / 1024.0:F1} KB";
                vm.StatusLabel = $"● ACTIVE - 127.0.0.1:{vm.LocalPort} · {activeConns} active conn(s) · {sizeText}";
                vm.StatusColor = "#a6e3a1";
            }
        }));
    }

    private void TunnelOpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not TunnelItemViewModel vm || !vm.IsActive) return;
        try
        {
            var scheme = vm.TargetPort == 443 ? "https" : "http";
            Process.Start(new ProcessStartInfo($"{scheme}://127.0.0.1:{vm.LocalPort}") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            TunnelStatusText.Text = $"Could not open browser: {ex.Message}";
        }
    }

    private void TunnelLaunchRdp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not TunnelItemViewModel vm || !vm.IsActive) return;
        try
        {
            Process.Start(new ProcessStartInfo("mstsc.exe", $"/v:127.0.0.1:{vm.LocalPort}") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            TunnelStatusText.Text = $"Could not launch mstsc.exe: {ex.Message}";
        }
    }

    private async void TunnelStopItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not TunnelItemViewModel vm) return;
        if (Guid.TryParse(vm.TunnelId, out var tid))
            _tunnelService.StopTunnel(tid);
        ActiveTunnels.Remove(vm);
        UpdateTunnelsPlaceholder();
        TunnelStatusText.Text = $"Stopped tunnel {vm.EndpointSummary}.";
        if (_client is not null)
            await _client.StopTunnelAsync(vm.TunnelId, "Stopped by Viewer.");
    }

    private void ResetTunnelsUI(bool sendStopToHost)
    {
        if (sendStopToHost && _client is not null && ActiveTunnels.Count > 0)
            _ = _client.StopTunnelAsync("", "Remote session ended.");

        _tunnelService.StopAll();
        ActiveTunnels.Clear();
        UpdateTunnelsPlaceholder();
    }

    private void UpdateTunnelsPlaceholder()
    {
        if (NoTunnelsPlaceholder is not null)
            NoTunnelsPlaceholder.Visibility = ActiveTunnels.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- Consented Side-by-Side Web Workspace (Independent Browser Input via CDP) ----

    private async void WebWsLaunchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null) return;

        var rawUrl = WebWsUrlBox.Text?.Trim();
        var (ok, safeUrl, err) = WebWorkspaceProtocol.TryNormalizeSafeUrl(rawUrl);
        if (!ok)
        {
            WebWsStatusText.Text = err ?? "Only http:// and https:// URLs are allowed.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(_webWsId) && _webWsActive)
            await _client.StopWebWorkspaceAsync(_webWsId, "Restarting Web Workspace.");

        _webWsId = Guid.NewGuid().ToString("D");
        _webWsActive = false;
        _webWsInputEnabled = true;
        WebWsUrlBox.Text = safeUrl;
        WebWsPreviewImage.Source = null;
        WebWsPlaceholderOverlay.Visibility = Visibility.Visible;
        WebWsPlaceholderTitle.Text = "Waiting for Local Approval on Host…";
        WebWsPlaceholderSubtitle.Text = $"Requested side-by-side workspace at {safeUrl}. The local Host user must click Yes to open the visible browser window.";
        SetWebWorkspaceControls(pending: true, active: false, inputEnabled: true,
            statusText: $"Waiting for local Host user to approve Web Workspace ({safeUrl})…");

        await _client.RequestWebWorkspaceAsync(_webWsId, safeUrl);
    }

    private async void WebWsStopBtn_Click(object sender, RoutedEventArgs e)
    {
        // Synchronously kill tab state FIRST so no queued frames or late approvals can re-awake it
        var idToStop = _webWsId;
        ResetWebWorkspaceUI("Web Workspace stopped. Click 'Launch Workspace' or 'Go' to start again.", sendStopToHost: false);

        if (_client is not null && !string.IsNullOrWhiteSpace(idToStop))
            await _client.StopWebWorkspaceAsync(idToStop, "Stopped by Viewer.");
    }

    private async void WebWsGoBtn_Click(object sender, RoutedEventArgs e)
    {
        await NavigateOrLaunchWebWorkspaceAsync();
    }

    private async void WebWsUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await NavigateOrLaunchWebWorkspaceAsync();
        }
    }

    private async Task NavigateOrLaunchWebWorkspaceAsync()
    {
        if (_client is null || _activeSessionMachineId is null) return;

        if (!_webWsActive || string.IsNullOrWhiteSpace(_webWsId))
        {
            WebWsLaunchBtn_Click(this, new RoutedEventArgs());
            return;
        }

        var (ok, safeUrl, err) = WebWorkspaceProtocol.TryNormalizeSafeUrl(WebWsUrlBox.Text);
        if (!ok)
        {
            WebWsStatusText.Text = err ?? "Invalid URL.";
            return;
        }

        WebWsUrlBox.Text = safeUrl;
        await _client.SendWebWorkspaceCommandAsync(new WebWorkspaceCommandMessage(
            WebWorkspaceProtocol.ProtocolVersion, _webWsId, WebWorkspaceCommandKind.Navigate, Url: safeUrl));
        WebWsViewportHost.Focus();
    }

    private async void WebWsBackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || !_webWsActive || string.IsNullOrWhiteSpace(_webWsId)) return;
        await _client.SendWebWorkspaceCommandAsync(new WebWorkspaceCommandMessage(
            WebWorkspaceProtocol.ProtocolVersion, _webWsId, WebWorkspaceCommandKind.Back));
        WebWsViewportHost.Focus();
    }

    private async void WebWsForwardBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || !_webWsActive || string.IsNullOrWhiteSpace(_webWsId)) return;
        await _client.SendWebWorkspaceCommandAsync(new WebWorkspaceCommandMessage(
            WebWorkspaceProtocol.ProtocolVersion, _webWsId, WebWorkspaceCommandKind.Forward));
        WebWsViewportHost.Focus();
    }

    private async void WebWsReloadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || !_webWsActive || string.IsNullOrWhiteSpace(_webWsId)) return;
        await _client.SendWebWorkspaceCommandAsync(new WebWorkspaceCommandMessage(
            WebWorkspaceProtocol.ProtocolVersion, _webWsId, WebWorkspaceCommandKind.Reload));
        WebWsViewportHost.Focus();
    }

    private async void WebWsClearProfileBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || !_webWsActive || string.IsNullOrWhiteSpace(_webWsId)) return;
        WebWsStatusText.Text = "Clearing workspace cookies, cache & site data...";
        await _client.SendWebWorkspaceCommandAsync(new WebWorkspaceCommandMessage(
            WebWorkspaceProtocol.ProtocolVersion, _webWsId, WebWorkspaceCommandKind.ClearProfile));
    }

    private void OnWebWorkspaceApprovalReceived(object? sender, WebWorkspaceApprovalMessage app)
    {
        Dispatcher.Invoke(() =>
        {
            // Ignore late/stale approval if the user already clicked Stop Workspace
            if (string.IsNullOrWhiteSpace(_webWsId) ||
                !string.Equals(_webWsId, app.WorkspaceId, StringComparison.OrdinalIgnoreCase))
            {
                _ = _client?.StopWebWorkspaceAsync(app.WorkspaceId, "Cancelled by Viewer before start.");
                return;
            }

            _webWsId = app.WorkspaceId;
            _webWsActive = true;
            _webWsInputEnabled = true;
            _webWsViewportWidth = Math.Max(320, app.ViewportWidth);
            _webWsViewportHeight = Math.Max(240, app.ViewportHeight);
            _webWsFpsWindowUtc = DateTime.UtcNow;
            _webWsFramesInWindow = 0;

            if (!WebWsUrlBox.IsKeyboardFocusWithin && !string.IsNullOrWhiteSpace(app.CurrentUrl))
                WebWsUrlBox.Text = app.CurrentUrl;

            WebWsPlaceholderTitle.Text = "Connected - Loading Live Browser View...";
            WebWsPlaceholderSubtitle.Text = $"Side-by-side browser approved ({_webWsViewportWidth}x{_webWsViewportHeight}). Receiving live viewport frames...";
            WebWsFpsText.Text = $"{_webWsViewportWidth}x{_webWsViewportHeight} · Connecting...";

            SetWebWorkspaceControls(pending: false, active: true, inputEnabled: true,
                statusText: $"Approved! Side-by-side Web Workspace is live ({_webWsViewportWidth}x{_webWsViewportHeight}) - click viewport to interact independently.");
        });
    }

    private void OnWebWorkspaceDenialReceived(object? sender, WebWorkspaceDenialMessage denial)
    {
        Dispatcher.Invoke(() =>
        {
            _webWsId = null;
            _webWsActive = false;
            WebWsPreviewImage.Source = null;
            WebWsPlaceholderOverlay.Visibility = Visibility.Visible;
            WebWsPlaceholderTitle.Text = "Web Workspace Request Denied";
            WebWsPlaceholderSubtitle.Text = denial.Reason;
            SetWebWorkspaceControls(pending: false, active: false, inputEnabled: false,
                statusText: denial.Reason);
        });
    }

    private void OnWebWorkspaceStopReceived(object? sender, WebWorkspaceStopMessage stop)
    {
        Dispatcher.Invoke(() =>
        {
            var msg = string.IsNullOrWhiteSpace(stop.Reason)
                ? (stop.RevokedByHost ? "Web Workspace was closed by the local Host user." : "Web Workspace stopped.")
                : stop.Reason;
            ResetWebWorkspaceUI(msg, sendStopToHost: false);
        });
    }

    private void OnWebWorkspaceStatusReceived(object? sender, WebWorkspaceStatusMessage status)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_webWsActive || !string.Equals(_webWsId, status.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                return;

            _webWsInputEnabled = status.InputEnabled;
            if (status.ViewportWidth > 0 && status.ViewportHeight > 0)
            {
                _webWsViewportWidth = status.ViewportWidth;
                _webWsViewportHeight = status.ViewportHeight;
            }

            if (!WebWsUrlBox.IsKeyboardFocusWithin && !string.IsNullOrWhiteSpace(status.CurrentUrl))
                WebWsUrlBox.Text = status.CurrentUrl;

            SetWebWorkspaceControls(
                pending: false,
                active: status.IsActive,
                inputEnabled: status.InputEnabled,
                statusText: status.Message ?? (status.InputEnabled
                    ? $"Live - {status.CurrentUrl} (independent input active)"
                    : $"Input paused by Host user (View Only) - {status.CurrentUrl}"));
        });
    }

    private void OnWebWorkspaceFrameReceived(object? sender, byte[] payload)
    {
        if (!_webWsActive) return;
        if (!WebWorkspaceFrameCodec.TryUnpack(payload, out var wid, out int vw, out int vh, out var jpegSpan))
            return;
        if (!string.Equals(_webWsId, wid.ToString("D"), StringComparison.OrdinalIgnoreCase))
            return;

        var expectedId = wid.ToString("D");
        var jpegCopy = jpegSpan.ToArray();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_webWsActive || !string.Equals(_webWsId, expectedId, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                _webWsViewportWidth = vw;
                _webWsViewportHeight = vh;

                using var ms = new MemoryStream(jpegCopy);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                WebWsPreviewImage.Source = bmp;
                WebWsPlaceholderOverlay.Visibility = Visibility.Collapsed;

                _webWsFramesInWindow++;
                if (string.IsNullOrEmpty(WebWsFpsText.Text) || WebWsFpsText.Text.Contains("Connecting"))
                    WebWsFpsText.Text = $"{vw}x{vh} · Live";
                var elapsed = (DateTime.UtcNow - _webWsFpsWindowUtc).TotalSeconds;
                if (elapsed >= 1.5)
                {
                    var fps = _webWsFramesInWindow / elapsed;
                    WebWsFpsText.Text = $"{vw}x{vh} · {fps:F1} fps";
                    _webWsFramesInWindow = 0;
                    _webWsFpsWindowUtc = DateTime.UtcNow;
                }
            }
            catch { }
        }));
    }

    private void SetWebWorkspaceControls(bool pending, bool active, bool inputEnabled, string statusText)
    {
        WebWsLaunchBtn.IsEnabled = !pending && !active;
        WebWsStopBtn.IsEnabled = pending || active;
        WebWsBackBtn.IsEnabled = active && inputEnabled;
        WebWsForwardBtn.IsEnabled = active && inputEnabled;
        WebWsReloadBtn.IsEnabled = active;
        WebWsClearProfileBtn.IsEnabled = active && inputEnabled;
        WebWsStatusText.Text = statusText;

        if (active && inputEnabled)
        {
            WebWsModeBadge.Background = ColorBrush("#1f3a2e");
            WebWsModeBadgeText.Foreground = ColorBrush("#a6e3a1");
            WebWsModeBadgeText.Text = "LIVE · INDEPENDENT INPUT";
        }
        else if (active && !inputEnabled)
        {
            WebWsModeBadge.Background = ColorBrush("#243652");
            WebWsModeBadgeText.Foreground = ColorBrush("#89b4fa");
            WebWsModeBadgeText.Text = "PAUSED BY HOST (VIEW ONLY)";
        }
        else if (pending)
        {
            WebWsModeBadge.Background = ColorBrush("#3b321d");
            WebWsModeBadgeText.Foreground = ColorBrush("#f9e2af");
            WebWsModeBadgeText.Text = "PENDING HOST APPROVAL";
        }
        else
        {
            WebWsModeBadge.Background = ColorBrush("#313244");
            WebWsModeBadgeText.Foreground = ColorBrush("#a6adc8");
            WebWsModeBadgeText.Text = "IDLE";
            WebWsFpsText.Text = "";
        }
    }

    private void ResetWebWorkspaceUI(string reason, bool sendStopToHost)
    {
        if (sendStopToHost && _client is not null && !string.IsNullOrWhiteSpace(_webWsId) && _webWsActive)
            _ = _client.StopWebWorkspaceAsync(_webWsId, reason);

        _webWsId = null;
        _webWsActive = false;
        _webWsInputEnabled = true;
        WebWsPreviewImage.Source = null;
        WebWsCursorDot.Visibility = Visibility.Collapsed;
        WebWsPlaceholderOverlay.Visibility = Visibility.Visible;
        WebWsPlaceholderTitle.Text = "Side-by-Side Web Workspace";
        WebWsPlaceholderSubtitle.Text = reason;
        SetWebWorkspaceControls(pending: false, active: false, inputEnabled: false, statusText: reason);
    }

    private bool TryMapWebWsPointer(MouseEventArgs e, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (!_webWsActive || !_webWsInputEnabled || string.IsNullOrWhiteSpace(_webWsId)) return false;
        if (WebWsPreviewImage.Source is null || _webWsViewportWidth <= 0 || _webWsViewportHeight <= 0) return false;

        var pos = e.GetPosition(WebWsPreviewImage);
        if (!RemoteAdminTool.Viewer.RemoteDesktop.RemoteDesktopViewportMapper.TryMapPoint(
                pos.X, pos.Y,
                WebWsPreviewImage.ActualWidth, WebWsPreviewImage.ActualHeight,
                _webWsViewportWidth, _webWsViewportHeight,
                out int rx, out int ry))
        {
            return false;
        }

        x = rx;
        y = ry;
        return true;
    }

    private static int GetCdpModifiers()
    {
        int m = 0;
        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Alt) != 0) m |= 1;
        if ((mods & ModifierKeys.Control) != 0) m |= 2;
        if ((mods & ModifierKeys.Windows) != 0) m |= 4;
        if ((mods & ModifierKeys.Shift) != 0) m |= 8;
        return m;
    }

    private void WebWsPreviewImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_client is null || !TryMapWebWsPointer(e, out var x, out var y))
        {
            WebWsCursorDot.Visibility = Visibility.Collapsed;
            return;
        }

        var canvasPos = e.GetPosition(WebWsCursorCanvas);
        Canvas.SetLeft(WebWsCursorDot, canvasPos.X - 5);
        Canvas.SetTop(WebWsCursorDot, canvasPos.Y - 5);
        WebWsCursorDot.Visibility = Visibility.Visible;

        var now = DateTime.UtcNow;
        if ((now - _webWsLastMouseMoveUtc).TotalMilliseconds < 40) return;
        _webWsLastMouseMoveUtc = now;

        _ = _client.SendWebWorkspaceInputAsync(new WebWorkspaceInputMessage(
            WebWorkspaceProtocol.ProtocolVersion,
            _webWsId!,
            WebWorkspaceInputKind.MouseMove,
            X: x,
            Y: y,
            Modifiers: GetCdpModifiers()));
    }

    private void WebWsPreviewImage_MouseLeave(object sender, MouseEventArgs e)
    {
        WebWsCursorDot.Visibility = Visibility.Collapsed;
    }

    private void WebWsPreviewImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        WebWsViewportHost.Focus();
        Keyboard.Focus(WebWsViewportHost);

        if (_client is null || !TryMapWebWsPointer(e, out var x, out var y)) return;

        byte btn = e.ChangedButton switch
        {
            MouseButton.Right => 1,
            MouseButton.Middle => 2,
            _ => 0
        };

        _ = _client.SendWebWorkspaceInputAsync(new WebWorkspaceInputMessage(
            WebWorkspaceProtocol.ProtocolVersion,
            _webWsId!,
            WebWorkspaceInputKind.MouseDown,
            X: x,
            Y: y,
            Button: btn,
            ClickCount: Math.Clamp(e.ClickCount, 1, 3),
            Modifiers: GetCdpModifiers()));
    }

    private void WebWsPreviewImage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_client is null || !TryMapWebWsPointer(e, out var x, out var y)) return;

        byte btn = e.ChangedButton switch
        {
            MouseButton.Right => 1,
            MouseButton.Middle => 2,
            _ => 0
        };

        _ = _client.SendWebWorkspaceInputAsync(new WebWorkspaceInputMessage(
            WebWorkspaceProtocol.ProtocolVersion,
            _webWsId!,
            WebWorkspaceInputKind.MouseUp,
            X: x,
            Y: y,
            Button: btn,
            ClickCount: 1,
            Modifiers: GetCdpModifiers()));
    }

    private void WebWsPreviewImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_client is null || !TryMapWebWsPointer(e, out var x, out var y)) return;

        e.Handled = true;
        _ = _client.SendWebWorkspaceInputAsync(new WebWorkspaceInputMessage(
            WebWorkspaceProtocol.ProtocolVersion,
            _webWsId!,
            WebWorkspaceInputKind.MouseWheel,
            X: x,
            Y: y,
            DeltaX: 0,
            DeltaY: -e.Delta,
            Modifiers: GetCdpModifiers()));
    }

    private void WebWsViewport_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_client is null || !_webWsActive || !_webWsInputEnabled || string.IsNullOrWhiteSpace(_webWsId)) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        int mods = GetCdpModifiers();
        bool hasCtrlOrAlt = (mods & (1 | 2 | 4)) != 0;

        string? cdpKey = MapSpecialKeyToCdpKey(key);
        if (cdpKey is not null || hasCtrlOrAlt)
        {
            e.Handled = true;
            var keyName = cdpKey ?? (key >= Key.A && key <= Key.Z ? key.ToString().ToLowerInvariant() : key.ToString());
            _ = _client.SendWebWorkspaceInputAsync(new WebWorkspaceInputMessage(
                WebWorkspaceProtocol.ProtocolVersion,
                _webWsId!,
                WebWorkspaceInputKind.KeyDown,
                Modifiers: mods,
                VirtualKeyCode: vk,
                Key: keyName));

            if (key == Key.Space && !hasCtrlOrAlt)
            {
                _ = _client.SendWebWorkspaceInputAsync(new WebWorkspaceInputMessage(
                    WebWorkspaceProtocol.ProtocolVersion,
                    _webWsId!,
                    WebWorkspaceInputKind.TextInput,
                    Modifiers: mods,
                    Text: " "));
            }
        }
    }

    private void WebWsViewport_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_client is null || !_webWsActive || !_webWsInputEnabled || string.IsNullOrWhiteSpace(_webWsId)) return;
        if (string.IsNullOrEmpty(e.Text)) return;

        // Ignore control chars like \r or \b (already handled by PreviewKeyDown)
        if (e.Text.Length == 1 && char.IsControl(e.Text[0])) return;

        e.Handled = true;
        _ = _client.SendWebWorkspaceInputAsync(new WebWorkspaceInputMessage(
            WebWorkspaceProtocol.ProtocolVersion,
            _webWsId!,
            WebWorkspaceInputKind.TextInput,
            Modifiers: GetCdpModifiers(),
            Text: e.Text));
    }

    private void WebWsViewport_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_client is null || !_webWsActive || !_webWsInputEnabled || string.IsNullOrWhiteSpace(_webWsId)) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        string? cdpKey = MapSpecialKeyToCdpKey(key);
        int mods = GetCdpModifiers();
        bool hasCtrlOrAlt = (mods & (1 | 2 | 4)) != 0;

        if (cdpKey is not null || hasCtrlOrAlt)
        {
            e.Handled = true;
            _ = _client.SendWebWorkspaceInputAsync(new WebWorkspaceInputMessage(
                WebWorkspaceProtocol.ProtocolVersion,
                _webWsId!,
                WebWorkspaceInputKind.KeyUp,
                Modifiers: mods,
                VirtualKeyCode: vk,
                Key: cdpKey ?? key.ToString()));
        }
    }

    private static string? MapSpecialKeyToCdpKey(Key key) => key switch
    {
        Key.Enter => "Enter",
        Key.Back => "Backspace",
        Key.Tab => "Tab",
        Key.Escape => "Escape",
        Key.Delete => "Delete",
        Key.Insert => "Insert",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Left => "ArrowLeft",
        Key.Right => "ArrowRight",
        Key.Up => "ArrowUp",
        Key.Down => "ArrowDown",
        Key.Space => " ",
        Key.F1 => "F1",
        Key.F2 => "F2",
        Key.F3 => "F3",
        Key.F4 => "F4",
        Key.F5 => "F5",
        Key.F6 => "F6",
        Key.F7 => "F7",
        Key.F8 => "F8",
        Key.F9 => "F9",
        Key.F10 => "F10",
        Key.F11 => "F11",
        Key.F12 => "F12",
        _ => null
    };

    // ---- Consented Side-by-Side Child Desktop (Windows Child Session) ----

    private async void ChildDesktopLaunchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null) return;

        if (!string.IsNullOrWhiteSpace(_childDesktopSessionId) && _childDesktopActive)
            await _client.StopChildDesktopAsync(_childDesktopSessionId, "Restarting Child Desktop.");

        _childDesktopSessionId = Guid.NewGuid().ToString("D");
        _childDesktopActive = false;
        _childDesktopInputEnabled = true;
        _childDesktopWindowsSessionId = 0;
        ChildDesktopPreviewImage.Source = null;
        ChildDesktopCursorDot.Visibility = Visibility.Collapsed;
        ChildDesktopPlaceholderOverlay.Visibility = Visibility.Visible;
        ChildDesktopPlaceholderTitle.Text = "Waiting for Local Approval on Host...";
        ChildDesktopPlaceholderSubtitle.Text = "The local Host user must click Yes to launch the visible side-by-side Windows Child Desktop.";
        SetChildDesktopControls(pending: true, active: false, inputEnabled: true,
            statusText: "Waiting for local Host user to approve Child Desktop...");

        await _client.RequestChildDesktopAsync(_childDesktopSessionId, 1024, 720);
    }

    private async void ChildDesktopStopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not null && !string.IsNullOrWhiteSpace(_childDesktopSessionId))
            await _client.StopChildDesktopAsync(_childDesktopSessionId, "Stopped by Viewer.");

        ResetChildDesktopUI("Child Desktop stopped by Viewer.", sendStopToHost: false);
    }

    private void OnChildDesktopApprovalReceived(object? sender, ChildDesktopApprovalMessage app)
    {
        Dispatcher.Invoke(() =>
        {
            _childDesktopSessionId = app.SessionId;
            _childDesktopActive = true;
            _childDesktopInputEnabled = true;
            _childDesktopWindowsSessionId = app.ChildWindowsSessionId;
            _childDesktopWidth = Math.Max(640, app.Width);
            _childDesktopHeight = Math.Max(480, app.Height);
            _childDesktopFpsWindowUtc = DateTime.UtcNow;
            _childDesktopFramesInWindow = 0;

            ChildDesktopPlaceholderTitle.Text = $"Connected (Windows Session #{app.ChildWindowsSessionId}) - Loading Desktop...";
            ChildDesktopPlaceholderSubtitle.Text = "Receiving live frames from the independent Child Session...";
            ChildDesktopFpsText.Text = $"{_childDesktopWidth}x{_childDesktopHeight} · Connecting...";

            SetChildDesktopControls(pending: false, active: true, inputEnabled: true,
                statusText: $"Approved! Child Desktop active (Session #{app.ChildWindowsSessionId}, {_childDesktopWidth}x{_childDesktopHeight}) - click viewport to interact independently.");
        });
    }

    private void OnChildDesktopDenialReceived(object? sender, ChildDesktopDenialMessage denial)
    {
        Dispatcher.Invoke(() =>
        {
            _childDesktopSessionId = null;
            _childDesktopActive = false;
            ChildDesktopPreviewImage.Source = null;
            ChildDesktopCursorDot.Visibility = Visibility.Collapsed;
            ChildDesktopPlaceholderOverlay.Visibility = Visibility.Visible;
            ChildDesktopPlaceholderTitle.Text = "Child Desktop (Beta) Unavailable / Denied";
            var fallbackTip = denial.Reason.Contains("denied by", StringComparison.OrdinalIgnoreCase)
                ? ""
                : "\n\nFallback: Use Web Workspace (for independent browser apps) or Remote Desktop (for full native app control), which work on all Windows editions.";
            ChildDesktopPlaceholderSubtitle.Text = denial.Reason + fallbackTip;
            SetChildDesktopControls(pending: false, active: false, inputEnabled: false, statusText: denial.Reason);
        });
    }

    private void OnChildDesktopStopReceived(object? sender, ChildDesktopStopMessage stop)
    {
        Dispatcher.Invoke(() =>
        {
            var msg = string.IsNullOrWhiteSpace(stop.Reason)
                ? (stop.RevokedByHost ? "Child Desktop was closed by the local Host user." : "Child Desktop stopped.")
                : stop.Reason;
            ResetChildDesktopUI(msg, sendStopToHost: false);
        });
    }

    private void OnChildDesktopStatusReceived(object? sender, ChildDesktopStatusMessage status)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_childDesktopActive || !string.Equals(_childDesktopSessionId, status.SessionId, StringComparison.OrdinalIgnoreCase))
                return;

            _childDesktopInputEnabled = status.InputEnabled;
            if (status.ChildWindowsSessionId > 0) _childDesktopWindowsSessionId = status.ChildWindowsSessionId;
            if (status.Width > 0 && status.Height > 0)
            {
                _childDesktopWidth = status.Width;
                _childDesktopHeight = status.Height;
            }

            SetChildDesktopControls(
                pending: false,
                active: status.IsActive,
                inputEnabled: status.InputEnabled,
                statusText: status.Message ?? (status.InputEnabled
                    ? $"Child Desktop live (Session #{_childDesktopWindowsSessionId}) - independent native apps active"
                    : $"Input paused by Host user (View Only) - Session #{_childDesktopWindowsSessionId}"));
        });
    }

    private void OnChildDesktopFrameReceived(object? sender, byte[] payload)
    {
        if (!_childDesktopActive) return;
        if (!ChildDesktopFrameCodec.TryUnpack(payload, out var sid, out int w, out int h, out var jpegSpan))
            return;
        if (!string.Equals(_childDesktopSessionId, sid.ToString("D"), StringComparison.OrdinalIgnoreCase))
            return;

        var jpegCopy = jpegSpan.ToArray();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_childDesktopActive) return;
            try
            {
                _childDesktopWidth = w;
                _childDesktopHeight = h;

                using var ms = new MemoryStream(jpegCopy);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                ChildDesktopPreviewImage.Source = bmp;
                ChildDesktopPlaceholderOverlay.Visibility = Visibility.Collapsed;

                _childDesktopFramesInWindow++;
                if (string.IsNullOrEmpty(ChildDesktopFpsText.Text) || ChildDesktopFpsText.Text.Contains("Connecting"))
                    ChildDesktopFpsText.Text = $"{w}x{h} · Live";
                var elapsed = (DateTime.UtcNow - _childDesktopFpsWindowUtc).TotalSeconds;
                if (elapsed >= 1.5)
                {
                    var fps = _childDesktopFramesInWindow / elapsed;
                    ChildDesktopFpsText.Text = $"{w}x{h} · {fps:F1} fps";
                    _childDesktopFramesInWindow = 0;
                    _childDesktopFpsWindowUtc = DateTime.UtcNow;
                }
            }
            catch { }
        }));
    }

    private void SetChildDesktopControls(bool pending, bool active, bool inputEnabled, string statusText)
    {
        ChildDesktopLaunchBtn.IsEnabled = !pending && !active;
        ChildDesktopStopBtn.IsEnabled = pending || active;
        ChildDesktopStatusText.Text = statusText;

        if (active && inputEnabled)
        {
            ChildDesktopModeBadge.Background = ColorBrush("#1f3a2e");
            ChildDesktopModeBadgeText.Foreground = ColorBrush("#a6e3a1");
            ChildDesktopModeBadgeText.Text = $"LIVE · SESSION #{_childDesktopWindowsSessionId}";
        }
        else if (active && !inputEnabled)
        {
            ChildDesktopModeBadge.Background = ColorBrush("#243652");
            ChildDesktopModeBadgeText.Foreground = ColorBrush("#89b4fa");
            ChildDesktopModeBadgeText.Text = "PAUSED BY HOST (VIEW ONLY)";
        }
        else if (pending)
        {
            ChildDesktopModeBadge.Background = ColorBrush("#3b321d");
            ChildDesktopModeBadgeText.Foreground = ColorBrush("#f9e2af");
            ChildDesktopModeBadgeText.Text = "PENDING HOST APPROVAL";
        }
        else
        {
            ChildDesktopModeBadge.Background = ColorBrush("#313244");
            ChildDesktopModeBadgeText.Foreground = ColorBrush("#a6adc8");
            ChildDesktopModeBadgeText.Text = "IDLE";
            ChildDesktopFpsText.Text = "";
        }
    }

    private void ResetChildDesktopUI(string reason, bool sendStopToHost)
    {
        if (sendStopToHost && _client is not null && !string.IsNullOrWhiteSpace(_childDesktopSessionId) && _childDesktopActive)
            _ = _client.StopChildDesktopAsync(_childDesktopSessionId, reason);

        _childDesktopSessionId = null;
        _childDesktopActive = false;
        _childDesktopInputEnabled = true;
        _childDesktopWindowsSessionId = 0;
        ChildDesktopPreviewImage.Source = null;
        ChildDesktopCursorDot.Visibility = Visibility.Collapsed;
        ChildDesktopPlaceholderOverlay.Visibility = Visibility.Visible;
        ChildDesktopPlaceholderTitle.Text = "Side-by-Side Child Desktop (Beta)";
        ChildDesktopPlaceholderSubtitle.Text = reason;
        SetChildDesktopControls(pending: false, active: false, inputEnabled: false, statusText: reason);
    }

    private bool TryMapChildDesktopPointer(MouseEventArgs e, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (!_childDesktopActive || !_childDesktopInputEnabled || string.IsNullOrWhiteSpace(_childDesktopSessionId)) return false;
        if (ChildDesktopPreviewImage.Source is null || _childDesktopWidth <= 0 || _childDesktopHeight <= 0) return false;

        var pos = e.GetPosition(ChildDesktopPreviewImage);
        return RemoteAdminTool.Viewer.RemoteDesktop.RemoteDesktopViewportMapper.TryMapPoint(
            pos.X, pos.Y,
            ChildDesktopPreviewImage.ActualWidth, ChildDesktopPreviewImage.ActualHeight,
            _childDesktopWidth, _childDesktopHeight,
            out x, out y);
    }

    private void ChildDesktopPreviewImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_client is null || !TryMapChildDesktopPointer(e, out var x, out var y))
        {
            ChildDesktopCursorDot.Visibility = Visibility.Collapsed;
            return;
        }

        var canvasPos = e.GetPosition(ChildDesktopCursorCanvas);
        Canvas.SetLeft(ChildDesktopCursorDot, canvasPos.X - 5);
        Canvas.SetTop(ChildDesktopCursorDot, canvasPos.Y - 5);
        ChildDesktopCursorDot.Visibility = Visibility.Visible;

        var now = DateTime.UtcNow;
        if ((now - _childDesktopLastMouseMoveUtc).TotalMilliseconds < 33) return;
        _childDesktopLastMouseMoveUtc = now;

        _ = _client.SendChildDesktopInputAsync(new ChildDesktopInputMessage(
            ChildDesktopProtocol.ProtocolVersion,
            _childDesktopSessionId!,
            ChildDesktopInputKind.MouseMove,
            X: x,
            Y: y));
    }

    private void ChildDesktopPreviewImage_MouseLeave(object sender, MouseEventArgs e)
    {
        ChildDesktopCursorDot.Visibility = Visibility.Collapsed;
    }

    private void ChildDesktopPreviewImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        ChildDesktopViewportHost.Focus();
        Keyboard.Focus(ChildDesktopViewportHost);

        if (_client is null || !TryMapChildDesktopPointer(e, out var x, out var y)) return;

        byte btn = e.ChangedButton switch
        {
            MouseButton.Right => 1,
            MouseButton.Middle => 2,
            _ => 0
        };

        _ = _client.SendChildDesktopInputAsync(new ChildDesktopInputMessage(
            ChildDesktopProtocol.ProtocolVersion,
            _childDesktopSessionId!,
            ChildDesktopInputKind.MouseDown,
            X: x,
            Y: y,
            Button: btn));
    }

    private void ChildDesktopPreviewImage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_client is null || !TryMapChildDesktopPointer(e, out var x, out var y)) return;

        byte btn = e.ChangedButton switch
        {
            MouseButton.Right => 1,
            MouseButton.Middle => 2,
            _ => 0
        };

        _ = _client.SendChildDesktopInputAsync(new ChildDesktopInputMessage(
            ChildDesktopProtocol.ProtocolVersion,
            _childDesktopSessionId!,
            ChildDesktopInputKind.MouseUp,
            X: x,
            Y: y,
            Button: btn));
    }

    private void ChildDesktopPreviewImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_client is null || !TryMapChildDesktopPointer(e, out var x, out var y)) return;

        e.Handled = true;
        _ = _client.SendChildDesktopInputAsync(new ChildDesktopInputMessage(
            ChildDesktopProtocol.ProtocolVersion,
            _childDesktopSessionId!,
            ChildDesktopInputKind.MouseWheel,
            X: x,
            Y: y,
            DeltaY: e.Delta));
    }

    private void ChildDesktopViewport_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_client is null || !_childDesktopActive || !_childDesktopInputEnabled || string.IsNullOrWhiteSpace(_childDesktopSessionId)) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;

        e.Handled = true;
        _ = _client.SendChildDesktopInputAsync(new ChildDesktopInputMessage(
            ChildDesktopProtocol.ProtocolVersion,
            _childDesktopSessionId!,
            ChildDesktopInputKind.KeyDown,
            VirtualKeyCode: vk));
    }

    private void ChildDesktopViewport_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_client is null || !_childDesktopActive || !_childDesktopInputEnabled || string.IsNullOrWhiteSpace(_childDesktopSessionId)) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;

        e.Handled = true;
        _ = _client.SendChildDesktopInputAsync(new ChildDesktopInputMessage(
            ChildDesktopProtocol.ProtocolVersion,
            _childDesktopSessionId!,
            ChildDesktopInputKind.KeyUp,
            VirtualKeyCode: vk));
    }

    // ---- Monitor selector ----

    private void OnMonitorListReceived(object? sender, MonitorInfoData[] monitors)
    {
        Dispatcher.Invoke(() =>
        {
            _suppressMonitorSelectionChanged = true;
            try
            {
                MonitorSelector.Items.Clear();
                RdMonitorSelector.Items.Clear();
                foreach (var mon in monitors)
                {
                    var label = $"{mon.Name} ({mon.Width}x{mon.Height}){(mon.IsPrimary ? " *" : "")}";
                    MonitorSelector.Items.Add(new MonitorComboItem(mon.Index, label));
                    RdMonitorSelector.Items.Add(new MonitorComboItem(mon.Index, label));
                }
                if (MonitorSelector.Items.Count > 0)
                {
                    MonitorSelector.SelectedIndex = 0;
                    MonitorSelector.Visibility = Visibility.Visible;
                }
                if (RdMonitorSelector.Items.Count > 0)
                {
                    _suppressRdMonitorSelection = true;
                    try
                    {
                        RdMonitorSelector.SelectedIndex = 0;
                        RdMonitorSelector.Visibility = Visibility.Visible;
                    }
                    finally { _suppressRdMonitorSelection = false; }
                }
            }
            finally
            {
                _suppressMonitorSelectionChanged = false;
            }
        });
    }

    private async void MonitorSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMonitorSelectionChanged) return;
        if (_client is null || MonitorSelector.SelectedItem is not MonitorComboItem item) return;
        await _client.SelectMonitorAsync(item.Index);
    }

    // ---- Node list ----

    private string? _pendingConnectMachineId;
    private CancellationTokenSource? _connectTimeoutCts;

    private void CancelPendingConnect()
    {
        _connectTimeoutCts?.Cancel();
        _connectTimeoutCts?.Dispose();
        _connectTimeoutCts = null;
        _pendingConnectMachineId = null;
        ConnectingOverlay.Visibility = Visibility.Collapsed;
        NodeList.SelectedIndex = -1;
    }

    private void CancelConnectBtn_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingConnect();
    }

    private async void NodeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ignoreNextNodeSelection)
        {
            _ignoreNextNodeSelection = false;
            NodeList.SelectedIndex = -1;
            return;
        }
        if (_client is null || NodeList.SelectedItem is not NodeViewModel selectedNode) return;
        if (!selectedNode.IsOnline)
        {
            NodeList.SelectedIndex = -1;
            MessageBox.Show(
                $"'{selectedNode.MachineName}' is currently offline.\n\nIt will automatically turn green (Online) as soon as the host PC powers on and connects to the Relay.",
                "Host Offline",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _connectTimeoutCts?.Cancel();
        _connectTimeoutCts?.Dispose();
        var cts = new CancellationTokenSource();
        _connectTimeoutCts = cts;
        _pendingConnectMachineId = selectedNode.MachineId;

        ConnectingLabel.Text         = $"Connecting to {selectedNode.MachineName}...";
        ConnectingOverlay.Visibility = Visibility.Visible;
        await _client.ConnectToHostAsync(selectedNode.MachineId);

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(12), cts.Token);
            if (_pendingConnectMachineId == selectedNode.MachineId && _activeSessionMachineId != selectedNode.MachineId)
            {
                CancelPendingConnect();
                _ = _client.RequestHostListAsync();
                MessageBox.Show(
                    $"Could not connect to '{selectedNode.MachineName}' (host did not respond within 12 seconds).\n\nRefreshing node status...",
                    "Connection Timed Out",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not null) await _client.RequestHostListAsync();
    }

    private async void DisconnectSessionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not null && _activeSessionMachineId is not null)
        {
            var endedMachineId = _activeSessionMachineId;
            await _client.DisconnectFromHostAsync(endedMachineId);
            EndSessionUI(endedMachineId);
        }
    }

    private async void StopHostButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null) return;

        var res = MessageBox.Show(
            "Are you sure you want to permanently stop this remote Host?\n\n" +
            "• The Watchdog scheduled task will be deleted.\n" +
            "• Auto-start on boot will be removed.\n" +
            "• The Host process will terminate immediately.\n\n" +
            "It will NOT restart automatically.",
            "Permanently Stop Host",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (res == MessageBoxResult.Yes)
        {
            var endedMachineId = _activeSessionMachineId;
            await _client.StopHostPermanentlyAsync();
            MessageBox.Show(
                "Stop command sent to Host.\n\nThe Host process is terminating and its watchdog auto-restart task has been removed.",
                "Host Stopped",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            await _client.DisconnectFromHostAsync(endedMachineId);
            EndSessionUI(endedMachineId);
        }
    }

    private void EndSessionUI(string? disconnectedMachineId = null)
    {
        var prevMachineId = disconnectedMachineId ?? _activeSessionMachineId;
        _ = _client?.StopCameraAsync();
        _lastCameraSnapshot = null;
        CameraPreviewImage.Source = null;
        CameraPreviewPlaceholder.Visibility = Visibility.Visible;
        CameraStatusText.Text = "Idle";
        CameraFpsText.Text = "";
        CameraDeviceSelector.Items.Clear();
        CameraFormatSelector.Items.Clear();
        CameraPanel.Visibility = Visibility.Collapsed;
        ResetRemoteDesktopUI("Remote session disconnected.", sendStopToHost: true);
        ResetTunnelsUI(sendStopToHost: true);
        ResetWebWorkspaceUI("Remote session disconnected.", sendStopToHost: true);
        ResetChildDesktopUI("Remote session disconnected.", sendStopToHost: true);
        RdMonitorSelector.Items.Clear();
        RdMonitorSelector.Visibility = Visibility.Collapsed;
        RemoteDesktopPanel.Visibility = Visibility.Collapsed;
        TunnelsPanel.Visibility = Visibility.Collapsed;
        WebWorkspacePanel.Visibility = Visibility.Collapsed;
        ChildDesktopPanel.Visibility = Visibility.Collapsed;
        _activeSessionMachineId = null;
        SetSidebarCollapsed(false);
        _remoteWidth = 0;
        _remoteHeight = 0;
        SessionHostName.Text = "";
        RemoteScreenImage.Source = null;
        CursorDot.Visibility = Visibility.Collapsed;

        ConnectingOverlay.Visibility    = Visibility.Collapsed;
        SessionToolbar.Visibility       = Visibility.Collapsed;
        NoSessionPlaceholder.Visibility = Visibility.Visible;

        MonitorSelector.Visibility = Visibility.Collapsed;
        MonitorSelector.Items.Clear();

        ScreenTab.Visibility    = Visibility.Collapsed;
        ConsolePanel.Visibility = Visibility.Collapsed;
        FilesPanel.Visibility   = Visibility.Collapsed;
        DevicePanel.Visibility  = Visibility.Collapsed;
        MonitorPanel.Visibility = Visibility.Collapsed;

        ConsoleOutput.Document.Blocks.Clear();
        ConsoleInput?.Clear();
        AdminBadge.Visibility = Visibility.Collapsed;
        ElevateHostBtn.Visibility = Visibility.Collapsed;
        RemoteFiles.Clear();

        // Clear Device Info display
        DevMachineName.Text  = "";
        DevUsername.Text     = "";
        DevOsVersion.Text    = "";
        DevOsBuild.Text      = "";
        DevUptime.Text       = "";
        DevCpu.Text          = "";
        DevCores.Text        = "";
        DevRam.Text          = "";
        DevSystemDrive.Text  = "";
        DevDriveFree.Text    = "";
        DevDriveTotal.Text   = "";
        DevIpAddresses.Text  = "";

        // Reset monitor data
        _monitorViewModel = new MonitorViewModel();
        MonitorPanel.DataContext = _monitorViewModel;
        if (ControlInputCheckBox is not null) ControlInputCheckBox.IsChecked = false;

        // Reset tab highlights to Screen as default
        var buttons = new[] { TabScreenBtn, TabConsoleBtn, TabFilesBtn, TabDeviceBtn, TabMonitorBtn, TabCameraBtn };
        for (int i = 0; i < buttons.Length; i++)
        {
            buttons[i].Background = i == 0 ? ColorBrush("#89b4fa") : ColorBrush("Transparent");
            buttons[i].Foreground = i == 0 ? ColorBrush("#1e1e2e") : ColorBrush("#cdd6f4");
            buttons[i].FontWeight = i == 0 ? FontWeights.SemiBold : FontWeights.Normal;
        }

        // Clear connected state and selection in node list so the node can be re-selected immediately
        NodeList.SelectedIndex = -1;
        foreach (var n in Nodes)
        {
            if (n.MachineId == prevMachineId && n.IsOnline)
                n.WasSessionDisconnected = true;
            n.IsConnected = false;
        }
    }

    // ---- Session tab switching ----

    private void TabScreenBtn_Click(object sender, RoutedEventArgs e)  => SetSessionTab(0);
    private void TabConsoleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(1);
        if (_client is not null && ConsoleOutput.Document.Blocks.Count == 0)
        {
            var shellType = ShellTypeCombo.SelectedIndex == 1 ? "cmd" : "powershell";
            _ = _client.SendShellInputAsync($"##SHELL_TYPE:{shellType}");
        }
        FocusConsoleInput();
    }
    private void TabFilesBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(2);
        _ = _client?.RequestDirectoryAsync(_currentRemotePath);
    }
    private void TabDeviceBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(3);
        _ = _client?.RequestDeviceInfoAsync();
    }
    private void TabMonitorBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(4);
        _ = _client?.RequestDeviceInfoAsync();
        _ = _client?.SendStatsRequestAsync(true);
    }
    private void TabCameraBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(5);
        _ = _client?.RequestCameraListAsync();
        CameraStatusText.Text = "Loading cameras…";
    }
    private void TabRemoteDesktopBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(6);
    }
    private void TabTunnelsBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(7);
    }
    private void TabWebWorkspaceBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(8);
    }
    private void TabChildDesktopBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSessionTab(9);
    }

    private void SetSessionTab(int tab)
    {
        ScreenTab.Visibility          = tab == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConsolePanel.Visibility       = tab == 1 ? Visibility.Visible : Visibility.Collapsed;
        FilesPanel.Visibility         = tab == 2 ? Visibility.Visible : Visibility.Collapsed;
        DevicePanel.Visibility        = tab == 3 ? Visibility.Visible : Visibility.Collapsed;
        MonitorPanel.Visibility       = tab == 4 ? Visibility.Visible : Visibility.Collapsed;
        CameraPanel.Visibility        = tab == 5 ? Visibility.Visible : Visibility.Collapsed;
        RemoteDesktopPanel.Visibility = tab == 6 ? Visibility.Visible : Visibility.Collapsed;
        TunnelsPanel.Visibility       = tab == 7 ? Visibility.Visible : Visibility.Collapsed;
        WebWorkspacePanel.Visibility  = tab == 8 ? Visibility.Visible : Visibility.Collapsed;
        ChildDesktopPanel.Visibility  = tab == 9 ? Visibility.Visible : Visibility.Collapsed;

        // Camera is stopped immediately when leaving its tab, revoking Host-side permission.
        if (tab != 5)
        {
            _ = _client?.StopCameraAsync();
            CameraPreviewImage.Source = null;
            CameraPreviewPlaceholder.Visibility = Visibility.Visible;
            CameraFpsText.Text = "";
            CameraStatusText.Text = "Idle";
        }

        // Stop stats when leaving monitor tab
        if (tab != 4) _ = _client?.SendStatsRequestAsync(false);

        // Stream screen frames only when on the Screen tab (tab == 0) so Terminal, Files, Remote Desktop, and Tunnels have 100% dedicated bandwidth
        if (tab == 0)
        {
            var monIdx = MonitorSelector?.SelectedItem is MonitorComboItem item ? item.Index : 0;
            _ = _client?.SelectMonitorAsync(monIdx);
        }
        else
        {
            _ = _client?.SelectMonitorAsync(-99);
        }

        // Update tab button highlight
        var buttons = new[] { TabScreenBtn, TabConsoleBtn, TabFilesBtn, TabDeviceBtn, TabMonitorBtn, TabCameraBtn, TabRemoteDesktopBtn, TabTunnelsBtn, TabWebWorkspaceBtn, TabChildDesktopBtn };
        for (int i = 0; i < buttons.Length; i++)
        {
            bool active = i == tab;
            buttons[i].Background  = active ? ColorBrush("#89b4fa") : ColorBrush("Transparent");
            buttons[i].Foreground  = active ? ColorBrush("#1e1e2e") : ColorBrush("#cdd6f4");
            buttons[i].FontWeight  = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        if (tab == 1)
        {
            if (ConsolePromptLabel is not null && ShellTypeCombo is not null)
                ConsolePromptLabel.Text = ShellTypeCombo.SelectedIndex == 1 ? "CMD> " : "PS> ";
            FocusConsoleInput();
        }
    }

    // ---- Terminal (Direct-Typing Interactive Console) ----

    private void FocusConsoleInput()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (ConsoleInput is null) return;
            ConsoleInput.Focus();
            Keyboard.Focus(ConsoleInput);
            ConsoleInput.CaretIndex = ConsoleInput.Text.Length;
            TerminalScroller?.ScrollToBottom();
        });
    }

    private void TerminalSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ConsoleOutput.Selection.IsEmpty)
            FocusConsoleInput();
    }

    private void ConsoleOutput_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (ConsoleOutput.Selection.IsEmpty)
                FocusConsoleInput();
        });
    }

    private void ConsoleOutput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            (e.Key == Key.C || e.Key == Key.A))
        {
            return;
        }

        FocusConsoleInput();
    }

    private void OnShellStarted(object? sender, EventArgs e)
        => Dispatcher.Invoke(() => FocusConsoleInput());

    private void OnShellEnded(object? sender, EventArgs e)
        => Dispatcher.Invoke(() => AppendTerminalText("[Shell ended]", isError: true));

    private string _lastSentConsoleCmd = "";

    private void OnShellOutputReceived(object? sender, ShellOutputMessage msg)
        => Dispatcher.Invoke(() =>
        {
            var trimmed = msg.Text.Trim();
            if (!msg.IsError)
            {
                // Suppress PowerShell's echoed prompt line ("PS C:\...> <command>")
                if (trimmed.StartsWith("PS ") && trimmed.Contains("> "))
                {
                    var afterPrompt = trimmed[(trimmed.IndexOf("> ") + 2)..].Trim();
                    if (string.IsNullOrEmpty(afterPrompt) ||
                        afterPrompt == "function prompt { \"\" }" ||
                        string.Equals(afterPrompt, _lastSentConsoleCmd, StringComparison.Ordinal))
                    {
                        _lastSentConsoleCmd = "";
                        return;
                    }
                }

                // Suppress raw echoed command line
                if (!string.IsNullOrEmpty(_lastSentConsoleCmd) &&
                    string.Equals(trimmed, _lastSentConsoleCmd, StringComparison.Ordinal))
                {
                    _lastSentConsoleCmd = "";
                    return;
                }
            }

            if (msg.Text.Contains("[ADMINISTRATOR", StringComparison.OrdinalIgnoreCase))
            {
                AdminBadge.Visibility = Visibility.Visible;
                AdminBadgeText.Text = "🛡️ ADMINISTRATOR";
                AdminBadge.Background = ColorBrush("#a6e3a1");
                AdminBadgeText.Foreground = ColorBrush("#1e1e2e");
                ElevateHostBtn.Visibility = Visibility.Collapsed;
            }
            else if (msg.Text.Contains("[STANDARD USER", StringComparison.OrdinalIgnoreCase))
            {
                AdminBadge.Visibility = Visibility.Visible;
                AdminBadgeText.Text = "⚠️ STANDARD USER";
                AdminBadge.Background = ColorBrush("#f9e2af");
                AdminBadgeText.Foreground = ColorBrush("#1e1e2e");
                ElevateHostBtn.Visibility = Visibility.Visible;
            }

            AppendTerminalText(msg.Text, msg.IsError);
        });

    private async void ElevateHostBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        var res = MessageBox.Show(
            "This will relaunch the remote Host process with Administrator privileges (via Windows UAC).\n\nProceed?",
            "Elevate Host to Administrator", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res == MessageBoxResult.Yes)
        {
            AppendTerminalText("[Requesting remote host elevation to Administrator...]", isError: false, customColor: "#f9e2af");
            await _client.ElevateHostAsync();
        }
        FocusConsoleInput();
    }

    private void AppendTerminalText(string text, bool isError, string? customColor = null)
    {
        var clean = text.TrimEnd('\r', '\n');
        var color = customColor ?? (isError ? "#f38ba8" : "#cdd6f4");
        AppendRichText(ConsoleOutput, clean, color);
        TerminalScroller?.ScrollToBottom();
    }

    private static void AppendRichText(RichTextBox rtb, string text, string colorHex)
    {
        var para = new Paragraph(new Run(text))
        {
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex)),
            Margin     = new Thickness(0),
            FontFamily = new FontFamily("Consolas"),
            FontSize   = 13
        };
        rtb.Document.Blocks.Add(para);
    }

    private async void ConsoleInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await SendConsoleCommandAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ConsoleInput.Clear();
            _historyIndex = -1;
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            if (_consoleHistory.Count > 0)
            {
                _historyIndex = Math.Min(_historyIndex + 1, _consoleHistory.Count - 1);
                ConsoleInput.Text = _consoleHistory[_consoleHistory.Count - 1 - _historyIndex];
                ConsoleInput.CaretIndex = ConsoleInput.Text.Length;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            if (_historyIndex > 0)
            {
                _historyIndex--;
                ConsoleInput.Text = _consoleHistory[_consoleHistory.Count - 1 - _historyIndex];
                ConsoleInput.CaretIndex = ConsoleInput.Text.Length;
            }
            else
            {
                _historyIndex = -1;
                ConsoleInput.Clear();
            }
            e.Handled = true;
        }
    }

    private async Task SendConsoleCommandAsync()
    {
        if (_client is null) return;
        var raw = ConsoleInput.Text;
        ConsoleInput.Clear();
        _historyIndex = -1;

        var isCmd = ShellTypeCombo.SelectedIndex == 1;
        var prompt = isCmd ? "CMD> " : "PS> ";

        if (string.IsNullOrWhiteSpace(raw))
        {
            AppendTerminalText(prompt, isError: false, customColor: "#a6e3a1");
            return;
        }

        var cmd = raw.Trim();
        _consoleHistory.Add(cmd);

        if (cmd.Equals("cls", StringComparison.OrdinalIgnoreCase) ||
            cmd.Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            ConsoleOutput.Document.Blocks.Clear();
            FocusConsoleInput();
            return;
        }

        _lastSentConsoleCmd = cmd;
        AppendTerminalText($"{prompt}{cmd}", isError: false, customColor: "#a6e3a1");
        await _client.SendShellInputAsync(cmd);
    }

    private void ConsoleClearBtn_Click(object sender, RoutedEventArgs e)
    {
        ConsoleOutput.Document.Blocks.Clear();
        FocusConsoleInput();
    }

    private async void ShellTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var isCmd = ShellTypeCombo?.SelectedIndex == 1;
        if (ConsolePromptLabel is not null)
            ConsolePromptLabel.Text = isCmd ? "CMD> " : "PS> ";

        if (_client is null) return;
        var shellType = isCmd ? "cmd" : "powershell";
        await _client.SendShellInputAsync($"##SHELL_TYPE:{shellType}");
        FocusConsoleInput();
    }

    // ---- File Manager ----

    private void QuickDriveRoot_Click(object sender, RoutedEventArgs e) => _ = _client?.RequestDirectoryAsync("\\");
    private void QuickDriveC_Click(object sender, RoutedEventArgs e)    => _ = _client?.RequestDirectoryAsync("C:\\");
    private void QuickDesktop_Click(object sender, RoutedEventArgs e)   => _ = _client?.RequestDirectoryAsync("%DESKTOP%");
    private void QuickDownloads_Click(object sender, RoutedEventArgs e) => _ = _client?.RequestDirectoryAsync("%DOWNLOADS%");
    private void QuickDocuments_Click(object sender, RoutedEventArgs e) => _ = _client?.RequestDirectoryAsync("%DOCUMENTS%");
    private void QuickTemp_Click(object sender, RoutedEventArgs e)      => _ = _client?.RequestDirectoryAsync("%TEMP%");
    private void RemotePathRefreshBtn_Click(object sender, RoutedEventArgs e) => _ = _client?.RequestDirectoryAsync(_currentRemotePath);

    private void OnDirectoryListReceived(object? sender, DirectoryListResponseMessage resp)
    {
        Dispatcher.Invoke(() =>
        {
            RemoteFiles.Clear();
            RemotePathBox.Text = resp.Path;
            _currentRemotePath = resp.Path;

            if (!string.IsNullOrEmpty(resp.Error))
            {
                MessageBox.Show($"Cannot open directory:\n{resp.Error}", "File Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Add ".." up entry unless we're at root
            if (resp.Path != "\\")
                RemoteFiles.Add(new RemoteFileEntry { Icon = "📁", Name = "..", FullPath = "..", IsDirectory = true, TypeLabel = "Folder", SizeLabel = "", LastModified = "" });

            foreach (var entry in resp.Entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name))
            {
                RemoteFiles.Add(new RemoteFileEntry
                {
                    Icon         = GetFileIcon(entry.Name, entry.IsDirectory),
                    Name         = entry.Name,
                    FullPath     = entry.FullPath,
                    IsDirectory  = entry.IsDirectory,
                    TypeLabel    = entry.IsDirectory ? "Folder" : Path.GetExtension(entry.Name).TrimStart('.').ToUpper(),
                    SizeLabel    = entry.IsDirectory ? "" : FormatSize(entry.SizeBytes),
                    LastModified = entry.LastModified == DateTime.MinValue ? "" : entry.LastModified.ToString("yyyy-MM-dd HH:mm")
                });
            }
        });
    }

    private static string GetFileIcon(string name, bool isDir)
    {
        if (isDir) return "📁";
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext switch
        {
            ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" or ".vbs" => "⚙️",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".iso" => "📦",
            ".txt" or ".log" or ".md" or ".ini" or ".cfg" or ".json" or ".xml" or ".csv" => "📄",
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".ico" => "🖼️",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".mp3" or ".wav" => "🎵",
            _ => "📄"
        };
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1_048_576) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1_073_741_824) return $"{bytes / 1_048_576.0:F1} MB";
        return $"{bytes / 1_073_741_824.0:F1} GB";
    }

    private void RemoteFileList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RemoteFileList.SelectedItem is not RemoteFileEntry entry) return;
        if (!entry.IsDirectory) return;

        if (entry.Name == "..")
        {
            // Navigate up
            var parent = Path.GetDirectoryName(_currentRemotePath.TrimEnd('\\'));
            _currentRemotePath = string.IsNullOrEmpty(parent) ? "\\" : parent;
        }
        else
        {
            _currentRemotePath = entry.FullPath;
        }
        _ = _client?.RequestDirectoryAsync(_currentRemotePath);
    }

    private void RemotePathGoBtn_Click(object sender, RoutedEventArgs e)
        => _ = _client?.RequestDirectoryAsync(RemotePathBox.Text);

    private void RemotePathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = _client?.RequestDirectoryAsync(RemotePathBox.Text);
    }

    private void RemotePathUpBtn_Click(object sender, RoutedEventArgs e)
    {
        var parent = Path.GetDirectoryName(_currentRemotePath.TrimEnd('\\'));
        _currentRemotePath = string.IsNullOrEmpty(parent) ? "\\" : parent;
        _ = _client?.RequestDirectoryAsync(_currentRemotePath);
    }

    private async void UploadToHostBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        if (string.IsNullOrWhiteSpace(_currentRemotePath) || _currentRemotePath == "\\")
        {
            MessageBox.Show("Open a drive or folder first (e.g., C:\\, Desktop, or Temp) before uploading a file.",
                "Select Destination Folder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new OpenFileDialog { Title = "Select file to upload to host", Multiselect = false };
        if (dialog.ShowDialog() != true) return;

        TransferProgressBar.Visibility = Visibility.Visible;
        TransferStatusText.Text = $"Uploading {Path.GetFileName(dialog.FileName)}...";

        try
        {
            var progress = new Progress<double>(p => Dispatcher.Invoke(() => TransferProgress.Value = p * 100));
            await _client.SendFileToHostAsync(dialog.FileName, _currentRemotePath, progress);
            TransferStatusText.Text = "Upload complete.";
            // Refresh listing
            _ = _client.RequestDirectoryAsync(_currentRemotePath);
        }
        catch (Exception ex)
        {
            TransferStatusText.Text = $"Upload failed: {ex.Message}";
        }
        finally
        {
            await Task.Delay(3000);
            TransferProgressBar.Visibility = Visibility.Collapsed;
            TransferProgress.Value = 0;
        }
    }

    private async void DownloadFromHostBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || RemoteFileList.SelectedItem is not RemoteFileEntry entry || entry.IsDirectory) return;

        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose save location" };
        if (dialog.ShowDialog() != true) return;

        TransferProgressBar.Visibility = Visibility.Visible;
        TransferStatusText.Text = $"Downloading {entry.Name}...";

        try
        {
            var progress = new Progress<double>(p => Dispatcher.Invoke(() => TransferProgress.Value = p * 100));
            var savedPath = await _client.DownloadFileFromHostAsync(entry.FullPath, dialog.FolderName, progress);
            TransferStatusText.Text = $"Saved to {savedPath}";
        }
        catch (Exception ex)
        {
            TransferStatusText.Text = $"Download failed: {ex.Message}";
        }
        finally
        {
            await Task.Delay(3000);
            TransferProgressBar.Visibility = Visibility.Collapsed;
            TransferProgress.Value = 0;
        }
    }

    private async void DeleteRemoteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || RemoteFileList.SelectedItem is not RemoteFileEntry entry) return;
        var result = MessageBox.Show($"Delete '{entry.Name}' on the remote machine?", "Confirm Delete",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        await _client.DeleteRemotePathAsync(entry.FullPath);
        await Task.Delay(500);
        _ = _client.RequestDirectoryAsync(_currentRemotePath);
    }

    // ---- Device Info ----

    private void OnDeviceInfoReceived(object? sender, DeviceInfoMessage info)
    {
        Dispatcher.Invoke(() =>
        {
            DevMachineName.Text  = info.MachineName;
            DevUsername.Text     = $"{info.Domain}\\{info.Username}";
            DevOsVersion.Text    = info.OsVersion;
            DevOsBuild.Text      = $"Build {info.OsBuild}  |  {info.Timezone}";
            DevUptime.Text       = FormatUptime(info.UptimeSeconds);
            DevCpu.Text          = info.CpuModel;
            DevCores.Text        = $"{info.CpuCores} cores";
            DevRam.Text          = $"{info.RamTotalMb / 1024.0:F1} GB";
            DevSystemDrive.Text  = info.SystemDrive;
            DevDriveFree.Text    = $"{info.SystemDriveFreeGb} GB free";
            DevDriveTotal.Text   = $"{info.SystemDriveTotalGb} GB total";
            DevIpAddresses.Text  = string.Join("  |  ", info.IpAddresses);
        });
    }

    private static string FormatUptime(long seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        if (ts.TotalDays >= 1) return $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m";
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}h {ts.Minutes}m";
        return $"{ts.Minutes}m {ts.Seconds}s";
    }

    // ---- Monitor stats & inventory ----

    private void OnSystemStatsReceived(object? sender, SystemStatsMessage stats)
    {
        Dispatcher.Invoke(() =>
        {
            _monitorViewModel.UpdateStats(stats);
        });
    }

    private void OnSystemInventoryReceived(object? sender, SystemInventoryMessage inv)
    {
        Dispatcher.Invoke(() =>
        {
            _monitorViewModel.UpdateInventory(inv);
        });
    }

    private async void EndProcessBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || MonitorProcessList.SelectedItem is not ProcessItem proc) return;
        var res = MessageBox.Show($"Are you sure you want to terminate process '{proc.Name}' (PID {proc.Pid}) on the remote host?",
            "Terminate Process", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res == MessageBoxResult.Yes)
        {
            await _client.SendKillProcessAsync(proc.Pid);
        }
    }

    // ---- Cursor hiding & Input forwarding on remote screen ----
    private void RemoteScreenImage_MouseEnter(object sender, MouseEventArgs e)
    {
        if (ControlInputCheckBox?.IsChecked != true) return;
        RemoteScreenImage.Cursor = Cursors.None;
        CursorDot.Visibility = Visibility.Visible;
    }

    private void RemoteScreenImage_MouseLeave(object sender, MouseEventArgs e)
    {
        RemoteScreenImage.Cursor = Cursors.Arrow;
        CursorDot.Visibility = Visibility.Collapsed;
    }

    private (int X, int Y) ToRemoteCoords(MouseEventArgs e)
    {
        var pos = e.GetPosition(RemoteScreenImage);
        if (RemoteScreenImage.ActualWidth <= 0 || _remoteWidth <= 0) return (0, 0);
        var scaleX = _remoteWidth  / RemoteScreenImage.ActualWidth;
        var scaleY = _remoteHeight / RemoteScreenImage.ActualHeight;
        return ((int)(pos.X * scaleX), (int)(pos.Y * scaleY));
    }

    private async void RemoteScreenImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null || ControlInputCheckBox?.IsChecked != true) return;

        // Move crosshair dot
        var pos = e.GetPosition(CursorOverlay);
        Canvas.SetLeft(CursorDot, pos.X - 5);
        Canvas.SetTop(CursorDot,  pos.Y - 5);

        // Throttle MouseMove to 20 updates/sec so it never floods the WebSocket
        var now = DateTime.UtcNow;
        if ((now - _lastMouseMoveSentUtc).TotalMilliseconds < 50) return;
        _lastMouseMoveSentUtc = now;

        var (x, y) = ToRemoteCoords(e);
        await _client.SendMouseMoveAsync(x, y);
    }

    private async void RemoteScreenImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null || ControlInputCheckBox?.IsChecked != true) return;
        RemoteScreenImage.Focus();
        var (x, y) = ToRemoteCoords(e);
        var button = e.ChangedButton switch { MouseButton.Right => MouseButtonKind.Right, MouseButton.Middle => MouseButtonKind.Middle, _ => MouseButtonKind.Left };
        await _client.SendMouseButtonAsync(button, MouseButtonAction.Down, x, y);
    }

    private async void RemoteScreenImage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null || ControlInputCheckBox?.IsChecked != true) return;
        var (x, y) = ToRemoteCoords(e);
        var button = e.ChangedButton switch { MouseButton.Right => MouseButtonKind.Right, MouseButton.Middle => MouseButtonKind.Middle, _ => MouseButtonKind.Left };
        await _client.SendMouseButtonAsync(button, MouseButtonAction.Up, x, y);
    }

    private async void RemoteScreenImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null || ControlInputCheckBox?.IsChecked != true) return;
        var (x, y) = ToRemoteCoords(e);
        await _client.SendMouseWheelAsync(e.Delta, x, y);
    }

    private async void RemoteScreenImage_KeyDown(object sender, KeyEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null || ControlInputCheckBox?.IsChecked != true) return;
        await _client.SendKeyAsync(KeyInterop.VirtualKeyFromKey(e.Key), KeyAction.Down);
    }

    private async void RemoteScreenImage_KeyUp(object sender, KeyEventArgs e)
    {
        if (_client is null || _activeSessionMachineId is null || ControlInputCheckBox?.IsChecked != true) return;
        await _client.SendKeyAsync(KeyInterop.VirtualKeyFromKey(e.Key), KeyAction.Up);
    }

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _autoReconnecting = false;
        if (_client is not null) await _client.DisposeAsync();
    }
}

// ---- Helper types ----

public record MonitorComboItem(int Index, string Label)
{
    public override string ToString() => Label;
}

public class RemoteFileEntry
{
    public string Icon         { get; set; } = "📄";
    public string Name         { get; set; } = "";
    public string FullPath     { get; set; } = "";
    public bool   IsDirectory  { get; set; }
    public string TypeLabel    { get; set; } = "";
    public string SizeLabel    { get; set; } = "";
    public string LastModified { get; set; } = "";
}

public class TenantViewModel
{
    public string TenantId        { get; }
    public string DisplayName     { get; }
    public string AdminEmail      { get; }
    public int    OnlineNodeCount  { get; }
    public int    TotalNodeCount   { get; }
    public int    MaxHosts         { get; }
    public int    PendingSeatCount { get; }
    public bool   IsActive         { get; }
    public string LicenseKey       { get; }
    public string AdminToken       { get; }
    public string HostToken        { get; }
    public string StatusLabel  => IsActive ? "Active" : "Suspended";
    public string NodesSummary
    {
        get
        {
            var pendingSuffix = PendingSeatCount > 0 ? $", +{PendingSeatCount} waiting" : "";
            return MaxHosts > 0
                ? $"{OnlineNodeCount} online ({TotalNodeCount}/{MaxHosts} seats{pendingSuffix})  -  {AdminEmail}"
                : $"{OnlineNodeCount}/{TotalNodeCount} online (∞{pendingSuffix})  -  {AdminEmail}";
        }
    }

    public TenantViewModel(TenantInfoMessage msg)
    {
        TenantId         = msg.TenantId;
        DisplayName      = msg.DisplayName;
        AdminEmail       = msg.AdminEmail;
        OnlineNodeCount  = msg.OnlineNodeCount;
        TotalNodeCount   = msg.TotalNodeCount;
        MaxHosts         = msg.MaxHosts;
        PendingSeatCount = msg.PendingSeatCount;
        IsActive         = msg.IsActive;
        LicenseKey       = msg.LicenseKey;
        AdminToken       = msg.AdminToken;
        HostToken        = msg.HostToken;
    }
}

/// <summary>
/// Wraps HostInfoMessage with reactive UI state (Connected, Disconnected, Online, Offline) for the node list.
/// </summary>
public sealed class NodeViewModel : System.ComponentModel.INotifyPropertyChanged
{
    private readonly HostInfoMessage _info;
    private readonly bool _isSuperAdminView;
    private bool _isOnline;
    private bool _isConnected;
    private bool _wasSessionDisconnected;
    private DateTime _lastSeen;
    private string _tenantName;
    private bool _hiddenFromSubAdmin;
    private bool _pendingSeatUpgrade;
    private bool _isLocallyHidden;

    public NodeViewModel(HostInfoMessage info, bool isSuperAdminView = false, bool isLocallyHidden = false)
    {
        _info               = info;
        _isSuperAdminView   = isSuperAdminView;
        _isOnline           = info.IsOnline;
        _lastSeen           = info.LastSeen;
        _tenantName         = info.TenantName;
        _hiddenFromSubAdmin = info.HiddenFromSubAdmin;
        _pendingSeatUpgrade = info.PendingSeatUpgrade;
        _isLocallyHidden    = isLocallyHidden;
    }

    public string MachineId   => _info.MachineId;
    public string MachineName => _info.MachineName;
    public string OsVersion   => string.IsNullOrWhiteSpace(_info.OsVersion) ? "Windows Host" : _info.OsVersion;
    public string ShortId     => _info.ShortId;
    public string TenantId    => _info.TenantId;

    public string TenantName
    {
        get => _tenantName;
        set
        {
            if (_tenantName == value) return;
            _tenantName = value;
            OnPropertyChanged(nameof(TenantName));
            OnPropertyChanged(nameof(TenantDisplayName));
            OnPropertyChanged(nameof(OwnerBadgeText));
        }
    }

    public string TenantDisplayName =>
        !string.IsNullOrWhiteSpace(_tenantName) ? _tenantName : _info.TenantId;

    public bool HiddenFromSubAdmin
    {
        get => _hiddenFromSubAdmin;
        set
        {
            if (_hiddenFromSubAdmin == value) return;
            _hiddenFromSubAdmin = value;
            OnPropertyChanged(nameof(HiddenFromSubAdmin));
            OnPropertyChanged(nameof(OwnerBadgeText));
            OnPropertyChanged(nameof(OwnerBadgeColor));
            OnPropertyChanged(nameof(ReassignButtonText));
            OnPropertyChanged(nameof(ReassignButtonBg));
        }
    }

    public bool PendingSeatUpgrade
    {
        get => _pendingSeatUpgrade;
        set
        {
            if (_pendingSeatUpgrade == value) return;
            _pendingSeatUpgrade = value;
            OnPropertyChanged(nameof(PendingSeatUpgrade));
            OnPropertyChanged(nameof(OwnerBadgeText));
            OnPropertyChanged(nameof(OwnerBadgeColor));
            OnPropertyChanged(nameof(ReassignButtonText));
            OnPropertyChanged(nameof(ReassignButtonBg));
        }
    }

    public bool IsLocallyHidden
    {
        get => _isLocallyHidden;
        set
        {
            if (_isLocallyHidden == value) return;
            _isLocallyHidden = value;
            OnPropertyChanged(nameof(IsLocallyHidden));
            OnPropertyChanged(nameof(LocalHideButtonText));
        }
    }

    public Visibility SuperAdminControlsVisibility =>
        _isSuperAdminView ? Visibility.Visible : Visibility.Collapsed;

    public string OwnerBadgeText =>
        _pendingSeatUpgrade
            ? $"⏳ Over Seat Limit ({TenantDisplayName})"
            : _hiddenFromSubAdmin
                ? $"🔒 Super Admin Only ({TenantDisplayName})"
                : $"🏢 {TenantDisplayName}";

    public string OwnerBadgeColor =>
        _pendingSeatUpgrade ? "#fab387" :
        _hiddenFromSubAdmin ? "#f9e2af" :
                              "#89b4fa";

    public string ReassignButtonText =>
        _pendingSeatUpgrade ? "Release to Sub-Admin" :
        _hiddenFromSubAdmin ? "Restore to Sub-Admin" :
                              "Switch over";

    public string ReassignButtonBg =>
        (_hiddenFromSubAdmin || _pendingSeatUpgrade) ? "#a6e3a1" : "#f9e2af";

    public string LocalHideButtonText =>
        _isLocallyHidden ? "👁 Unhide" : "👁 Hide";

    public bool IsOnline
    {
        get => _isOnline;
        set
        {
            if (_isOnline == value) return;
            _isOnline = value;
            NotifyStatusChanged();
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (_isConnected == value) return;
            _isConnected = value;
            NotifyStatusChanged();
        }
    }

    public bool WasSessionDisconnected
    {
        get => _wasSessionDisconnected;
        set
        {
            if (_wasSessionDisconnected == value) return;
            _wasSessionDisconnected = value;
            NotifyStatusChanged();
        }
    }

    public DateTime LastSeen
    {
        get => _lastSeen;
        set
        {
            if (_lastSeen == value) return;
            _lastSeen = value;
            OnPropertyChanged(nameof(LastSeen));
            OnPropertyChanged(nameof(LastSeenText));
        }
    }

    public string StatusLabel =>
        !_isOnline               ? "Offline" :
        _isConnected             ? "Connected" :
        _wasSessionDisconnected  ? "Disconnected" :
                                   "Online";

    /// <summary>Blue = Connected (in session), Amber = Disconnected (session ended), Green = Online, Red/Muted = Offline.</summary>
    public string StatusColor =>
        !_isOnline               ? "#f38ba8" :
        _isConnected             ? "#89b4fa" :
        _wasSessionDisconnected  ? "#f9e2af" :
                                   "#a6e3a1";

    public string StatusTooltip => StatusLabel;
    public double CardOpacity   => _isOnline ? 1.0 : 0.65;

    public string LastSeenText =>
        _isOnline || _lastSeen == default
            ? ""
            : $"  •  Last seen {_lastSeen.ToLocalTime():MMM d, HH:mm}";

    private void NotifyStatusChanged()
    {
        OnPropertyChanged(nameof(IsOnline));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(WasSessionDisconnected));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(StatusColor));
        OnPropertyChanged(nameof(StatusTooltip));
        OnPropertyChanged(nameof(CardOpacity));
        OnPropertyChanged(nameof(LastSeenText));
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed class TunnelItemViewModel : System.ComponentModel.INotifyPropertyChanged
{
    private string _statusLabel = "Pending";
    private string _statusColor = "#f9e2af";
    private bool _isActive;

    public string TunnelId   { get; }
    public string Label      { get; }
    public string TargetHost { get; }
    public int    TargetPort { get; }
    public int    LocalPort  { get; }

    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(Label) ? $"{TargetHost}:{TargetPort}" : Label;

    public string EndpointSummary =>
        $"127.0.0.1:{LocalPort}  →  {TargetHost}:{TargetPort}";

    public string StatusLabel
    {
        get => _statusLabel;
        set { if (_statusLabel == value) return; _statusLabel = value; OnPropertyChanged(nameof(StatusLabel)); }
    }

    public string StatusColor
    {
        get => _statusColor;
        set { if (_statusColor == value) return; _statusColor = value; OnPropertyChanged(nameof(StatusColor)); }
    }

    public bool IsActive
    {
        get => _isActive;
        set { if (_isActive == value) return; _isActive = value; OnPropertyChanged(nameof(IsActive)); }
    }

    public TunnelItemViewModel(string tunnelId, string label, string targetHost, int targetPort, int localPort)
    {
        TunnelId   = tunnelId;
        Label      = label;
        TargetHost = targetHost;
        TargetPort = targetPort;
        LocalPort  = localPort;
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
