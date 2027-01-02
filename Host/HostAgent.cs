using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host;

/// <summary>
/// Host agent that connects OUTBOUND to the relay server and registers itself.
/// When the relay brokers a session (admin wants to view this machine), the agent
/// begins sending screen frames and receiving input events through the relay.
///
/// This replaces the old HostServer that listened on a port - outbound connections
/// solve NAT traversal since only the relay needs to be publicly reachable.
/// </summary>
public sealed class HostAgent
{
    private readonly string _relayUrl;
    private readonly string _machineId;
    private readonly string _machineName;
    private readonly string _authToken;
    private readonly string _licenseKey;
    private readonly bool _unattendedMode;
    private readonly bool _allowRemoteSilentMode;
    private readonly bool _interactiveCameraConsentAvailable;
    private volatile bool _cameraAuthorized;
    private string? _cameraAuthorizedDeviceId;
    private DateTime _lastCameraConsentDeniedUtc = DateTime.MinValue;
    private readonly SemaphoreSlim _cameraStartGate = new(1, 1);
    private readonly IScreenCapture _capture = ScreenCaptureFactory.Create();
    private readonly ScreenCapture _gdiFallback = new();
    private readonly InputInjector _input = new();
    private readonly RemoteAdminTool.Host.Camera.CameraService _camera = new();
    private int _cameraFrameSendPending;

    // Consent-Based Remote Desktop (VNC) - isolated from legacy Screen/Terminal/Files/Camera tabs
    private readonly RemoteAdminTool.Host.RemoteDesktop.RemoteDesktopAuthorizationManager _remoteDesktopAuth;
    private readonly RemoteAdminTool.Host.RemoteDesktop.RemoteDesktopService _remoteDesktopService;
    private readonly RemoteAdminTool.Host.RemoteDesktop.RemoteDesktopInputController _remoteDesktopInput;
    private readonly SemaphoreSlim _remoteDesktopRequestGate = new(1, 1);

    // Consented TCP Tunnels (local web portals / Multi-Session RDP / VM access)
    private readonly RemoteAdminTool.Host.Tunnels.HostTunnelService _tunnels = new();
    private readonly SemaphoreSlim _tunnelRequestGate = new(1, 1);

    // Consented Side-by-Side Web Workspace (visible browser driven via loopback CDP - zero SendInput)
    private readonly RemoteAdminTool.Host.WebWorkspace.HostWebWorkspaceService _webWorkspace = new();
    private readonly SemaphoreSlim _webWorkspaceRequestGate = new(1, 1);

    // Consented Side-by-Side Child Desktop (visible Windows Child Session via WTS + MsRdpClient + Named Pipe)
    private readonly RemoteAdminTool.Host.ChildDesktop.HostChildDesktopService _childDesktop = new();
    private readonly SemaphoreSlim _childDesktopRequestGate = new(1, 1);

    private bool _silentMode; // runtime toggle - only effective when _allowRemoteSilentMode is true
    private volatile bool _inActiveSession;
    private volatile bool _streamScreenFrames = true;
    private DateTime _lastUpdateCheckUtc = DateTime.UtcNow;
    private ClientWebSocket? _ws;
    private WebSocketStreamAdapter? _stream;

    // Shell session (one persistent process per remote session)
    private Process? _shellProcess;
    private CancellationTokenSource? _shellCts;
    private string _shellType = "powershell"; // "powershell" or "cmd"
    private volatile string _lastShellCommand = "";

    // Stats polling
    private CancellationTokenSource? _statsCts;

    // File transfer service + active push-based incoming uploads
    private readonly FileTransferService _fileTransfer = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IncomingFileTransfer> _incomingUploads = new(StringComparer.Ordinal);

    public event EventHandler<bool>? SessionStateChanged;
    public event EventHandler<string>? ConnectionStateChanged;
    public event EventHandler<bool>? CameraStateChanged;
    public event EventHandler<(RemoteDesktopAccessMode Mode, string? OperatorDisplayName, string? SharedWindowTitle)>? RemoteDesktopStateChanged;
    public event EventHandler<int>? TunnelsStateChanged;
    public event EventHandler<(bool IsActive, string? OperatorDisplayName, string? CurrentUrl, bool InputEnabled)>? WebWorkspaceStateChanged;
    public event EventHandler<(bool IsActive, string? OperatorDisplayName, int ChildWindowsSessionId, bool InputEnabled)>? ChildDesktopStateChanged;

    private sealed class WinFormsRemoteDesktopConsentPrompter : RemoteAdminTool.Host.RemoteDesktop.IRemoteDesktopConsentPrompter
    {
        private readonly bool _interactiveDesktopAvailable;
        public WinFormsRemoteDesktopConsentPrompter(bool interactiveDesktopAvailable) =>
            _interactiveDesktopAvailable = interactiveDesktopAvailable;

        public RemoteAdminTool.Host.RemoteDesktop.RemoteDesktopConsentResult Prompt(
            string operatorDisplayName, string operatorId, RemoteDesktopAccessMode requestedMode, bool isEscalation) =>
            ConsentDialog.RequestRemoteDesktopConsent(operatorDisplayName, operatorId, requestedMode, isEscalation, _interactiveDesktopAvailable);
    }

    public HostAgent(string relayUrl, string machineId, string machineName,
        string authToken, string licenseKey, bool unattendedMode = false,
        bool allowRemoteSilentMode = true, bool interactiveCameraConsentAvailable = true)
    {
        _relayUrl = relayUrl;
        _machineId = machineId;
        _machineName = machineName;
        _authToken = authToken;
        _licenseKey = licenseKey;
        _unattendedMode = unattendedMode;
        _allowRemoteSilentMode = allowRemoteSilentMode;
        _interactiveCameraConsentAvailable = interactiveCameraConsentAvailable;

        bool rdInteractive = interactiveCameraConsentAvailable && Environment.UserInteractive;
        _remoteDesktopAuth = new RemoteAdminTool.Host.RemoteDesktop.RemoteDesktopAuthorizationManager(
            interactiveDesktopAvailable: rdInteractive,
            prompter: new WinFormsRemoteDesktopConsentPrompter(rdInteractive),
            auditSink: ev => Console.WriteLine($"[RemoteDesktop][Audit] {ev.TimestampUtc:O} {ev.EventType} mode={ev.Mode} session={ev.SessionId ?? "-"} op={ev.OperatorId ?? "-"}: {ev.Details}"));
        _remoteDesktopService = new RemoteAdminTool.Host.RemoteDesktop.RemoteDesktopService(_remoteDesktopAuth);
        _remoteDesktopInput = new RemoteAdminTool.Host.RemoteDesktop.RemoteDesktopInputController(
            new RemoteAdminTool.Host.RemoteDesktop.Win32RemoteDesktopInputSink(_input));
        _webWorkspace.StateChanged += (_, state) => WebWorkspaceStateChanged?.Invoke(this, state);
        _childDesktop.StateChanged += (_, state) => ChildDesktopStateChanged?.Invoke(this, state);
    }

    /// <summary>
    /// Main loop: connect to relay, register, wait for sessions, reconnect on failure.
    /// Runs for the lifetime of the application.
    /// </summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        _ = RunPeriodicUpdateCheckAsync(ct);
        _ = WatchForStopSignalAsync(ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                ConnectionStateChanged?.Invoke(this, "Connecting to relay...");
                await ConnectAndRunAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[HostAgent] Connection lost: {ex.Message}");
                ConnectionStateChanged?.Invoke(this, $"Disconnected: {ex.Message}");
                SessionStateChanged?.Invoke(this, false);
            }

            // Reconnect with backoff
            if (!ct.IsCancellationRequested)
            {
                ConnectionStateChanged?.Invoke(this, "Reconnecting in 5s...");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private async Task RunPeriodicUpdateCheckAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!_inActiveSession)
                {
                    await CheckAndExitIfUpdatedAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CheckAndExitIfUpdatedAsync()
    {
        _lastUpdateCheckUtc = DateTime.UtcNow;
        var updated = await AutoUpdater.CheckAndUpdateAsync(
            HostConstants.RelayHttpUrl,
            HostConstants.AppVersion,
            _authToken);

        if (updated)
        {
            Serilog.Log.Information("[HostAgent] Auto-update staged - exiting to relaunch new Host.exe.");
            await Serilog.Log.CloseAndFlushAsync();
            Environment.Exit(0);
        }
    }

    private async Task ConnectAndRunAsync(CancellationToken ct)
    {
        // When reconnecting (e.g., right after Render redeploys with a new HOST_VERSION),
        // check for updates immediately if at least 30 seconds have elapsed since the last check.
        if (!_inActiveSession && (DateTime.UtcNow - _lastUpdateCheckUtc) > TimeSpan.FromSeconds(30))
        {
            await CheckAndExitIfUpdatedAsync();
        }

        _ws = new ClientWebSocket();
        await _ws.ConnectAsync(new Uri(_relayUrl), ct);
        _stream = new WebSocketStreamAdapter(_ws);

        ConnectionStateChanged?.Invoke(this, "Connected to relay");

        // Register with the relay
        var buildNumber = Environment.OSVersion.Version.Build;
        var majorVer    = Environment.OSVersion.Version.Major;
        // Windows 11 starts at build 22000; Windows 10 is major 10 below that
        var winLabel    = (majorVer >= 10 && buildNumber >= 22000) ? "Windows 11" : $"Windows {majorVer}";
        var osVersion   = $"{winLabel} (Build {buildNumber})";
        var register = new HostRegisterMessage(
            _machineId,
            _machineName,
            osVersion,
            HostConstants.AppVersion,
            _authToken,
            _licenseKey
        );
        await MessageFraming.WriteFrameAsync(_stream, MessageType.HostRegister,
            JsonSerializer.SerializeToUtf8Bytes(register), ct);

        // Wait for ack
        var (ackType, ackPayload) = await MessageFraming.ReadFrameAsync(_stream, ct);
        if (ackType != MessageType.HostRegisterAck)
        {
            throw new InvalidDataException("Expected HostRegisterAck from relay");
        }

        var ack = JsonSerializer.Deserialize<HostRegisterAckMessage>(ackPayload);
        if (!ack.Accepted)
        {
            throw new InvalidOperationException($"Registration rejected: {ack.RejectReason}");
        }

        ConnectionStateChanged?.Invoke(this, $"Registered as {_machineName}");
        Console.WriteLine($"[HostAgent] Registered with relay as {_machineName} ({_machineId})");
        TrimWorkingSetMemory();

        // Idle loop - wait for sessions from the relay
        await IdleLoopAsync(ct);
    }

    private async Task WatchForStopSignalAsync(CancellationToken ct)
    {
        try
        {
            using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, @"Global\RemoteAdminTool_Host_StopSignal");
            // Ensure any leftover signal from replacing an older Host build is cleared before waiting
            stopEvent.Reset();
            await Task.Run(() => stopEvent.WaitOne(), ct);
            await SendDisconnectAndCloseAsync();
            Environment.Exit(0);
        }
        catch
        {
        }
    }

    public async Task SendDisconnectAndCloseAsync()
    {
        try
        {
            if (_stream is not null && _ws?.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await MessageFraming.WriteFrameAsync(_stream, MessageType.Disconnect, Array.Empty<byte>(), cts.Token);
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Host stopping", cts.Token);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Waits for the relay to signal a session (admin wants to connect).
    /// When SessionStarted arrives, runs the frame-send + input-receive loops.
    /// </summary>
    private async Task IdleLoopAsync(CancellationToken ct)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            try
            {
                while (await timer.WaitForNextTickAsync(idleCts.Token))
                {
                    if (!_inActiveSession && _stream is not null && _ws?.State == WebSocketState.Open)
                    {
                        await MessageFraming.WriteFrameAsync(_stream, MessageType.Heartbeat, Array.Empty<byte>(), idleCts.Token);
                    }
                }
            }
            catch
            {
            }
        }, idleCts.Token);

        while (!ct.IsCancellationRequested && _ws!.State == WebSocketState.Open)
        {
            var (type, payload) = await MessageFraming.ReadFrameAsync(_stream!, ct);

            switch (type)
            {
                case MessageType.SessionStarted:
                    // Ask the local user for consent (unless unattended or silent mode)
                    bool silentNow = _unattendedMode || _silentMode;
                    if (!ConsentDialog.RequestConsent(silentNow))
                    {
                        Console.WriteLine("[HostAgent] Session DENIED by local user");
                        await MessageFraming.WriteFrameAsync(_stream!, MessageType.Disconnect,
                            Array.Empty<byte>(), ct);
                        break;
                    }
                    Console.WriteLine("[HostAgent] Session started - admin connected");
                    _inActiveSession = true;
                    _cameraAuthorized = false;
                    _cameraAuthorizedDeviceId = null;
                    SessionStateChanged?.Invoke(this, true);
                    try
                    {
                        await RunSessionAsync(ct);
                    }
                    finally
                    {
                        _camera.StopPreview();
                        _cameraAuthorized = false;
                        _cameraAuthorizedDeviceId = null;
                        CameraStateChanged?.Invoke(this, false);
                        SessionStateChanged?.Invoke(this, false);
                    }
                    Console.WriteLine("[HostAgent] Session ended - back to idle");
                    break;

                case MessageType.Heartbeat:
                    // Reply with heartbeat
                    await MessageFraming.WriteFrameAsync(_stream!, MessageType.Heartbeat,
                        Array.Empty<byte>(), ct);
                    break;

                case MessageType.Disconnect:
                case MessageType.DisconnectFromHost:
                    Console.WriteLine("[HostAgent] Session disconnect signal received while in idle - Host remains permanently online");
                    break;
            }
        }
    }

    /// <summary>
    /// Active session: send screen frames to the relay (which forwards to admin),
    /// and receive input events from the relay (which came from admin).
    /// </summary>
    private async Task RunSessionAsync(CancellationToken ct)
    {
        _streamScreenFrames = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var sendTask = FrameSendLoopAsync(cts.Token);
        var receiveTask = InputReceiveLoopAsync(cts.Token);

        // Send initial monitor list, device info, and WMI inventory in background so
        // InputReceiveLoopAsync (Terminal/Files) and FrameSendLoopAsync (Screen) start immediately!
        _ = Task.Run(async () =>
        {
            try
            {
                await SendMonitorListAsync(cts.Token);
                await SendDeviceInfoAsync(cts.Token);
                await SendSystemInventoryAsync(cts.Token);
            }
            catch { }
        }, cts.Token);

        var finished = await Task.WhenAny(sendTask, receiveTask);
        cts.Cancel();

        // Clean up shell, stats, consent-based Remote Desktop, active Tunnels, Web Workspace, and any in-flight uploads when session ends
        StopShell();
        StopStats();
        StopRemoteDesktopLocal("Remote session ended.", revokedByHost: false, notifyViewer: false);
        StopAllTunnelsLocal("Remote session ended.", revokedByHost: false, notifyViewer: false);
        StopWebWorkspaceLocal("Remote session ended.", revokedByHost: false, notifyViewer: false);
        StopChildDesktopLocal("Remote session ended.", revokedByHost: false, notifyViewer: false);
        CleanupIncomingUploads();

        try { await Task.WhenAll(sendTask, receiveTask); }
        catch { /* expected once cancelled */ }

        TrimWorkingSetMemory();
    }

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    private static void TrimWorkingSetMemory()
    {
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            EmptyWorkingSet(Process.GetCurrentProcess().Handle);
        }
        catch
        {
        }
    }

    private async Task SendMonitorListAsync(CancellationToken ct)
    {
        if (_stream is null) return;
        try
        {
            MonitorInfo[] monitors;
            try
            {
                monitors = _capture.GetMonitors();
            }
            catch
            {
                monitors = _gdiFallback.GetMonitors();
            }

            var monitorData = monitors.Select(m => new MonitorInfoData(
                m.Index, m.Name, m.Width, m.Height, m.IsPrimary)).ToArray();

            var msg = new MonitorListMessage(monitorData);
            await MessageFraming.WriteFrameAsync(_stream, MessageType.MonitorList,
                JsonSerializer.SerializeToUtf8Bytes(msg), ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HostAgent] SendMonitorList error: {ex.Message}");
        }
    }

    private async Task SendDeviceInfoAsync(CancellationToken ct)
    {
        if (_stream is null) return;
        try
        {
            // CPU model from registry
            var cpuModel = "Unknown";
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine
                    .OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                cpuModel = key?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "Unknown";
            }
            catch { }

            // IP addresses (non-loopback IPv4)
            var ips = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                         && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .ToArray();

            // System uptime
            long uptimeSec = Environment.TickCount64 / 1000;

            // System drive free/total
            var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var driveInfo = new DriveInfo(sysRoot);
            long driveFreeGb  = driveInfo.IsReady ? driveInfo.AvailableFreeSpace / 1_073_741_824L : 0;
            long driveTotalGb = driveInfo.IsReady ? driveInfo.TotalSize           / 1_073_741_824L : 0;

            // OS build
            var osBuild = Environment.OSVersion.Version.Build.ToString();

            // Get total RAM
            long totalRamMb = GetTotalPhysicalMemory() / 1_048_576;

            var msg = new DeviceInfoMessage(
                MachineName:     Environment.MachineName,
                OsVersion:       Environment.OSVersion.VersionString,
                OsBuild:         osBuild,
                CpuModel:        cpuModel,
                CpuCores:        Environment.ProcessorCount,
                RamTotalMb:      totalRamMb,
                IpAddresses:     ips,
                Username:        Environment.UserName,
                Domain:          Environment.UserDomainName,
                UptimeSeconds:   uptimeSec,
                Timezone:        TimeZoneInfo.Local.DisplayName,
                SystemDrive:     sysRoot,
                SystemDriveFreeGb:  driveFreeGb,
                SystemDriveTotalGb: driveTotalGb
            );

            await MessageFraming.WriteFrameAsync(_stream, MessageType.DeviceInfo,
                JsonSerializer.SerializeToUtf8Bytes(msg), ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[DeviceInfo] Failed to collect: {ex.Message}");
        }
    }

    private async Task SendSystemInventoryAsync(CancellationToken ct)
    {
        if (_stream is null) return;
        try
        {
            var inventory = SystemInventoryCollector.Collect();
            await MessageFraming.WriteFrameAsync(_stream, MessageType.SystemInventory,
                JsonSerializer.SerializeToUtf8Bytes(inventory), ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SystemInventory] Failed to collect: {ex.Message}");
        }
    }

    private async Task HandleDirectoryListAsync(string path, CancellationToken ct)
    {
        if (_stream is null) return;
        try
        {
            // Resolve special folder shortcuts
            if (path.Equals("%DESKTOP%", StringComparison.OrdinalIgnoreCase))
                path = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            else if (path.Equals("%DOWNLOADS%", StringComparison.OrdinalIgnoreCase))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            else if (path.Equals("%DOCUMENTS%", StringComparison.OrdinalIgnoreCase))
                path = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            else if (path.Equals("%TEMP%", StringComparison.OrdinalIgnoreCase))
                path = Path.GetTempPath();

            // Special case: empty/root path -> list all active drives with volume info
            DirectoryEntryData[] entries;
            if (string.IsNullOrWhiteSpace(path) || path == "\\" || path == "/")
            {
                entries = DriveInfo.GetDrives()
                    .Where(d => d.IsReady)
                    .Select(d =>
                    {
                        var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel;
                        var freeGb = d.AvailableFreeSpace / 1_073_741_824L;
                        var totalGb = d.TotalSize / 1_073_741_824L;
                        var displayName = $"{d.Name} [{label}] ({freeGb} GB free of {totalGb} GB)";
                        return new DirectoryEntryData(displayName, d.Name, true, d.TotalSize, DateTime.MinValue);
                    })
                    .ToArray();
                path = "\\";
            }
            else
            {
                var dirInfo = new DirectoryInfo(path);
                var list    = new List<DirectoryEntryData>();

                // Subdirectories
                foreach (var dir in dirInfo.EnumerateDirectories())
                {
                    try { list.Add(new DirectoryEntryData(dir.Name, dir.FullName, true, 0, dir.LastWriteTime)); }
                    catch { }
                }
                // Files
                foreach (var file in dirInfo.EnumerateFiles())
                {
                    try { list.Add(new DirectoryEntryData(file.Name, file.FullName, false, file.Length, file.LastWriteTime)); }
                    catch { }
                }
                entries = list.ToArray();
            }

            var response = new DirectoryListResponseMessage(path, entries, null);
            await MessageFraming.WriteFrameAsync(_stream, MessageType.DirectoryListResponse,
                JsonSerializer.SerializeToUtf8Bytes(response), ct);
        }
        catch (Exception ex)
        {
            var response = new DirectoryListResponseMessage(path, Array.Empty<DirectoryEntryData>(), ex.Message);
            await MessageFraming.WriteFrameAsync(_stream, MessageType.DirectoryListResponse,
                JsonSerializer.SerializeToUtf8Bytes(response), ct);
        }
    }

    private static void HandleFileDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                // Clear read-only attributes inside directory so deletion succeeds cleanly
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
                File.Delete(path);
            }
            Console.WriteLine($"[FileDelete] Deleted: {path}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FileDelete] Failed: {ex.Message}");
        }
    }

    private void CleanupIncomingUploads()
    {
        foreach (var kv in _incomingUploads.ToArray())
        {
            if (_incomingUploads.TryRemove(kv.Key, out var transfer))
                transfer.Dispose();
        }
    }

    private async Task FrameSendLoopAsync(CancellationToken ct)
    {
        const int targetFps = 10;
        var frameInterval = TimeSpan.FromMilliseconds(1000.0 / targetFps);
        var heartbeatInterval = TimeSpan.FromSeconds(5);
        var lastHeartbeat = DateTime.UtcNow;

        // Adaptive quality: start at 55, reduce if frames take too long to send
        long jpegQuality = 55;
        const long minQuality = 20;
        const long maxQuality = 75;
        int emptyFrameStreak = 0;

        while (!ct.IsCancellationRequested && _stream is not null)
        {
            var sendStart = DateTime.UtcNow;

            try
            {
                if (_streamScreenFrames)
                {
                    byte[] frameBytes = Array.Empty<byte>();
                    try
                    {
                        frameBytes = _capture.CaptureFrameAsJpeg(quality: jpegQuality);
                    }
                    catch
                    {
                        frameBytes = Array.Empty<byte>();
                    }

                    // If DXGI returned empty (either stationary screen on initial connect or DXGI unavailable),
                    // use GDI fallback on frame 1 or periodically every ~1s so the Viewer screen is always live!
                    if (frameBytes.Length == 0)
                    {
                        emptyFrameStreak++;
                        if (emptyFrameStreak == 1 || emptyFrameStreak >= targetFps)
                        {
                            emptyFrameStreak = 1;
                            try { frameBytes = _gdiFallback.CaptureFrameAsJpeg(quality: jpegQuality); }
                            catch { }
                        }
                    }
                    else
                    {
                        emptyFrameStreak = 0;
                    }

                    if (frameBytes.Length > 0)
                    {
                        await MessageFraming.WriteFrameAsync(_stream, MessageType.FrameData, frameBytes, ct);
                    }

                    var sendTime = DateTime.UtcNow - sendStart;

                    // Adaptive quality: if sending takes more than half the frame interval,
                    // reduce quality to save bandwidth. If fast, increase quality.
                    if (sendTime > frameInterval * 0.5 && jpegQuality > minQuality)
                    {
                        jpegQuality = Math.Max(minQuality, jpegQuality - 5);
                    }
                    else if (sendTime < frameInterval * 0.2 && jpegQuality < maxQuality)
                    {
                        jpegQuality = Math.Min(maxQuality, jpegQuality + 2);
                    }
                }

                // Send heartbeat every 5 seconds
                if (DateTime.UtcNow - lastHeartbeat > heartbeatInterval)
                {
                    await MessageFraming.WriteFrameAsync(_stream, MessageType.Heartbeat,
                        Array.Empty<byte>(), ct);
                    lastHeartbeat = DateTime.UtcNow;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Never let a transient capture error crash RunSessionAsync!
                Console.WriteLine($"[FrameSendLoop] Capture warning: {ex.Message}");
            }

            // Sleep for the remaining frame time
            var elapsed = DateTime.UtcNow - sendStart;
            var remaining = frameInterval - elapsed;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, ct);
            }
        }
    }

    private async Task InputReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _stream is not null)
        {
            var (type, payload) = await MessageFraming.ReadFrameAsync(_stream, ct);

            switch (type)
            {
                case MessageType.MouseMove:
                    var move = JsonSerializer.Deserialize<MouseMoveMessage>(payload);
                    _input.MoveMouse(move.X, move.Y);
                    break;

                case MessageType.MouseButton:
                    var btn = JsonSerializer.Deserialize<MouseButtonMessage>(payload);
                    _input.ClickMouse(btn.Button, btn.Action, btn.X, btn.Y);
                    break;

                case MessageType.MouseWheel:
                    var wheel = JsonSerializer.Deserialize<MouseWheelMessage>(payload);
                    _input.ScrollMouse(wheel.DeltaY);
                    break;

                case MessageType.KeyEvent:
                    var key = JsonSerializer.Deserialize<KeyEventMessage>(payload);
                    _input.SendKey(key.VirtualKeyCode, key.Action);
                    break;

                case MessageType.MonitorSelect:
                    var monSelect = JsonSerializer.Deserialize<MonitorSelectMessage>(payload);
                    if (monSelect.MonitorIndex == -99)
                    {
                        _streamScreenFrames = false;
                        TrimWorkingSetMemory();
                    }
                    else
                    {
                        _streamScreenFrames = true;
                        _capture.SelectMonitor(monSelect.MonitorIndex);
                        _gdiFallback.SelectMonitor(monSelect.MonitorIndex);
                    }
                    break;

                case MessageType.ShellInput:
                    var shellInput = JsonSerializer.Deserialize<ShellInputMessage>(payload);
                    await HandleShellInputAsync(shellInput.Input, ct);
                    break;

                case MessageType.StatsRequest:
                    var statsReq = JsonSerializer.Deserialize<StatsRequestMessage>(payload);
                    if (statsReq.Enable) StartStats(ct);
                    else StopStats();
                    break;

                case MessageType.DeviceInfoRequest:
                    await SendDeviceInfoAsync(ct);
                    await SendSystemInventoryAsync(ct);
                    break;

                case MessageType.KillProcess:
                    var killReq = JsonSerializer.Deserialize<KillProcessMessage>(payload);
                    try
                    {
                        var proc = Process.GetProcessById(killReq.Pid);
                        proc.Kill(entireProcessTree: true);
                        Console.WriteLine($"[HostAgent] Terminated process {killReq.Pid} ({proc.ProcessName})");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[HostAgent] Failed to kill process {killReq.Pid}: {ex.Message}");
                    }
                    break;

                case MessageType.SetSilentMode:
                    var silentReq = JsonSerializer.Deserialize<SetSilentModeMessage>(payload);
                    if (_allowRemoteSilentMode)
                    {
                        _silentMode = silentReq.Silent;
                        Console.WriteLine($"[HostAgent] Silent mode set to {_silentMode} by remote admin");
                    }
                    break;

                case MessageType.DirectoryList:
                    var dirReq = JsonSerializer.Deserialize<DirectoryListMessage>(payload);
                    await HandleDirectoryListAsync(dirReq.Path, ct);
                    break;

                case MessageType.FileDelete:
                    var delReq = JsonSerializer.Deserialize<FileDeleteMessage>(payload);
                    HandleFileDelete(delReq.Path);
                    break;

                case MessageType.FileTransferRequest:
                    var ftReq = JsonSerializer.Deserialize<FileTransferRequestMessage>(payload);
                    // If FileSize == 0 and DestinationPath points to an existing file on Host, Viewer is DOWNLOADING it.
                    if (ftReq.FileSize == 0 && !string.IsNullOrEmpty(ftReq.DestinationPath) && File.Exists(ftReq.DestinationPath))
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                Console.WriteLine($"[FileTransfer] Sending file to viewer: {ftReq.DestinationPath} (id={ftReq.TransferId})");
                                await _fileTransfer.SendFileAsync(_stream!, ftReq.DestinationPath, null,
                                    progress: null, ct: ct, transferId: ftReq.TransferId, sendRequest: false);
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"[FileTransfer] Send error: {ex.Message}");
                                try
                                {
                                    var cancel = new FileTransferCancelMessage(ftReq.TransferId, ex.Message);
                                    await MessageFraming.WriteFrameAsync(_stream!, MessageType.FileTransferCancel,
                                        JsonSerializer.SerializeToUtf8Bytes(cancel), CancellationToken.None);
                                }
                                catch { }
                            }
                        }, ct);
                    }
                    else
                    {
                        // Viewer is UPLOADING a file TO Host - register push receiver (no competing ReadFrameAsync!)
                        try
                        {
                            var saveDir = string.IsNullOrWhiteSpace(ftReq.DestinationPath) || ftReq.DestinationPath == "\\"
                                ? Path.GetTempPath()
                                : ftReq.DestinationPath;
                            var incoming = new IncomingFileTransfer(ftReq.TransferId, ftReq.FileName, saveDir);
                            _incomingUploads[ftReq.TransferId] = incoming;
                            Console.WriteLine($"[FileTransfer] Receiving upload '{ftReq.FileName}' -> {incoming.SavePath} (id={ftReq.TransferId})");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[FileTransfer] Upload init error: {ex.Message}");
                            var cancel = new FileTransferCancelMessage(ftReq.TransferId, ex.Message);
                            await MessageFraming.WriteFrameAsync(_stream!, MessageType.FileTransferCancel,
                                JsonSerializer.SerializeToUtf8Bytes(cancel), ct);
                        }
                    }
                    break;

                case MessageType.FileTransferData:
                    var ftChunk = JsonSerializer.Deserialize<FileTransferDataMessage>(payload);
                    if (_incomingUploads.TryGetValue(ftChunk.TransferId, out var activeUpload))
                        activeUpload.OnChunk(ftChunk);
                    break;

                case MessageType.FileTransferComplete:
                    var ftDone = JsonSerializer.Deserialize<FileTransferCompleteMessage>(payload);
                    if (_incomingUploads.TryRemove(ftDone.TransferId, out var finishedUpload))
                    {
                        finishedUpload.OnComplete(ftDone);
                        Console.WriteLine($"[FileTransfer] Upload completed: {finishedUpload.SavePath}");
                    }
                    break;

                case MessageType.FileTransferCancel:
                    var ftCancel = JsonSerializer.Deserialize<FileTransferCancelMessage>(payload);
                    if (_incomingUploads.TryRemove(ftCancel.TransferId, out var cancelledUpload))
                        cancelledUpload.OnCancel(ftCancel.Reason);
                    break;

                case MessageType.CameraListRequest:
                    _ = Task.Run(() => SendCameraListAsync(ct), ct);
                    break;

                case MessageType.CameraStart:
                    _ = Task.Run(() => HandleCameraStartAsync(payload, ct), ct);
                    break;

                case MessageType.CameraStop:
                    try { _camera.StopPreview(); } catch { }
                    _cameraAuthorized = false;
                    _cameraAuthorizedDeviceId = null;
                    CameraStateChanged?.Invoke(this, false);
                    await SendCameraStatusAsync(false, null, null, ct);
                    break;

                case MessageType.CameraSnapshot:
                    await HandleCameraSnapshotAsync(payload, ct);
                    break;

                case MessageType.RemoteDesktopRequest:
                    _ = Task.Run(() => HandleRemoteDesktopRequestAsync(payload, ct), ct);
                    break;

                case MessageType.RemoteDesktopStart:
                    await HandleRemoteDesktopStartAsync(payload, ct);
                    break;

                case MessageType.RemoteDesktopStop:
                    HandleRemoteDesktopStopFromViewer(payload);
                    break;

                case MessageType.RemoteDesktopInput:
                    HandleRemoteDesktopInput(payload);
                    break;

                case MessageType.TunnelRequest:
                    _ = Task.Run(() => HandleTunnelRequestAsync(payload, ct), ct);
                    break;

                case MessageType.TunnelStop:
                    HandleTunnelStopFromViewer(payload);
                    break;

                case MessageType.TunnelConnOpen:
                    _ = Task.Run(() => HandleTunnelConnOpenAsync(payload, ct), ct);
                    break;

                case MessageType.TunnelConnData:
                    HandleTunnelConnData(payload);
                    break;

                case MessageType.TunnelConnClose:
                    HandleTunnelConnClose(payload);
                    break;

                case MessageType.WebWorkspaceRequest:
                    _ = Task.Run(() => HandleWebWorkspaceRequestAsync(payload, ct), ct);
                    break;

                case MessageType.WebWorkspaceStop:
                    HandleWebWorkspaceStopFromViewer(payload);
                    break;

                case MessageType.WebWorkspaceInput:
                    _ = Task.Run(() => HandleWebWorkspaceInputAsync(payload, ct), ct);
                    break;

                case MessageType.WebWorkspaceCommand:
                    _ = Task.Run(() => HandleWebWorkspaceCommandAsync(payload, ct), ct);
                    break;

                case MessageType.ChildDesktopRequest:
                    _ = Task.Run(() => HandleChildDesktopRequestAsync(payload, ct), ct);
                    break;

                case MessageType.ChildDesktopStop:
                    HandleChildDesktopStopFromViewer(payload);
                    break;

                case MessageType.ChildDesktopInput:
                    _ = Task.Run(() => HandleChildDesktopInputAsync(payload, ct), ct);
                    break;

                case MessageType.Heartbeat:
                    break;

                case MessageType.Disconnect:
                case MessageType.DisconnectFromHost:
                    return;
            }
        }
    }

    // -------------------------------------------------------------------------
    // CAMERA
    // -------------------------------------------------------------------------

    /// <summary>Local tray action: immediately stops capture and revokes the current camera grant.</summary>
    public void RevokeCameraAccess()
    {
        _camera.StopPreview();
        _cameraAuthorized = false;
        _cameraAuthorizedDeviceId = null;
        CameraStateChanged?.Invoke(this, false);
        _ = Task.Run(() => SendCameraStatusAsync(false, null, "Camera access was stopped locally on the Host.", CancellationToken.None));
    }

    private async Task SendCameraListAsync(CancellationToken ct)
    {
        if (_stream is null) return;
        try
        {
            var discovered = CameraDevices.Enumerate(out string? diagnostic);
            CameraDeviceData[] devices = discovered.ToArray();

            if (devices.Length == 0)
                Console.WriteLine($"[HostAgent] Camera discovery returned no devices. {diagnostic ?? "No additional diagnostic was provided."}");
            else
                Console.WriteLine($"[HostAgent] Camera discovery found {devices.Length} device(s).");

            var resp = new CameraListResponseMessage(
                devices,
                devices.Length == 0 ? diagnostic ?? "No cameras were detected by Windows DirectShow." : null);
            await MessageFraming.WriteFrameAsync(_stream, MessageType.CameraListResponse,
                JsonSerializer.SerializeToUtf8Bytes(resp), ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HostAgent] SendCameraList error: {ex.Message}");
        }
    }

    private async Task HandleCameraStartAsync(byte[] payload, CancellationToken ct)
    {
        if (!await _cameraStartGate.WaitAsync(0, ct))
        {
            await SendCameraStatusAsync(false, null, "A camera start request is already awaiting approval.", ct);
            return;
        }

        string? deviceId = null;
        try
        {
            var req = JsonSerializer.Deserialize<CameraStartMessage>(payload);
            if (string.IsNullOrWhiteSpace(req.DeviceId))
                throw new InvalidDataException("Invalid camera request.");

            deviceId = req.DeviceId;
            var device = CameraDevices.Enumerate().FirstOrDefault(d =>
                string.Equals(d.Id, req.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(device.Id))
                throw new InvalidOperationException("The selected camera is no longer available.");

            // A new device always requires a fresh local approval. Silent/unattended session
            // settings never authorize camera access.
            if (!_cameraAuthorized || !string.Equals(_cameraAuthorizedDeviceId, device.Id, StringComparison.OrdinalIgnoreCase))
            {
                _camera.StopPreview();
                _cameraAuthorized = false;
                _cameraAuthorizedDeviceId = null;
                if (DateTime.UtcNow - _lastCameraConsentDeniedUtc < TimeSpan.FromSeconds(5))
                {
                    await SendCameraStatusAsync(false, null, "Camera access was recently denied. Wait a few seconds before requesting again.", ct);
                    return;
                }
                bool approved = ConsentDialog.RequestCameraConsent(device.Name, "start live video", _interactiveCameraConsentAvailable);
                Console.WriteLine($"[HostAgent] Camera permission {(approved ? "APPROVED" : "DENIED")} for '{device.Name}' at {DateTimeOffset.UtcNow:O}.");
                if (!approved)
                {
                    _lastCameraConsentDeniedUtc = DateTime.UtcNow;
                    await SendCameraStatusAsync(false, null, "Camera access was denied or local consent is unavailable.", ct);
                    return;
                }
                _cameraAuthorized = true;
                _cameraAuthorizedDeviceId = device.Id;
            }

            var formats = device.Formats ?? Array.Empty<CameraFormatData>();
            var match = formats.FirstOrDefault(f => f.Width == req.Width && f.Height == req.Height && f.Fps == req.Fps);
            if (match.Width <= 0 || match.Height <= 0)
                match = formats.OrderByDescending(f => f.Width * f.Height).FirstOrDefault();
            if (match.Width <= 0 || match.Height <= 0)
                throw new InvalidOperationException("The camera did not advertise a usable video format.");

            _camera.StopPreview();
            _camera.FrameEncoded -= OnCameraFrameEncoded;
            _camera.FrameEncoded += OnCameraFrameEncoded;
            _camera.StreamFailed -= OnCameraStreamFailed;
            _camera.StreamFailed += OnCameraStreamFailed;
            _camera.StartPreview(device.Id, match.SubType, match.Width, match.Height, match.Fps);
            CameraStateChanged?.Invoke(this, true);
            await SendCameraStatusAsync(true, device.Id, null, ct);
        }
        catch (Exception ex)
        {
            _camera.StopPreview();
            _cameraAuthorized = false;
            _cameraAuthorizedDeviceId = null;
            CameraStateChanged?.Invoke(this, false);
            Console.WriteLine($"[HostAgent] Camera start error: {ex.Message}");
            await SendCameraStatusAsync(false, null, ex.Message, ct);
        }
        finally
        {
            _cameraStartGate.Release();
        }
    }

    private async Task HandleCameraSnapshotAsync(byte[] payload, CancellationToken ct)
    {
        string deviceId = "";
        try
        {
            var req = JsonSerializer.Deserialize<CameraSnapshotMessage>(payload);
            deviceId = req.DeviceId ?? "";
            if (!_cameraAuthorized || !_camera.IsStreaming ||
                !string.Equals(_cameraAuthorizedDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Camera snapshot requires an approved, active camera stream.");
            byte[]? jpeg = await _camera.SnapshotAsync(deviceId, ct);
            var resp = new CameraSnapshotResponseMessage(deviceId, jpeg,
                jpeg is null ? "No frame available" : null);
            await SendCameraPayloadAsync(MessageType.CameraSnapshotResponse, resp, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HostAgent] Camera snapshot error: {ex.Message}");
            var resp = new CameraSnapshotResponseMessage(deviceId, null, ex.Message);
            await SendCameraPayloadAsync(MessageType.CameraSnapshotResponse, resp, ct);
        }
    }

    private async Task SendCameraStatusAsync(bool streaming, string? deviceId, string? error, CancellationToken ct)
    {
        var msg = new CameraStatusMessage(streaming, deviceId, error);
        await SendCameraPayloadAsync(MessageType.CameraStatus, msg, ct);
    }

    private async Task SendCameraPayloadAsync<T>(MessageType type, T msg, CancellationToken ct)
    {
        if (_stream is null) return;
        try
        {
            await MessageFraming.WriteFrameAsync(_stream, type,
                JsonSerializer.SerializeToUtf8Bytes(msg), ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HostAgent] Camera send {type} error: {ex.Message}");
        }
    }

    private void OnCameraFrameEncoded(byte[] payload)
    {
        if (!_cameraAuthorized || !_inActiveSession || Interlocked.Exchange(ref _cameraFrameSendPending, 1) != 0)
            return; // Drop stale frames rather than queueing video when the network is slower than capture.
        _ = SendCameraFrameAsync(payload);
    }

    private async Task SendCameraFrameAsync(byte[] payload)
    {
        try
        {
            var stream = _stream;
            if (stream is not null && _cameraAuthorized && _inActiveSession && ReferenceEquals(stream, _stream))
                await MessageFraming.WriteFrameAsync(stream, MessageType.CameraFrame, payload, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HostAgent] Camera frame send error: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _cameraFrameSendPending, 0);
        }
    }

    private void OnCameraStreamFailed(string reason)
    {
        Console.WriteLine($"[HostAgent] Camera stream failed: {reason}");
        _camera.StopPreview();
        _cameraAuthorized = false;
        _cameraAuthorizedDeviceId = null;
        CameraStateChanged?.Invoke(this, false);
        _ = Task.Run(() => SendCameraStatusAsync(false, null, reason, CancellationToken.None));
    }

    // -------------------------------------------------------------------------
    // CONSENT-BASED REMOTE DESKTOP (VNC)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Local tray / floating-banner action: immediately stops Remote Desktop streaming,
    /// releases all held remote inputs, revokes authorization, and notifies the Viewer.
    /// </summary>
    public void RevokeRemoteDesktop(string reason = "Stopped by local user on Host.")
    {
        StopRemoteDesktopLocal(reason, revokedByHost: true, notifyViewer: true);
    }

    /// <summary>
    /// Local session-window action: downgrades an active VIEW_AND_CONTROL session back to VIEW_ONLY,
    /// releases all held keys/buttons, and notifies the Viewer without stopping the visual stream.
    /// </summary>
    public void DowngradeRemoteDesktopToViewOnly(string reason = "Local user switched session to VIEW ONLY.")
    {
        if (!_remoteDesktopAuth.DowngradeToViewOnly(reason)) return;
        _remoteDesktopInput.ReleaseAllHeldInputs();
        RemoteDesktopStateChanged?.Invoke(this, (
            RemoteDesktopAccessMode.ViewOnly,
            _remoteDesktopAuth.ActiveOperatorDisplayName,
            _remoteDesktopAuth.SharedWindowTitle));

        var sid = _remoteDesktopAuth.ActiveSessionId ?? Guid.Empty.ToString("D");
        var statusMsg = new RemoteDesktopStatusMessage(
            RemoteDesktopProtocol.ProtocolVersion,
            sid,
            RemoteDesktopSessionState.ActiveViewOnly,
            RemoteDesktopAccessMode.ViewOnly,
            reason,
            ExpiresAtUtc: _remoteDesktopAuth.ExpiresAtUtc);

        _ = Task.Run(() => SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopStatus, statusMsg, CancellationToken.None));
    }

    private void StopRemoteDesktopLocal(string reason, bool revokedByHost, bool notifyViewer)
    {
        _remoteDesktopService.StopStreaming();
        _remoteDesktopInput.ReleaseAllHeldInputs();
        var stoppedSessionId = _remoteDesktopAuth.EndSession(reason, revokedByHost);
        RemoteDesktopStateChanged?.Invoke(this, (RemoteDesktopAccessMode.None, null, null));

        if (notifyViewer && _stream is not null)
        {
            var sid = stoppedSessionId ?? Guid.Empty.ToString("D");
            var stopMsg = new RemoteDesktopStopMessage(
                RemoteDesktopProtocol.ProtocolVersion,
                sid,
                reason,
                revokedByHost);
            var statusMsg = new RemoteDesktopStatusMessage(
                RemoteDesktopProtocol.ProtocolVersion,
                sid,
                revokedByHost ? RemoteDesktopSessionState.Revoked : RemoteDesktopSessionState.Disconnected,
                RemoteDesktopAccessMode.None,
                reason);

            _ = Task.Run(async () =>
            {
                await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopStop, stopMsg, CancellationToken.None);
                await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopStatus, statusMsg, CancellationToken.None);
            });
        }
    }

    private async Task HandleRemoteDesktopRequestAsync(byte[] payload, CancellationToken ct)
    {
        if (!await _remoteDesktopRequestGate.WaitAsync(0, ct))
        {
            var busyDenial = new RemoteDesktopDenialMessage(
                RemoteDesktopProtocol.ProtocolVersion,
                Guid.Empty.ToString("D"),
                RemoteDesktopAccessMode.None,
                "Another Remote Desktop approval prompt is already active on the Host.");
            await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopDenial, busyDenial, ct);
            return;
        }

        try
        {
            var req = JsonSerializer.Deserialize<RemoteDesktopRequestMessage>(payload);
            var result = _remoteDesktopAuth.HandleRequest(req);

            if (!result.Approved)
            {
                var denial = new RemoteDesktopDenialMessage(
                    RemoteDesktopProtocol.ProtocolVersion,
                    req.SessionId,
                    req.RequestedMode,
                    result.DenialReason ?? "Remote Desktop request was denied.");
                await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopDenial, denial, ct);

                // If escalation failed while VIEW_ONLY is still active, re-affirm VIEW_ONLY status cleanly.
                if (req.IsEscalation && _remoteDesktopAuth.ActiveMode == RemoteDesktopAccessMode.ViewOnly)
                {
                    var bounds = _remoteDesktopService.GetActiveBounds(req.MonitorIndex, _remoteDesktopAuth.SharedWindowHandle);
                    await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopStatus, new RemoteDesktopStatusMessage(
                        RemoteDesktopProtocol.ProtocolVersion,
                        req.SessionId,
                        RemoteDesktopSessionState.ActiveViewOnly,
                        RemoteDesktopAccessMode.ViewOnly,
                        result.DenialReason ?? "Escalation denied; session remains VIEW_ONLY.",
                        bounds.Width,
                        bounds.Height,
                        _remoteDesktopAuth.ExpiresAtUtc), ct);
                }
                else
                {
                    RemoteDesktopStateChanged?.Invoke(this, (RemoteDesktopAccessMode.None, null, null));
                }
                return;
            }

            var sharedHwnd = _remoteDesktopAuth.SharedWindowHandle;
            var sharedTitle = _remoteDesktopAuth.SharedWindowTitle;
            var monBounds = _remoteDesktopService.GetActiveBounds(req.MonitorIndex, sharedHwnd);
            _remoteDesktopInput.UpdateMonitorBounds(monBounds.OffsetX, monBounds.OffsetY, monBounds.Width, monBounds.Height);

            var approval = new RemoteDesktopApprovalMessage(
                RemoteDesktopProtocol.ProtocolVersion,
                req.SessionId,
                result.GrantedMode,
                req.OperatorId,
                result.ExpiresAtUtc ?? DateTimeOffset.UtcNow.AddHours(4),
                monBounds.Width,
                monBounds.Height,
                req.MonitorIndex);

            await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopApproval, approval, ct);

            var activeState = result.GrantedMode == RemoteDesktopAccessMode.ViewAndControl
                ? RemoteDesktopSessionState.ActiveViewAndControl
                : RemoteDesktopSessionState.ActiveViewOnly;

            var scopeSuffix = string.IsNullOrWhiteSpace(sharedTitle)
                ? "Full Screen"
                : $"Window: {sharedTitle}";

            await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopStatus, new RemoteDesktopStatusMessage(
                RemoteDesktopProtocol.ProtocolVersion,
                req.SessionId,
                activeState,
                result.GrantedMode,
                result.GrantedMode == RemoteDesktopAccessMode.ViewAndControl
                    ? $"Authorized for VIEW & CONTROL ({scopeSuffix})"
                    : $"Authorized for VIEW ONLY ({scopeSuffix})",
                monBounds.Width,
                monBounds.Height,
                result.ExpiresAtUtc), ct);

            // Show persistent, minimizable Host Session Control Window & tray status.
            RemoteDesktopStateChanged?.Invoke(this, (result.GrantedMode, _remoteDesktopAuth.ActiveOperatorDisplayName, sharedTitle));

            // Start streaming immediately if this was a fresh approval (escalation keeps existing stream running).
            if (!req.IsEscalation)
            {
                _remoteDesktopService.StartStreaming(
                    req.SessionId,
                    req.MonitorIndex,
                    targetFps: 15,
                    quality: 60,
                    sharedWindowHandle: sharedHwnd,
                    sendFrameAsync: SendRemoteDesktopFrameBytesAsync,
                    onBoundsUpdated: (ox, oy, w, h) => _remoteDesktopInput.UpdateMonitorBounds(ox, oy, w, h),
                    onSessionTerminated: reason => StopRemoteDesktopLocal(reason, revokedByHost: true, notifyViewer: true));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RemoteDesktop] Request handling error: {ex.Message}");
            StopRemoteDesktopLocal($"Remote Desktop error: {ex.Message}", revokedByHost: false, notifyViewer: true);
        }
        finally
        {
            _remoteDesktopRequestGate.Release();
        }
    }

    private async Task HandleRemoteDesktopStartAsync(byte[] payload, CancellationToken ct)
    {
        try
        {
            var start = JsonSerializer.Deserialize<RemoteDesktopStartMessage>(payload);
            if (!_remoteDesktopAuth.ValidateStart(start, out var reason))
            {
                await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopStatus, new RemoteDesktopStatusMessage(
                    RemoteDesktopProtocol.ProtocolVersion,
                    start.SessionId,
                    RemoteDesktopSessionState.Error,
                    _remoteDesktopAuth.ActiveMode,
                    reason ?? "Unauthorized RemoteDesktopStart."), ct);
                return;
            }

            var monBounds = _remoteDesktopService.GetMonitorBounds(start.MonitorIndex);
            _remoteDesktopInput.UpdateMonitorBounds(monBounds.OffsetX, monBounds.OffsetY, monBounds.Width, monBounds.Height);
            _remoteDesktopService.UpdateConfiguration(start.MonitorIndex, start.TargetFps, start.Quality);

            var activeState = _remoteDesktopAuth.ActiveMode == RemoteDesktopAccessMode.ViewAndControl
                ? RemoteDesktopSessionState.ActiveViewAndControl
                : RemoteDesktopSessionState.ActiveViewOnly;

            await SendRemoteDesktopPayloadAsync(MessageType.RemoteDesktopStatus, new RemoteDesktopStatusMessage(
                RemoteDesktopProtocol.ProtocolVersion,
                start.SessionId,
                activeState,
                _remoteDesktopAuth.ActiveMode,
                $"Monitor {start.MonitorIndex + 1} ({monBounds.Width}×{monBounds.Height})",
                monBounds.Width,
                monBounds.Height,
                _remoteDesktopAuth.ExpiresAtUtc), ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RemoteDesktop] Start/config error: {ex.Message}");
        }
    }

    private void HandleRemoteDesktopStopFromViewer(byte[] payload)
    {
        string reason = "Viewer disconnected Remote Desktop.";
        try
        {
            var stop = JsonSerializer.Deserialize<RemoteDesktopStopMessage>(payload);
            if (!string.IsNullOrWhiteSpace(stop.Reason)) reason = stop.Reason;
        }
        catch { }

        StopRemoteDesktopLocal(reason, revokedByHost: false, notifyViewer: false);
    }

    private void HandleRemoteDesktopInput(byte[] payload)
    {
        try
        {
            var input = JsonSerializer.Deserialize<RemoteDesktopInputMessage>(payload);
            if (!_remoteDesktopAuth.ValidateInput(input, _remoteDesktopAuth.ActiveOperatorId, out _))
                return; // Authoritative Host-side rejection (VIEW_ONLY, expired, or invalid SessionId)

            _remoteDesktopInput.Apply(input);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RemoteDesktop] Input error: {ex.Message}");
        }
    }

    private async Task SendRemoteDesktopFrameBytesAsync(byte[] framePayload, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null || !_inActiveSession) return;
        try
        {
            await MessageFraming.WriteFrameAsync(stream, MessageType.RemoteDesktopFrame, framePayload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[RemoteDesktop] Frame send error: {ex.Message}");
        }
    }

    private async Task SendRemoteDesktopPayloadAsync<T>(MessageType type, T msg, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null) return;
        try
        {
            await MessageFraming.WriteFrameAsync(stream, type, JsonSerializer.SerializeToUtf8Bytes(msg), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[RemoteDesktop] Send {type} error: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // CONSENTED TCP TUNNELS (Web / Intranet / Multi-Session RDP)
    // -------------------------------------------------------------------------

    /// <summary>Local tray action: immediately closes all active tunnels and notifies Viewer.</summary>
    public void RevokeAllTunnels(string reason = "Stopped by local user on Host.")
    {
        StopAllTunnelsLocal(reason, revokedByHost: true, notifyViewer: true);
    }

    private void StopAllTunnelsLocal(string reason, bool revokedByHost, bool notifyViewer)
    {
        bool hadAny = _tunnels.ActiveTunnelCount > 0;
        _tunnels.StopAllTunnels();
        TunnelsStateChanged?.Invoke(this, 0);

        if (notifyViewer && hadAny && _stream is not null)
        {
            var stopMsg = new TunnelStopMessage(TunnelProtocol.ProtocolVersion, "", reason, revokedByHost);
            _ = Task.Run(() => SendTunnelPayloadAsync(MessageType.TunnelStop, stopMsg, CancellationToken.None));
        }
    }

    private async Task HandleTunnelRequestAsync(byte[] payload, CancellationToken ct)
    {
        if (!await _tunnelRequestGate.WaitAsync(0, ct))
        {
            var busy = new TunnelDenialMessage(TunnelProtocol.ProtocolVersion, Guid.Empty.ToString("D"), "", 0,
                "Another tunnel approval prompt is already open on the Host.");
            await SendTunnelPayloadAsync(MessageType.TunnelDenial, busy, ct);
            return;
        }

        try
        {
            var req = JsonSerializer.Deserialize<TunnelRequestMessage>(payload);
            var (valid, err) = TunnelProtocol.ValidateRequest(req);
            if (!valid || !Guid.TryParse(req.TunnelId, out var tunnelGuid))
            {
                await SendTunnelPayloadAsync(MessageType.TunnelDenial, new TunnelDenialMessage(
                    TunnelProtocol.ProtocolVersion, req.TunnelId, req.TargetHost, req.TargetPort,
                    err ?? "Invalid tunnel request."), ct);
                return;
            }

            bool interactive = _interactiveCameraConsentAvailable && Environment.UserInteractive;
            var opDisplay = string.IsNullOrWhiteSpace(req.OperatorDisplayName) ? req.OperatorId : req.OperatorDisplayName;
            bool approved = ConsentDialog.RequestTunnelConsent(
                opDisplay, req.OperatorId, req.TargetHost, req.TargetPort, req.Label, interactive);

            Console.WriteLine($"[Tunnels] Permission {(approved ? "APPROVED" : "DENIED")} for {req.TargetHost}:{req.TargetPort} (Operator={req.OperatorId})");

            if (!approved)
            {
                await SendTunnelPayloadAsync(MessageType.TunnelDenial, new TunnelDenialMessage(
                    TunnelProtocol.ProtocolVersion, req.TunnelId, req.TargetHost, req.TargetPort,
                    interactive
                        ? "Local user denied the tunnel request."
                        : "Tunnels require explicit local approval on an interactive desktop and are disabled in Windows Service mode."), ct);
                return;
            }

            _tunnels.RegisterApprovedTunnel(tunnelGuid, req.TargetHost, req.TargetPort, req.OperatorId);
            TunnelsStateChanged?.Invoke(this, _tunnels.ActiveTunnelCount);

            await SendTunnelPayloadAsync(MessageType.TunnelApproval, new TunnelApprovalMessage(
                TunnelProtocol.ProtocolVersion, req.TunnelId, req.TargetHost, req.TargetPort, req.LocalPort, req.OperatorId), ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Tunnels] Request error: {ex.Message}");
        }
        finally
        {
            _tunnelRequestGate.Release();
        }
    }

    private void HandleTunnelStopFromViewer(byte[] payload)
    {
        try
        {
            var stop = JsonSerializer.Deserialize<TunnelStopMessage>(payload);
            if (Guid.TryParse(stop.TunnelId, out var tid) && tid != Guid.Empty)
                _tunnels.StopTunnel(tid);
            else
                _tunnels.StopAllTunnels();
        }
        catch
        {
            _tunnels.StopAllTunnels();
        }
        TunnelsStateChanged?.Invoke(this, _tunnels.ActiveTunnelCount);
    }

    private async Task HandleTunnelConnOpenAsync(byte[] payload, CancellationToken ct)
    {
        try
        {
            var open = JsonSerializer.Deserialize<TunnelConnOpenMessage>(payload);
            if (!Guid.TryParse(open.TunnelId, out var tid) || !Guid.TryParse(open.ConnectionId, out var cid))
                return;

            await _tunnels.OpenConnectionAsync(
                tid,
                cid,
                sendAckAsync: (ack, token) => SendTunnelPayloadAsync(MessageType.TunnelConnAck, ack, token),
                sendDataAsync: (bytes, token) => SendTunnelDataBytesAsync(bytes, token),
                sendCloseAsync: (close, token) => SendTunnelPayloadAsync(MessageType.TunnelConnClose, close, token),
                sessionCt: ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Tunnels] OpenConnection error: {ex.Message}");
        }
    }

    private void HandleTunnelConnData(byte[] payload)
    {
        if (!TunnelDataCodec.TryUnpack(payload, out var tid, out var cid, out var data)) return;
        _tunnels.EnqueueData(tid, cid, data.ToArray());
    }

    private void HandleTunnelConnClose(byte[] payload)
    {
        try
        {
            var close = JsonSerializer.Deserialize<TunnelConnCloseMessage>(payload);
            if (Guid.TryParse(close.ConnectionId, out var cid))
                _tunnels.CompleteConnectionWrites(cid);
        }
        catch { }
    }

    private async Task SendTunnelDataBytesAsync(byte[] dataPayload, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null || !_inActiveSession) return;
        try
        {
            await MessageFraming.WriteFrameAsync(stream, MessageType.TunnelConnData, dataPayload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[Tunnels] Data send error: {ex.Message}");
        }
    }

    private async Task SendTunnelPayloadAsync<T>(MessageType type, T msg, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null) return;
        try
        {
            await MessageFraming.WriteFrameAsync(stream, type, JsonSerializer.SerializeToUtf8Bytes(msg), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[Tunnels] Send {type} error: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // CONSENTED SIDE-BY-SIDE WEB WORKSPACE (Visible Browser + Independent CDP Input)
    // -------------------------------------------------------------------------

    /// <summary>Local banner/tray action: immediately closes the Web Workspace browser and notifies Viewer.</summary>
    public void RevokeWebWorkspace(string reason = "Stopped by local user on Host.")
    {
        StopWebWorkspaceLocal(reason, revokedByHost: true, notifyViewer: true);
    }

    /// <summary>Local banner action: toggles Viewer remote input between active and paused (View Only).</summary>
    public void ToggleWebWorkspaceInput()
    {
        _webWorkspace.ToggleInputEnabled();
    }

    private void StopWebWorkspaceLocal(string reason, bool revokedByHost, bool notifyViewer)
    {
        var activeId = _webWorkspace.ActiveWorkspaceIdString;
        bool wasActive = _webWorkspace.IsActive;
        _ = Task.Run(async () =>
        {
            await _webWorkspace.StopAsync(reason, revokedByHost, notifyEnded: false);
            if (notifyViewer && wasActive && _stream is not null)
            {
                var stopMsg = new WebWorkspaceStopMessage(
                    WebWorkspaceProtocol.ProtocolVersion,
                    activeId,
                    reason,
                    revokedByHost);
                await SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceStop, stopMsg, CancellationToken.None);
            }
        });
    }

    private async Task HandleWebWorkspaceRequestAsync(byte[] payload, CancellationToken ct)
    {
        if (!await _webWorkspaceRequestGate.WaitAsync(0, ct))
        {
            var busy = new WebWorkspaceDenialMessage(
                WebWorkspaceProtocol.ProtocolVersion,
                Guid.Empty.ToString("D"),
                "Another Web Workspace approval prompt is already open on the Host.");
            await SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceDenial, busy, ct);
            return;
        }

        try
        {
            var req = JsonSerializer.Deserialize<WebWorkspaceRequestMessage>(payload);
            var (valid, err) = WebWorkspaceProtocol.ValidateRequest(req);
            if (!valid || !Guid.TryParse(req.WorkspaceId, out var workspaceGuid))
            {
                await SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceDenial, new WebWorkspaceDenialMessage(
                    WebWorkspaceProtocol.ProtocolVersion, req.WorkspaceId, err ?? "Invalid Web Workspace request."), ct);
                return;
            }

            var (_, safeUrl, _) = WebWorkspaceProtocol.TryNormalizeSafeUrl(req.InitialUrl);
            bool interactive = _interactiveCameraConsentAvailable && Environment.UserInteractive;
            var opDisplay = string.IsNullOrWhiteSpace(req.OperatorDisplayName) ? req.OperatorId : req.OperatorDisplayName;

            bool approved = ConsentDialog.RequestWebWorkspaceConsent(opDisplay, req.OperatorId, safeUrl, interactive);
            Console.WriteLine($"[WebWorkspace] Permission {(approved ? "APPROVED" : "DENIED")} for {safeUrl} (Operator={req.OperatorId})");

            if (!approved)
            {
                await SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceDenial, new WebWorkspaceDenialMessage(
                    WebWorkspaceProtocol.ProtocolVersion,
                    req.WorkspaceId,
                    interactive
                        ? "Local user denied the Web Workspace request."
                        : "Web Workspace requires explicit local approval on an interactive desktop and is disabled in Windows Service mode."), ct);
                return;
            }

            var (started, startErr, width, height) = await _webWorkspace.StartAsync(
                workspaceGuid,
                req.OperatorId,
                opDisplay,
                safeUrl,
                sendFrameAsync: SendWebWorkspaceFrameBytesAsync,
                sendStatusAsync: (statusMsg, token) => SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceStatus, statusMsg, token),
                onEnded: (reason, revokedByHost) =>
                {
                    if (_stream is not null)
                    {
                        var stopMsg = new WebWorkspaceStopMessage(
                            WebWorkspaceProtocol.ProtocolVersion,
                            req.WorkspaceId,
                            reason,
                            revokedByHost);
                        _ = Task.Run(() => SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceStop, stopMsg, CancellationToken.None));
                    }
                },
                ct: ct);

            if (!started)
            {
                await SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceDenial, new WebWorkspaceDenialMessage(
                    WebWorkspaceProtocol.ProtocolVersion,
                    req.WorkspaceId,
                    startErr ?? "Could not start Web Workspace browser on Host."), ct);
                return;
            }

            await SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceApproval, new WebWorkspaceApprovalMessage(
                WebWorkspaceProtocol.ProtocolVersion,
                req.WorkspaceId,
                req.OperatorId,
                safeUrl,
                width,
                height), ct);

            await SendWebWorkspacePayloadAsync(MessageType.WebWorkspaceStatus, new WebWorkspaceStatusMessage(
                WebWorkspaceProtocol.ProtocolVersion,
                req.WorkspaceId,
                IsActive: true,
                InputEnabled: true,
                CurrentUrl: safeUrl,
                PageTitle: "Web Workspace",
                ViewportWidth: width,
                ViewportHeight: height,
                Message: "Side-by-side Web Workspace is live (independent input active)."), ct);

            // Start streaming ONLY after approval has been sent so RelayServer and Viewer accept every frame
            await _webWorkspace.StartStreamingAsync(ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WebWorkspace] Request error: {ex.Message}");
        }
        finally
        {
            _webWorkspaceRequestGate.Release();
        }
    }

    private void HandleWebWorkspaceStopFromViewer(byte[] payload)
    {
        string reason = "Stopped by Viewer.";
        try
        {
            var stop = JsonSerializer.Deserialize<WebWorkspaceStopMessage>(payload);
            if (!string.IsNullOrWhiteSpace(stop.Reason)) reason = stop.Reason;
        }
        catch { }

        StopWebWorkspaceLocal(reason, revokedByHost: false, notifyViewer: false);
    }

    private async Task HandleWebWorkspaceInputAsync(byte[] payload, CancellationToken ct)
    {
        try
        {
            var input = JsonSerializer.Deserialize<WebWorkspaceInputMessage>(payload);
            await _webWorkspace.ApplyInputAsync(input, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[WebWorkspace] Input error: {ex.Message}");
        }
    }

    private async Task HandleWebWorkspaceCommandAsync(byte[] payload, CancellationToken ct)
    {
        try
        {
            var cmd = JsonSerializer.Deserialize<WebWorkspaceCommandMessage>(payload);
            await _webWorkspace.ApplyCommandAsync(cmd, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[WebWorkspace] Command error: {ex.Message}");
        }
    }

    private async Task SendWebWorkspaceFrameBytesAsync(byte[] framePayload, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null || !_inActiveSession) return;
        try
        {
            await MessageFraming.WriteFrameAsync(stream, MessageType.WebWorkspaceFrame, framePayload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[WebWorkspace] Frame send error: {ex.Message}");
        }
    }

    private async Task SendWebWorkspacePayloadAsync<T>(MessageType type, T msg, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null) return;
        try
        {
            await MessageFraming.WriteFrameAsync(stream, type, JsonSerializer.SerializeToUtf8Bytes(msg), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[WebWorkspace] Send {type} error: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // CONSENTED SIDE-BY-SIDE CHILD DESKTOP (Windows Child Session via WTS + MsRdpClient)
    // -------------------------------------------------------------------------

    /// <summary>Local window/tray action: immediately closes and logs off the Child Session.</summary>
    public void RevokeChildDesktop(string reason = "Stopped by local user on Host.")
    {
        StopChildDesktopLocal(reason, revokedByHost: true, notifyViewer: true);
    }

    private void StopChildDesktopLocal(string reason, bool revokedByHost, bool notifyViewer)
    {
        var activeId = _childDesktop.ActiveSessionIdString;
        bool wasActive = _childDesktop.IsActive;
        _ = Task.Run(async () =>
        {
            await _childDesktop.StopAsync(reason, revokedByHost, notifyEnded: false);
            if (notifyViewer && wasActive && _stream is not null)
            {
                var stopMsg = new ChildDesktopStopMessage(
                    ChildDesktopProtocol.ProtocolVersion,
                    activeId,
                    reason,
                    revokedByHost);
                await SendChildDesktopPayloadAsync(MessageType.ChildDesktopStop, stopMsg, CancellationToken.None);
            }
        });
    }

    private async Task HandleChildDesktopRequestAsync(byte[] payload, CancellationToken ct)
    {
        if (!await _childDesktopRequestGate.WaitAsync(0, ct))
        {
            var busy = new ChildDesktopDenialMessage(
                ChildDesktopProtocol.ProtocolVersion,
                Guid.Empty.ToString("D"),
                "Another Child Desktop approval prompt is already open on the Host.");
            await SendChildDesktopPayloadAsync(MessageType.ChildDesktopDenial, busy, ct);
            return;
        }

        try
        {
            var req = JsonSerializer.Deserialize<ChildDesktopRequestMessage>(payload);
            var (valid, err) = ChildDesktopProtocol.ValidateRequest(req);
            if (!valid || !Guid.TryParse(req.SessionId, out var sessionGuid))
            {
                await SendChildDesktopPayloadAsync(MessageType.ChildDesktopDenial, new ChildDesktopDenialMessage(
                    ChildDesktopProtocol.ProtocolVersion, req.SessionId, err ?? "Invalid Child Desktop request."), ct);
                return;
            }

            bool interactive = _interactiveCameraConsentAvailable && Environment.UserInteractive;
            var opDisplay = string.IsNullOrWhiteSpace(req.OperatorDisplayName) ? req.OperatorId : req.OperatorDisplayName;

            bool approved = ConsentDialog.RequestChildDesktopConsent(opDisplay, req.OperatorId, interactive);
            Console.WriteLine($"[ChildDesktop] Permission {(approved ? "APPROVED" : "DENIED")} (Operator={req.OperatorId})");

            if (!approved)
            {
                await SendChildDesktopPayloadAsync(MessageType.ChildDesktopDenial, new ChildDesktopDenialMessage(
                    ChildDesktopProtocol.ProtocolVersion,
                    req.SessionId,
                    interactive
                        ? "Local user denied the Child Desktop request."
                        : "Child Desktop requires explicit local approval on an interactive desktop and is disabled in Windows Service mode."), ct);
                return;
            }

            var (started, startErr, childWinSessionId, width, height) = await _childDesktop.StartAsync(
                sessionGuid,
                req.OperatorId,
                opDisplay,
                req.Width,
                req.Height,
                sendFrameAsync: SendChildDesktopFrameBytesAsync,
                sendStatusAsync: (statusMsg, token) => SendChildDesktopPayloadAsync(MessageType.ChildDesktopStatus, statusMsg, token),
                onEnded: (reason, revokedByHost) =>
                {
                    if (_stream is not null)
                    {
                        var stopMsg = new ChildDesktopStopMessage(
                            ChildDesktopProtocol.ProtocolVersion,
                            req.SessionId,
                            reason,
                            revokedByHost);
                        _ = Task.Run(() => SendChildDesktopPayloadAsync(MessageType.ChildDesktopStop, stopMsg, CancellationToken.None));
                    }
                },
                ct: ct);

            if (!started)
            {
                await SendChildDesktopPayloadAsync(MessageType.ChildDesktopDenial, new ChildDesktopDenialMessage(
                    ChildDesktopProtocol.ProtocolVersion,
                    req.SessionId,
                    startErr ?? "Could not start Windows Child Session on Host."), ct);
                return;
            }

            await SendChildDesktopPayloadAsync(MessageType.ChildDesktopApproval, new ChildDesktopApprovalMessage(
                ChildDesktopProtocol.ProtocolVersion,
                req.SessionId,
                req.OperatorId,
                childWinSessionId,
                width,
                height), ct);

            await SendChildDesktopPayloadAsync(MessageType.ChildDesktopStatus, new ChildDesktopStatusMessage(
                ChildDesktopProtocol.ProtocolVersion,
                req.SessionId,
                IsActive: true,
                InputEnabled: true,
                ChildWindowsSessionId: childWinSessionId,
                Width: width,
                Height: height,
                Message: $"Child Desktop active (Windows Session #{childWinSessionId}) - independent native apps ready."), ct);

            // Start streaming ONLY after approval has been transmitted
            _childDesktop.StartStreaming();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ChildDesktop] Request error: {ex.Message}");
        }
        finally
        {
            _childDesktopRequestGate.Release();
        }
    }

    private void HandleChildDesktopStopFromViewer(byte[] payload)
    {
        string reason = "Stopped by Viewer.";
        try
        {
            var stop = JsonSerializer.Deserialize<ChildDesktopStopMessage>(payload);
            if (!string.IsNullOrWhiteSpace(stop.Reason)) reason = stop.Reason;
        }
        catch { }

        StopChildDesktopLocal(reason, revokedByHost: false, notifyViewer: false);
    }

    private async Task HandleChildDesktopInputAsync(byte[] payload, CancellationToken ct)
    {
        try
        {
            var input = JsonSerializer.Deserialize<ChildDesktopInputMessage>(payload);
            await _childDesktop.ApplyInputAsync(input, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[ChildDesktop] Input error: {ex.Message}");
        }
    }

    private async Task SendChildDesktopFrameBytesAsync(byte[] framePayload, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null || !_inActiveSession) return;
        try
        {
            await MessageFraming.WriteFrameAsync(stream, MessageType.ChildDesktopFrame, framePayload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[ChildDesktop] Frame send error: {ex.Message}");
        }
    }

    private async Task SendChildDesktopPayloadAsync<T>(MessageType type, T msg, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null) return;
        try
        {
            await MessageFraming.WriteFrameAsync(stream, type, JsonSerializer.SerializeToUtf8Bytes(msg), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[ChildDesktop] Send {type} error: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // REMOTE SHELL
    // -------------------------------------------------------------------------

    private async Task HandleShellInputAsync(string input, CancellationToken ct)
    {
        if (_stream is null) return;

        // Special signal: Viewer requests elevating host to administrator
        if (input == "##ELEVATE_HOST")
        {
            try
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Verb = "runas",
                        UseShellExecute = true
                    };
                    Process.Start(psi);
                    Console.WriteLine("[HostAgent] Elevated instance launched, exiting current non-elevated host...");
                    Environment.Exit(0);
                }
            }
            catch (Exception ex)
            {
                await SendShellOutputAsync($"[Elevation Error] Could not elevate host: {ex.Message}\n", isError: true, ct);
            }
            return;
        }

        // Special signal or terminal command: permanently stop host and disable watchdog auto-restart
        var trimmedCmd = input.Trim();
        if (trimmedCmd.Equals("##STOP_HOST", StringComparison.OrdinalIgnoreCase) ||
            trimmedCmd.Equals("stop-host", StringComparison.OrdinalIgnoreCase) ||
            trimmedCmd.Equals("uninstall-host", StringComparison.OrdinalIgnoreCase))
        {
            await SendShellOutputAsync("[RemoteAdmin] Disabling watchdog auto-restart and stopping Host...\n", isError: false, ct);
            HostRegistrationHelper.RemoveStartupRegistration();
            await SendShellOutputAsync("[RemoteAdmin] Watchdog scheduled task and auto-start removed. Host terminated permanently.\n", isError: false, ct);
            await SendDisconnectAndCloseAsync();
            Environment.Exit(0);
            return;
        }

        // Special signal: Viewer initializes shell on tab open
        if (input == "##INIT_SHELL")
        {
            if (_shellProcess is null || _shellProcess.HasExited)
                await StartShellAsync(ct);
            return;
        }

        // Special signal: Viewer wants to switch shell type
        if (input.StartsWith("##SHELL_TYPE:"))
        {
            _shellType = input["##SHELL_TYPE:".Length..].Trim().ToLower();
            Console.WriteLine($"[Shell] Switching shell type to: {_shellType}");
            StopShell();
            await StartShellAsync(ct);
            return;
        }

        // Start shell process on first command
        if (_shellProcess is null || _shellProcess.HasExited)
            await StartShellAsync(ct);

        try
        {
            _lastShellCommand = input.Trim();
            await _shellProcess!.StandardInput.WriteLineAsync(input);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Shell] Write error: {ex.Message}");
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private async Task StartShellAsync(CancellationToken ct)
    {
        if (_stream is null) return;
        StopShell();

        _shellCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var shellCt = _shellCts.Token;

        string fileName, arguments;
        if (_shellType == "cmd")
        {
            fileName  = "cmd.exe";
            arguments = "/Q"; // quiet mode
        }
        else
        {
            fileName  = "powershell.exe";
            arguments = "-NoLogo -NoProfile -NonInteractive";
        }

        var psi = new ProcessStartInfo
        {
            FileName               = fileName,
            Arguments              = arguments,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };

        _shellProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };

        _shellProcess.OutputDataReceived += async (_, e) =>
        {
            if (e.Data is null) return;
            var line = e.Data;
            var trimmed = line.Trim();

            // Suppress PowerShell's echoed prompt line ("PS C:\...> <command>")
            if (trimmed.StartsWith("PS ") && trimmed.Contains("> "))
            {
                var afterPrompt = trimmed[(trimmed.IndexOf("> ") + 2)..].Trim();
                if (afterPrompt == "function prompt { \"\" }" ||
                    string.Equals(afterPrompt, _lastShellCommand, StringComparison.Ordinal))
                {
                    _lastShellCommand = "";
                    return;
                }
            }

            // Suppress raw echoed command line
            if (!string.IsNullOrEmpty(_lastShellCommand) &&
                string.Equals(trimmed, _lastShellCommand, StringComparison.Ordinal))
            {
                _lastShellCommand = "";
                return;
            }

            await SendShellOutputAsync(line, isError: false, shellCt);
        };

        _shellProcess.ErrorDataReceived += async (_, e) =>
        {
            if (e.Data is null) return;
            await SendShellOutputAsync(e.Data, isError: true, shellCt);
        };

        _shellProcess.Exited += async (_, _) =>
        {
            if (_stream is not null)
                await MessageFraming.WriteFrameAsync(_stream, MessageType.ShellEnded,
                    Array.Empty<byte>(), CancellationToken.None);
        };

        _shellProcess.Start();
        _shellProcess.BeginOutputReadLine();
        _shellProcess.BeginErrorReadLine();

        if (_shellType != "cmd")
        {
            // Silence PowerShell's default "PS C:\path> " prompt so it doesn't repeat every command
            try { await _shellProcess.StandardInput.WriteLineAsync("function prompt { \"\" }"); }
            catch { }
        }

        await MessageFraming.WriteFrameAsync(_stream, MessageType.ShellStarted,
            Array.Empty<byte>(), ct);

        bool isAdmin = IsAdministrator();
        var shellTitle = _shellType == "cmd" ? "Command Prompt (CMD)" : "PowerShell";
        var banner = isAdmin
            ? $"[{shellTitle} - ADMINISTRATOR / ELEVATED PRIVILEGES ACTIVE]\n"
            : $"[{shellTitle} - STANDARD USER / NON-ELEVATED]\n";

        await SendShellOutputAsync(banner, isError: !isAdmin, shellCt);

        Console.WriteLine($"[Shell] {fileName} process started (IsAdmin={isAdmin})");
    }

    private async Task SendShellOutputAsync(string text, bool isError, CancellationToken ct)
    {
        if (_stream is null) return;
        try
        {
            var msg = new ShellOutputMessage(text, isError);
            await MessageFraming.WriteFrameAsync(_stream, MessageType.ShellOutput,
                JsonSerializer.SerializeToUtf8Bytes(msg), ct);
        }
        catch { /* stream closed */ }
    }

    private void StopShell()
    {
        _shellCts?.Cancel();
        _shellCts?.Dispose();
        _shellCts = null;

        try { _shellProcess?.Kill(entireProcessTree: true); } catch { }
        _shellProcess?.Dispose();
        _shellProcess = null;
    }

    // -------------------------------------------------------------------------
    // SYSTEM MONITOR
    // -------------------------------------------------------------------------

    private void StartStats(CancellationToken sessionCt)
    {
        StopStats();
        _statsCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        _ = Task.Run(async () =>
        {
            await SendDeviceInfoAsync(_statsCts.Token);
            await SendSystemInventoryAsync(_statsCts.Token);
            await StatsLoopAsync(_statsCts.Token);
        }, _statsCts.Token);
    }

    private void StopStats()
    {
        _statsCts?.Cancel();
        _statsCts?.Dispose();
        _statsCts = null;
    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        using var sampler = new SystemStatsSampler();
        // Warm-up delay for initial sample delta
        await Task.Delay(1000, ct);

        try
        {
            while (!ct.IsCancellationRequested && _stream is not null)
            {
                var stats = sampler.Sample();
                await MessageFraming.WriteFrameAsync(_stream, MessageType.SystemStats,
                    JsonSerializer.SerializeToUtf8Bytes(stats), ct);

                await Task.Delay(2000, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Stats] Error: {ex.Message}");
        }
    }

    // ---- P/Invoke: get total installed physical RAM ----

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    private static long GetTotalPhysicalMemory()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (long)status.ullTotalPhys : 0;
    }
}
