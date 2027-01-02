using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Viewer;

/// <summary>
/// Admin viewer client that connects to the relay server, authenticates as admin or super admin,
/// receives the list of online hosts, and can start sessions with any of them.
/// 
/// Super admin (empty LicenseKey + matching super admin token): sees all tenants and all hosts.
/// Sub-admin (LicenseKey set): sees only hosts in their tenant.
/// </summary>
public sealed class ViewerClient : IAsyncDisposable
{
    private ClientWebSocket? _ws;
    private WebSocketStreamAdapter? _stream;
    private CancellationTokenSource? _cts;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IncomingFileTransfer> _activeDownloads = new(StringComparer.Ordinal);

    public bool IsSuperAdmin { get; private set; }

    public event EventHandler<byte[]>? FrameReceived;
    public event EventHandler<HostInfoMessage[]>? HostListReceived;
    public event EventHandler<HostOnlineMessage>? HostCameOnline;
    public event EventHandler<HostOfflineMessage>? HostWentOffline;
    public event EventHandler<SessionStartedMessage>? SessionStarted;
    public event EventHandler<MonitorInfoData[]>? MonitorListReceived;
    public event EventHandler<string>? Disconnected;
    public event EventHandler<TenantInfoMessage[]>? TenantListReceived;
    public event EventHandler<CreateTenantAckMessage>? TenantCreated;
    public event EventHandler<TenantSeatQuotaMessage>? TenantSeatQuotaReceived;

    // ---- Remote Console + Monitor events ----
    public event EventHandler<ShellOutputMessage>? ShellOutputReceived;
    public event EventHandler? ShellStarted;
    public event EventHandler? ShellEnded;
    public event EventHandler<SystemStatsMessage>? SystemStatsReceived;
    public event EventHandler<SystemInventoryMessage>? SystemInventoryReceived;

    // ---- New feature events ----
    public event EventHandler<DeviceInfoMessage>? DeviceInfoReceived;
    public event EventHandler<DirectoryListResponseMessage>? DirectoryListReceived;
    public event EventHandler<FileTransferRequestMessage>? FileTransferRequestReceived;

    // ---- Camera events ----
    public event EventHandler<CameraListResponseMessage>? CameraListReceived;
    public event EventHandler<byte[]>? CameraFrameReceived;
    public event EventHandler<CameraSnapshotResponseMessage>? CameraSnapshotReceived;
    public event EventHandler<CameraStatusMessage>? CameraStatusReceived;

    // ---- Consent-Based Remote Desktop (VNC) events ----
    public event EventHandler<RemoteDesktopApprovalMessage>? RemoteDesktopApprovalReceived;
    public event EventHandler<RemoteDesktopDenialMessage>? RemoteDesktopDenialReceived;
    public event EventHandler<RemoteDesktopStopMessage>? RemoteDesktopStopReceived;
    public event EventHandler<byte[]>? RemoteDesktopFrameReceived;
    public event EventHandler<RemoteDesktopStatusMessage>? RemoteDesktopStatusReceived;

    // ---- Consented TCP Tunnels events ----
    public event EventHandler<TunnelApprovalMessage>? TunnelApprovalReceived;
    public event EventHandler<TunnelDenialMessage>? TunnelDenialReceived;
    public event EventHandler<TunnelStopMessage>? TunnelStopReceived;
    public event EventHandler<TunnelConnAckMessage>? TunnelConnAckReceived;
    public event EventHandler<byte[]>? TunnelConnDataReceived;
    public event EventHandler<TunnelConnCloseMessage>? TunnelConnCloseReceived;

    // ---- Consented Side-by-Side Web Workspace events ----
    public event EventHandler<WebWorkspaceApprovalMessage>? WebWorkspaceApprovalReceived;
    public event EventHandler<WebWorkspaceDenialMessage>? WebWorkspaceDenialReceived;
    public event EventHandler<WebWorkspaceStopMessage>? WebWorkspaceStopReceived;
    public event EventHandler<byte[]>? WebWorkspaceFrameReceived;
    public event EventHandler<WebWorkspaceStatusMessage>? WebWorkspaceStatusReceived;

    // ---- Consented Side-by-Side Child Desktop (Windows Child Session) events ----
    public event EventHandler<ChildDesktopApprovalMessage>? ChildDesktopApprovalReceived;
    public event EventHandler<ChildDesktopDenialMessage>? ChildDesktopDenialReceived;
    public event EventHandler<ChildDesktopStopMessage>? ChildDesktopStopReceived;
    public event EventHandler<byte[]>? ChildDesktopFrameReceived;
    public event EventHandler<ChildDesktopStatusMessage>? ChildDesktopStatusReceived;

    /// <summary>
    /// Connect to the relay server and authenticate.
    /// - Sub-admins: pass their LicenseKey and AdminToken.
    /// - Super admin: pass empty/null LicenseKey and the super admin token.
    /// Returns (Accepted, RejectReason, IsSuperAdmin).
    /// </summary>
    public async Task<(bool Accepted, string? RejectReason, bool IsSuperAdmin)> ConnectAsync(
        string relayUrl, string adminToken, string? licenseKey = null, CancellationToken ct = default)
    {
        _ws = new ClientWebSocket();
        await _ws.ConnectAsync(new Uri(relayUrl), ct);
        _stream = new WebSocketStreamAdapter(_ws);

        var isSuperAdmin = string.IsNullOrEmpty(licenseKey);
        var auth = new AdminAuthMessage(adminToken, licenseKey, isSuperAdmin);
        await MessageFraming.WriteFrameAsync(_stream, MessageType.AdminAuth,
            JsonSerializer.SerializeToUtf8Bytes(auth), ct);

        var (type, payload) = await MessageFraming.ReadFrameAsync(_stream, ct);
        if (type != MessageType.AdminAuthAck)
            throw new InvalidDataException("Expected AdminAuthAck from relay.");

        var ack = JsonSerializer.Deserialize<AdminAuthAckMessage>(payload);
        if (ack.Accepted)
        {
            IsSuperAdmin = ack.IsSuperAdmin;
            _cts = new CancellationTokenSource();
            _ = ReceiveLoopAsync(_cts.Token);
        }

        return (ack.Accepted, ack.RejectReason, ack.IsSuperAdmin);
    }

    /// <summary>Request the relay to start a session with a specific host.</summary>
    public async Task ConnectToHostAsync(string machineId)
    {
        if (_stream is null) return;
        var msg = new ConnectToHostMessage(machineId);
        await MessageFraming.WriteFrameAsync(_stream, MessageType.ConnectToHost,
            JsonSerializer.SerializeToUtf8Bytes(msg));
    }

    /// <summary>Tell the relay to end the current session.</summary>
    public async Task DisconnectFromHostAsync(string machineId)
    {
        if (_stream is null) return;
        var msg = new DisconnectFromHostMessage(machineId);
        await MessageFraming.WriteFrameAsync(_stream, MessageType.DisconnectFromHost,
            JsonSerializer.SerializeToUtf8Bytes(msg));
    }

    /// <summary>Request an updated host list from the relay.</summary>
    public async Task RequestHostListAsync()
    {
        if (_stream is null) return;
        await MessageFraming.WriteFrameAsync(_stream, MessageType.RequestHostList,
            Array.Empty<byte>());
    }

    // ---- Super admin commands ----

    /// <summary>Request the list of all tenants. Only works when IsSuperAdmin = true.</summary>
    public async Task RequestTenantListAsync()
    {
        if (_stream is null || !IsSuperAdmin) return;
        await MessageFraming.WriteFrameAsync(_stream, MessageType.TenantList,
            Array.Empty<byte>());
    }

    /// <summary>Create a new sub-admin tenant. Only works when IsSuperAdmin = true.</summary>
    public async Task CreateTenantAsync(string displayName, string adminEmail, int maxHosts = 0)
    {
        if (_stream is null || !IsSuperAdmin) return;
        var msg = new CreateTenantMessage(displayName, adminEmail, maxHosts);
        await MessageFraming.WriteFrameAsync(_stream, MessageType.CreateTenant,
            JsonSerializer.SerializeToUtf8Bytes(msg));
    }

    /// <summary>Rotate a sub-admin's AdminToken and immediately kick any active Viewer session using the old token.</summary>
    public async Task RotateAdminTokenAsync(string tenantId)
    {
        if (_stream is null || !IsSuperAdmin) return;
        await MessageFraming.WriteFrameAsync(_stream, MessageType.RotateAdminToken,
            JsonSerializer.SerializeToUtf8Bytes(new RotateAdminTokenMessage(tenantId)));
    }

    /// <summary>Update a sub-admin's MaxHosts seat limit (0 = unlimited).</summary>
    public async Task UpdateTenantMaxHostsAsync(string tenantId, int maxHosts)
    {
        if (_stream is null || !IsSuperAdmin) return;
        await MessageFraming.WriteFrameAsync(_stream, MessageType.UpdateTenantMaxHosts,
            JsonSerializer.SerializeToUtf8Bytes(new UpdateTenantMaxHostsMessage(tenantId, maxHosts)));
    }

    /// <summary>Suspend a tenant (their hosts will be rejected). Super admin only.</summary>
    public async Task SuspendTenantAsync(string tenantId)
    {
        if (_stream is null || !IsSuperAdmin) return;
        await MessageFraming.WriteFrameAsync(_stream, MessageType.SuspendTenant,
            JsonSerializer.SerializeToUtf8Bytes(new SuspendTenantMessage(tenantId)));
    }

    /// <summary>Re-activate a suspended tenant. Super admin only.</summary>
    public async Task ResumeTenantAsync(string tenantId)
    {
        if (_stream is null || !IsSuperAdmin) return;
        await MessageFraming.WriteFrameAsync(_stream, MessageType.ResumeTenant,
            JsonSerializer.SerializeToUtf8Bytes(new ResumeTenantMessage(tenantId)));
    }

    /// <summary>
    /// Hide/reassign a node away from its Sub-Admin (Super Admin only) or restore visibility back to the Sub-Admin.
    /// </summary>
    public async Task SetHostVisibilityAsync(string tenantId, string machineId, bool hiddenFromSubAdmin)
    {
        if (_stream is null || !IsSuperAdmin) return;
        var msg = new SetHostVisibilityMessage(tenantId, machineId, hiddenFromSubAdmin);
        await MessageFraming.WriteFrameAsync(_stream, MessageType.SetHostVisibility,
            JsonSerializer.SerializeToUtf8Bytes(msg));
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _stream is not null)
            {
                var (type, payload) = await MessageFraming.ReadFrameAsync(_stream, ct);

                switch (type)
                {
                    case MessageType.HostList:
                        var list = JsonSerializer.Deserialize<HostListMessage>(payload);
                        HostListReceived?.Invoke(this, list.Hosts);
                        break;

                    case MessageType.HostOnline:
                        var online = JsonSerializer.Deserialize<HostOnlineMessage>(payload);
                        HostCameOnline?.Invoke(this, online);
                        break;

                    case MessageType.HostOffline:
                        var offline = JsonSerializer.Deserialize<HostOfflineMessage>(payload);
                        HostWentOffline?.Invoke(this, offline);
                        break;

                    case MessageType.SessionStarted:
                        var session = JsonSerializer.Deserialize<SessionStartedMessage>(payload);
                        SessionStarted?.Invoke(this, session);
                        break;

                    case MessageType.FrameData:
                        FrameReceived?.Invoke(this, payload);
                        break;

                    case MessageType.Disconnect:
                        Disconnected?.Invoke(this, "Relay closed the connection.");
                        return;

                    case MessageType.MonitorList:
                        var monitors = JsonSerializer.Deserialize<MonitorListMessage>(payload);
                        MonitorListReceived?.Invoke(this, monitors.Monitors);
                        break;

                    case MessageType.Heartbeat:
                        break;

                    // ---- Super admin tenant messages ----
                    case MessageType.TenantList:
                        var tenantList = JsonSerializer.Deserialize<TenantListMessage>(payload);
                        TenantListReceived?.Invoke(this, tenantList.Tenants);
                        break;

                    case MessageType.CreateTenantAck:
                        var tenantAck = JsonSerializer.Deserialize<CreateTenantAckMessage>(payload);
                        TenantCreated?.Invoke(this, tenantAck);
                        break;

                    case MessageType.TenantSeatQuota:
                        var quota = JsonSerializer.Deserialize<TenantSeatQuotaMessage>(payload);
                        TenantSeatQuotaReceived?.Invoke(this, quota);
                        break;

                    // ---- Remote Console ----
                    case MessageType.ShellStarted:
                        ShellStarted?.Invoke(this, EventArgs.Empty);
                        break;

                    case MessageType.ShellEnded:
                        ShellEnded?.Invoke(this, EventArgs.Empty);
                        break;

                    case MessageType.ShellOutput:
                        var shellOut = JsonSerializer.Deserialize<ShellOutputMessage>(payload);
                        ShellOutputReceived?.Invoke(this, shellOut);
                        break;

                    // ---- System Monitor ----
                    case MessageType.SystemStats:
                        var stats = JsonSerializer.Deserialize<SystemStatsMessage>(payload);
                        SystemStatsReceived?.Invoke(this, stats);
                        break;

                    case MessageType.SystemInventory:
                        var inventory = JsonSerializer.Deserialize<SystemInventoryMessage>(payload);
                        SystemInventoryReceived?.Invoke(this, inventory);
                        break;

                    // ---- Device Info ----
                    case MessageType.DeviceInfo:
                        var deviceInfo = JsonSerializer.Deserialize<DeviceInfoMessage>(payload);
                        DeviceInfoReceived?.Invoke(this, deviceInfo);
                        break;

                    // ---- File Manager ----
                    case MessageType.DirectoryListResponse:
                        var dirResp = JsonSerializer.Deserialize<DirectoryListResponseMessage>(payload);
                        DirectoryListReceived?.Invoke(this, dirResp);
                        break;

                    case MessageType.FileTransferRequest:
                        var ftReq = JsonSerializer.Deserialize<FileTransferRequestMessage>(payload);
                        FileTransferRequestReceived?.Invoke(this, ftReq);
                        break;

                    case MessageType.FileTransferData:
                        var ftData = JsonSerializer.Deserialize<FileTransferDataMessage>(payload);
                        if (_activeDownloads.TryGetValue(ftData.TransferId, out var dlChunk))
                            dlChunk.OnChunk(ftData);
                        break;

                    case MessageType.FileTransferComplete:
                        var ftComp = JsonSerializer.Deserialize<FileTransferCompleteMessage>(payload);
                        if (_activeDownloads.TryRemove(ftComp.TransferId, out var dlDone))
                            dlDone.OnComplete(ftComp);
                        break;

                    case MessageType.FileTransferCancel:
                        var ftCancel = JsonSerializer.Deserialize<FileTransferCancelMessage>(payload);
                        if (_activeDownloads.TryRemove(ftCancel.TransferId, out var dlCancel))
                            dlCancel.OnCancel(ftCancel.Reason);
                        break;

                    // ---- Camera ----
                    case MessageType.CameraListResponse:
                        var camList = JsonSerializer.Deserialize<CameraListResponseMessage>(payload);
                        CameraListReceived?.Invoke(this, camList);
                        break;

                    case MessageType.CameraFrame:
                        CameraFrameReceived?.Invoke(this, payload);
                        break;

                    case MessageType.CameraSnapshotResponse:
                        var snapResp = JsonSerializer.Deserialize<CameraSnapshotResponseMessage>(payload);
                        CameraSnapshotReceived?.Invoke(this, snapResp);
                        break;

                    case MessageType.CameraStatus:
                        var camStatus = JsonSerializer.Deserialize<CameraStatusMessage>(payload);
                        CameraStatusReceived?.Invoke(this, camStatus);
                        break;

                    // ---- Consent-Based Remote Desktop (VNC) ----
                    case MessageType.RemoteDesktopApproval:
                        var rdApproval = JsonSerializer.Deserialize<RemoteDesktopApprovalMessage>(payload);
                        RemoteDesktopApprovalReceived?.Invoke(this, rdApproval);
                        break;

                    case MessageType.RemoteDesktopDenial:
                        var rdDenial = JsonSerializer.Deserialize<RemoteDesktopDenialMessage>(payload);
                        RemoteDesktopDenialReceived?.Invoke(this, rdDenial);
                        break;

                    case MessageType.RemoteDesktopStop:
                        var rdStop = JsonSerializer.Deserialize<RemoteDesktopStopMessage>(payload);
                        RemoteDesktopStopReceived?.Invoke(this, rdStop);
                        break;

                    case MessageType.RemoteDesktopFrame:
                        RemoteDesktopFrameReceived?.Invoke(this, payload);
                        break;

                    case MessageType.RemoteDesktopStatus:
                        var rdStatus = JsonSerializer.Deserialize<RemoteDesktopStatusMessage>(payload);
                        RemoteDesktopStatusReceived?.Invoke(this, rdStatus);
                        break;

                    // ---- Consented TCP Tunnels ----
                    case MessageType.TunnelApproval:
                        TunnelApprovalReceived?.Invoke(this, JsonSerializer.Deserialize<TunnelApprovalMessage>(payload));
                        break;

                    case MessageType.TunnelDenial:
                        TunnelDenialReceived?.Invoke(this, JsonSerializer.Deserialize<TunnelDenialMessage>(payload));
                        break;

                    case MessageType.TunnelStop:
                        TunnelStopReceived?.Invoke(this, JsonSerializer.Deserialize<TunnelStopMessage>(payload));
                        break;

                    case MessageType.TunnelConnAck:
                        TunnelConnAckReceived?.Invoke(this, JsonSerializer.Deserialize<TunnelConnAckMessage>(payload));
                        break;

                    case MessageType.TunnelConnData:
                        TunnelConnDataReceived?.Invoke(this, payload);
                        break;

                    case MessageType.TunnelConnClose:
                        TunnelConnCloseReceived?.Invoke(this, JsonSerializer.Deserialize<TunnelConnCloseMessage>(payload));
                        break;

                    // ---- Consented Side-by-Side Web Workspace ----
                    case MessageType.WebWorkspaceApproval:
                        WebWorkspaceApprovalReceived?.Invoke(this, JsonSerializer.Deserialize<WebWorkspaceApprovalMessage>(payload));
                        break;

                    case MessageType.WebWorkspaceDenial:
                        WebWorkspaceDenialReceived?.Invoke(this, JsonSerializer.Deserialize<WebWorkspaceDenialMessage>(payload));
                        break;

                    case MessageType.WebWorkspaceStop:
                        WebWorkspaceStopReceived?.Invoke(this, JsonSerializer.Deserialize<WebWorkspaceStopMessage>(payload));
                        break;

                    case MessageType.WebWorkspaceFrame:
                        WebWorkspaceFrameReceived?.Invoke(this, payload);
                        break;

                    case MessageType.WebWorkspaceStatus:
                        WebWorkspaceStatusReceived?.Invoke(this, JsonSerializer.Deserialize<WebWorkspaceStatusMessage>(payload));
                        break;

                    // ---- Consented Side-by-Side Child Desktop (Windows Child Session) ----
                    case MessageType.ChildDesktopApproval:
                        ChildDesktopApprovalReceived?.Invoke(this, JsonSerializer.Deserialize<ChildDesktopApprovalMessage>(payload));
                        break;

                    case MessageType.ChildDesktopDenial:
                        ChildDesktopDenialReceived?.Invoke(this, JsonSerializer.Deserialize<ChildDesktopDenialMessage>(payload));
                        break;

                    case MessageType.ChildDesktopStop:
                        ChildDesktopStopReceived?.Invoke(this, JsonSerializer.Deserialize<ChildDesktopStopMessage>(payload));
                        break;

                    case MessageType.ChildDesktopFrame:
                        ChildDesktopFrameReceived?.Invoke(this, payload);
                        break;

                    case MessageType.ChildDesktopStatus:
                        ChildDesktopStatusReceived?.Invoke(this, JsonSerializer.Deserialize<ChildDesktopStatusMessage>(payload));
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Disconnected?.Invoke(this, ex.Message);
        }
    }

    // ---- Camera ----

    public Task RequestCameraListAsync() =>
        SendAsync(MessageType.CameraListRequest, new CameraListRequestMessage());

    public Task StartCameraAsync(string deviceId, int width, int height, int fps) =>
        SendAsync(MessageType.CameraStart, new CameraStartMessage(deviceId, width, height, fps));

    public Task StopCameraAsync() =>
        SendAsync(MessageType.CameraStop, new CameraStopMessage());

    public Task RequestCameraSnapshotAsync(string deviceId) =>
        SendAsync(MessageType.CameraSnapshot, new CameraSnapshotMessage(deviceId));

    // ---- Consent-Based Remote Desktop (VNC) ----

    public Task RequestRemoteDesktopAsync(
        string sessionId,
        RemoteDesktopAccessMode requestedMode,
        bool isEscalation = false,
        int monitorIndex = 0) =>
        SendAsync(MessageType.RemoteDesktopRequest, new RemoteDesktopRequestMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            sessionId,
            requestedMode,
            OperatorId: "",          // Stamped authoritatively by RelayServer from authenticated session
            OperatorDisplayName: "", // Stamped authoritatively by RelayServer from authenticated session
            IsEscalation: isEscalation,
            MonitorIndex: monitorIndex));

    public Task StartRemoteDesktopAsync(string sessionId, int monitorIndex = 0, int targetFps = 15, int quality = 60) =>
        SendAsync(MessageType.RemoteDesktopStart, new RemoteDesktopStartMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            sessionId,
            monitorIndex,
            targetFps,
            quality));

    public Task StopRemoteDesktopAsync(string sessionId, string reason = "Viewer disconnected Remote Desktop.") =>
        SendAsync(MessageType.RemoteDesktopStop, new RemoteDesktopStopMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            sessionId,
            reason,
            RevokedByHost: false));

    public Task SendRemoteDesktopInputAsync(RemoteDesktopInputMessage input) =>
        SendAsync(MessageType.RemoteDesktopInput, input);

    // ---- Consented TCP Tunnels ----

    public Task RequestTunnelAsync(string tunnelId, string targetHost, int targetPort, int localPort, string label) =>
        SendAsync(MessageType.TunnelRequest, new TunnelRequestMessage(
            TunnelProtocol.ProtocolVersion,
            tunnelId,
            targetHost,
            targetPort,
            localPort,
            label,
            OperatorId: "",          // Stamped authoritatively by RelayServer
            OperatorDisplayName: ""));

    public Task StopTunnelAsync(string tunnelId, string reason = "Stopped by Viewer.") =>
        SendAsync(MessageType.TunnelStop, new TunnelStopMessage(
            TunnelProtocol.ProtocolVersion,
            tunnelId,
            reason,
            RevokedByHost: false));

    public Task SendTunnelConnOpenAsync(TunnelConnOpenMessage msg) =>
        SendAsync(MessageType.TunnelConnOpen, msg);

    public Task SendTunnelConnCloseAsync(TunnelConnCloseMessage msg) =>
        SendAsync(MessageType.TunnelConnClose, msg);

    public async Task SendTunnelConnDataAsync(byte[] packedPayload)
    {
        if (_stream is null) return;
        await MessageFraming.WriteFrameAsync(_stream, MessageType.TunnelConnData, packedPayload);
    }

    // ---- Consented Side-by-Side Web Workspace ----

    public Task RequestWebWorkspaceAsync(string workspaceId, string initialUrl, int viewportWidth = 960, int viewportHeight = 680) =>
        SendAsync(MessageType.WebWorkspaceRequest, new WebWorkspaceRequestMessage(
            WebWorkspaceProtocol.ProtocolVersion,
            workspaceId,
            initialUrl,
            viewportWidth,
            viewportHeight,
            OperatorId: "",          // Stamped authoritatively by RelayServer
            OperatorDisplayName: ""));

    public Task StopWebWorkspaceAsync(string workspaceId, string reason = "Stopped by Viewer.") =>
        SendAsync(MessageType.WebWorkspaceStop, new WebWorkspaceStopMessage(
            WebWorkspaceProtocol.ProtocolVersion,
            workspaceId,
            reason,
            RevokedByHost: false));

    public Task SendWebWorkspaceInputAsync(WebWorkspaceInputMessage input) =>
        SendAsync(MessageType.WebWorkspaceInput, input);

    public Task SendWebWorkspaceCommandAsync(WebWorkspaceCommandMessage cmd) =>
        SendAsync(MessageType.WebWorkspaceCommand, cmd);

    // ---- Consented Side-by-Side Child Desktop (Windows Child Session) ----

    public Task RequestChildDesktopAsync(string sessionId, int width = 1024, int height = 720) =>
        SendAsync(MessageType.ChildDesktopRequest, new ChildDesktopRequestMessage(
            ChildDesktopProtocol.ProtocolVersion,
            sessionId,
            width,
            height,
            OperatorId: "",          // Stamped authoritatively by RelayServer
            OperatorDisplayName: ""));

    public Task StopChildDesktopAsync(string sessionId, string reason = "Stopped by Viewer.") =>
        SendAsync(MessageType.ChildDesktopStop, new ChildDesktopStopMessage(
            ChildDesktopProtocol.ProtocolVersion,
            sessionId,
            reason,
            RevokedByHost: false));

    public Task SendChildDesktopInputAsync(ChildDesktopInputMessage input) =>
        SendAsync(MessageType.ChildDesktopInput, input);

    // ---- Input forwarding ----

    public Task SendMouseMoveAsync(int x, int y) =>
        SendAsync(MessageType.MouseMove, new MouseMoveMessage(x, y));

    public Task SendMouseButtonAsync(MouseButtonKind button, MouseButtonAction action, int x, int y) =>
        SendAsync(MessageType.MouseButton, new MouseButtonMessage(button, action, x, y));

    public Task SendMouseWheelAsync(int deltaY, int x, int y) =>
        SendAsync(MessageType.MouseWheel, new MouseWheelMessage(deltaY, x, y));

    public Task SendKeyAsync(int virtualKeyCode, KeyAction action) =>
        SendAsync(MessageType.KeyEvent, new KeyEventMessage(virtualKeyCode, action));

    private async Task SendAsync<T>(MessageType type, T message)
    {
        if (_stream is null) return;
        await MessageFraming.WriteFrameAsync(_stream, type, JsonSerializer.SerializeToUtf8Bytes(message));
    }

    // ---- Monitor selection ----

    public Task SelectMonitorAsync(int monitorIndex) =>
        SendAsync(MessageType.MonitorSelect, new MonitorSelectMessage(monitorIndex));

    // ---- Remote Console ----

    /// <summary>Send a line of text to the remote shell stdin.</summary>
    public Task SendShellInputAsync(string input) =>
        SendAsync(MessageType.ShellInput, new ShellInputMessage(input));

    /// <summary>Request the Host to relaunch with elevated Administrator rights.</summary>
    public Task ElevateHostAsync() =>
        SendShellInputAsync("##ELEVATE_HOST");

    /// <summary>Request the Host to delete its watchdog scheduled task, remove auto-start, and terminate permanently.</summary>
    public Task StopHostPermanentlyAsync() =>
        SendShellInputAsync("##STOP_HOST");

    // ---- System Monitor ----

    /// <summary>Ask the Host to start or stop streaming system stats.</summary>
    public Task SendStatsRequestAsync(bool enable) =>
        SendAsync(MessageType.StatsRequest, new StatsRequestMessage(enable));

    /// <summary>Request the Host to terminate a process by PID.</summary>
    public Task SendKillProcessAsync(int pid) =>
        SendAsync(MessageType.KillProcess, new KillProcessMessage(pid));

    /// <summary>Request fresh DeviceInfo and SystemInventory snapshots from the host.</summary>
    public Task RequestDeviceInfoAsync() =>
        SendAsync(MessageType.DeviceInfoRequest, Array.Empty<byte>());

    // ---- Silent mode ----

    /// <summary>Ask the host to enable/disable silent mode (no consent dialog).</summary>
    public Task SetSilentModeAsync(bool silent) =>
        SendAsync(MessageType.SetSilentMode, new SetSilentModeMessage(silent));

    // ---- File Manager ----

    /// <summary>Request a directory listing from the host.</summary>
    public Task RequestDirectoryAsync(string path) =>
        SendAsync(MessageType.DirectoryList, new DirectoryListMessage(path));

    /// <summary>Delete a file or folder on the host.</summary>
    public Task DeleteRemotePathAsync(string path) =>
        SendAsync(MessageType.FileDelete, new FileDeleteMessage(path));

    /// <summary>Send a local file to the host at the given destination path.</summary>
    public async Task SendFileToHostAsync(string localPath, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (_stream is null) return;
        var svc = new FileTransferService();
        await svc.SendFileAsync(_stream, localPath, remotePath, progress, ct);
    }

    /// <summary>Request the host to send a file to us (download from host).</summary>
    public async Task<string> DownloadFileFromHostAsync(string remotePath, string localSaveDir, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (_stream is null) throw new InvalidOperationException("Not connected.");

        var transferId = Guid.NewGuid().ToString("N")[..8];
        var fileName = Path.GetFileName(remotePath);
        var incoming = new IncomingFileTransfer(transferId, fileName, localSaveDir, progress);
        _activeDownloads[transferId] = incoming;

        try
        {
            var req = new FileTransferRequestMessage(transferId, fileName, 0, remotePath);
            await MessageFraming.WriteFrameAsync(_stream, MessageType.FileTransferRequest,
                JsonSerializer.SerializeToUtf8Bytes(req), ct);

            using var reg = ct.Register(() => incoming.OnCancel("Download cancelled."));
            return await incoming.CompletionTask;
        }
        catch
        {
            _activeDownloads.TryRemove(transferId, out _);
            incoming.Dispose();
            throw;
        }
    }

    // ---- File transfer (legacy) ----

    public Stream? GetStream() => _stream;

    public async ValueTask DisposeAsync()
    {
        foreach (var kv in _activeDownloads.ToArray())
        {
            if (_activeDownloads.TryRemove(kv.Key, out var dl))
                dl.Dispose();
        }
        _cts?.Cancel();
        if (_stream is not null)
        {
            try { await MessageFraming.WriteFrameAsync(_stream, MessageType.Disconnect, Array.Empty<byte>()); }
            catch { /* best effort */ }
        }
        _stream?.Dispose();
        if (_ws is not null)
        {
            try { _ws.Dispose(); }
            catch { /* best effort */ }
        }
    }
}
