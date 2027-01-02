namespace RemoteAdminTool.Shared;

// ---- Message envelope ----
// Every message on the wire starts with a 4-byte length prefix (int32, little-endian)
// followed by a 1-byte MessageType, followed by the payload for that type.
// This keeps framing simple over a raw TCP/TLS stream.

public enum MessageType : byte
{
    FrameData = 3,        // Host -> Viewer: a screen frame (compressed image bytes)
    MouseMove = 4,        // Viewer -> Host
    MouseButton = 5,      // Viewer -> Host
    MouseWheel = 6,        // Viewer -> Host
    KeyEvent = 7,          // Viewer -> Host
    Disconnect = 9,        // either direction
    Heartbeat = 10,         // either direction, keep-alive

    // ---- Relay / hub-and-spoke messages ----
    HostRegister = 20,      // Host -> Relay: "I'm online, here's my info"
    HostRegisterAck = 21,   // Relay -> Host: registration accepted/rejected
    HostList = 22,          // Relay -> Admin: list of online hosts
    RequestHostList = 23,   // Admin -> Relay: "send me the current host list"
    ConnectToHost = 24,     // Admin -> Relay: "connect me to host X"
    SessionStarted = 25,    // Relay -> Admin + Host: session is established
    DisconnectFromHost = 26, // Admin -> Relay: end current session
    HostOffline = 27,       // Relay -> Admin: a host went offline
    HostOnline = 28,        // Relay -> Admin: a host came online
    AdminAuth = 29,         // Admin -> Relay: authenticate as admin
    AdminAuthAck = 30,      // Relay -> Admin: auth accepted/rejected

    // ---- Feature messages (Phase 5) ----
    FileTransferRequest = 40,   // either direction: request to send a file
    FileTransferAccept = 41,    // either direction: accept file transfer
    FileTransferData = 42,      // either direction: chunk of file data
    FileTransferComplete = 43,  // either direction: file transfer done
    FileTransferCancel = 44,    // either direction: cancel transfer
    MonitorList = 60,           // Host -> Admin: list of available monitors
    MonitorSelect = 61,         // Admin -> Host: select which monitor to capture

    // ---- Multi-tenant / super-admin messages ----
    TenantList = 70,            // SuperAdmin -> Relay: request all tenants; Relay -> SuperAdmin: list of tenants
    TenantInfo = 71,            // Relay -> SuperAdmin: info about a single tenant
    CreateTenant = 72,          // SuperAdmin -> Relay: create a new sub-admin tenant
    CreateTenantAck = 73,       // Relay -> SuperAdmin: tenant created / failed
    SuspendTenant = 74,         // SuperAdmin -> Relay: suspend a tenant (no new host connections)
    ResumeTenant = 75,          // SuperAdmin -> Relay: re-activate a suspended tenant
    RotateAdminToken = 76,      // SuperAdmin -> Relay: rotate a tenant's AdminToken and kick old sessions
    UpdateTenantMaxHosts = 77,  // SuperAdmin -> Relay: update a tenant's MaxHosts seat limit
    SetHostVisibility = 78,     // SuperAdmin -> Relay: hide/reassign host from sub-admin (Super Admin only) or restore
    TenantSeatQuota = 79,       // Relay -> SubAdmin: live active seat count, MaxHosts limit, and waiting over-limit count

    // ---- Remote Console (PowerShell) ----
    ShellInput  = 80,           // Viewer -> Host: a line of text to send to the shell's stdin
    ShellOutput = 81,           // Host -> Viewer: a chunk of stdout/stderr from the shell
    ShellStarted = 82,          // Host -> Viewer: shell process is ready
    ShellEnded  = 83,           // Host -> Viewer: shell process exited

    // ---- System Monitor ----
    StatsRequest = 90,          // Viewer -> Host: start (Enable=true) or stop (Enable=false) streaming stats
    SystemStats  = 91,          // Host -> Viewer: live CPU, RAM, process, disk, network snapshot

    // ---- Device Info ----
    DeviceInfo   = 92,          // Host -> Viewer: full device details sent once at session start

    // ---- Silent mode ----
    SetSilentMode = 93,         // Viewer -> Host: request to toggle silent (no consent) mode

    // ---- System Inventory & Control ----
    SystemInventory = 94,       // Host -> Viewer: rich hardware inventory (motherboard, RAM sticks, disks, GPU, etc.)
    KillProcess     = 95,       // Viewer -> Host: request to terminate process by PID
    DeviceInfoRequest = 96,     // Viewer -> Host: request fresh DeviceInfo + SystemInventory

    // ---- File Manager ----
    DirectoryList         = 100, // Viewer -> Host: list contents of a remote path
    DirectoryListResponse = 101, // Host -> Viewer: directory entries
    FileDelete            = 102, // Viewer -> Host: delete a remote file or folder

    // ---- Camera ----
    CameraListRequest  = 110,   // Viewer -> Host: enumerate attached cameras + supported formats
    CameraListResponse = 111,   // Host -> Viewer: camera devices (or an error string)
    CameraStart        = 112,   // Viewer -> Host: start live preview on a device/format
    CameraStop         = 113,   // Viewer -> Host: stop live preview and release the device
    CameraFrame        = 114,   // Host -> Viewer: one JPEG preview frame
    CameraSnapshot     = 115,   // Viewer -> Host: grab a single full-resolution still
    CameraSnapshotResponse = 116, // Host -> Viewer: JPEG still (or an error string)
    CameraStatus       = 117,   // Host -> Viewer: device state / error banner

    // ---- Consent-Based Remote Desktop (VNC) ----
    RemoteDesktopRequest  = 120, // Viewer -> Relay -> Host: request VIEW_ONLY or VIEW_AND_CONTROL (or escalation)
    RemoteDesktopApproval = 121, // Host -> Relay -> Viewer: explicit local approval bound to SessionId + OperatorId
    RemoteDesktopDenial   = 122, // Host -> Relay -> Viewer: explicit denial or non-interactive rejection
    RemoteDesktopStart    = 123, // Viewer -> Relay -> Host: start/configure streaming for an approved session
    RemoteDesktopStop     = 124, // Either direction: clean disconnect or local Host revocation
    RemoteDesktopFrame    = 125, // Host -> Relay -> Viewer: binary packed keyframe or dirty-region JPEG frame
    RemoteDesktopInput    = 126, // Viewer -> Relay -> Host: validated mouse/keyboard event (VIEW_AND_CONTROL only)
    RemoteDesktopStatus   = 127, // Host -> Relay -> Viewer: authoritative state, active mode, and desktop dimensions

    // ---- Consented TCP Port Forwarding / Local Tunnels ----
    TunnelRequest   = 130, // Viewer -> Relay -> Host: request explicit local approval for TCP forward to TargetHost:TargetPort
    TunnelApproval  = 131, // Host -> Relay -> Viewer: explicit local approval for TunnelId
    TunnelDenial    = 132, // Host -> Relay -> Viewer: explicit denial or non-interactive rejection
    TunnelStop      = 133, // Either direction: revoke/close tunnel and all active connections
    TunnelConnOpen  = 134, // Viewer -> Host: open a TCP socket under an approved TunnelId
    TunnelConnAck   = 135, // Host -> Viewer: TCP socket connect result (success/error)
    TunnelConnData  = 136, // Either direction: binary framed raw TCP bytes ([16B TunnelId][16B ConnId][bytes])
    TunnelConnClose = 137, // Either direction: close TCP socket ConnectionId

    // ---- Consented Side-by-Side Web Workspace (Independent Browser Input via CDP) ----
    WebWorkspaceRequest  = 140, // Viewer -> Relay -> Host: request explicit local approval for visible side-by-side browser
    WebWorkspaceApproval = 141, // Host -> Relay -> Viewer: explicit local approval bound to WorkspaceId + OperatorId
    WebWorkspaceDenial   = 142, // Host -> Relay -> Viewer: explicit denial or non-interactive/browser-missing error
    WebWorkspaceStop     = 143, // Either direction: cleanly close workspace or Host revocation
    WebWorkspaceFrame    = 144, // Host -> Relay -> Viewer: binary framed JPEG viewport frame
    WebWorkspaceInput    = 145, // Viewer -> Relay -> Host: independent mouse/keyboard event dispatched via CDP
    WebWorkspaceCommand  = 146, // Viewer -> Relay -> Host: Navigate, Back, Forward, Reload, Resize, ClearProfile
    WebWorkspaceStatus   = 147, // Host -> Relay -> Viewer: current URL, page title, input enabled/paused, viewport size

    // ---- Consented Side-by-Side Child Desktop (Windows Child Session via WTS + MsRdpClient) ----
    ChildDesktopRequest  = 150, // Viewer -> Relay -> Host: request explicit local approval for visible side-by-side Windows Child Session
    ChildDesktopApproval = 151, // Host -> Relay -> Viewer: explicit local approval bound to SessionId + OperatorId + ChildWindowsSessionId
    ChildDesktopDenial   = 152, // Host -> Relay -> Viewer: explicit denial or unsupported Windows edition/policy diagnostic
    ChildDesktopStop     = 153, // Either direction: cleanly log off Child Session or Host revocation
    ChildDesktopFrame    = 154, // Host -> Relay -> Viewer: binary framed JPEG desktop frame from Child Session N
    ChildDesktopInput    = 155, // Viewer -> Relay -> Host: independent mouse/keyboard input injected inside Child Session N only
    ChildDesktopStatus   = 156, // Host -> Relay -> Viewer: live state, input enabled/paused, ChildWindowsSessionId, dimensions
}

public readonly record struct MouseMoveMessage(int X, int Y);

public enum MouseButtonAction : byte { Down = 0, Up = 1 }
public enum MouseButtonKind : byte { Left = 0, Right = 1, Middle = 2 }

public readonly record struct MouseButtonMessage(
    MouseButtonKind Button,
    MouseButtonAction Action,
    int X,
    int Y
);

public readonly record struct MouseWheelMessage(int DeltaY, int X, int Y);

public enum KeyAction : byte { Down = 0, Up = 1 }

public readonly record struct KeyEventMessage(
    int VirtualKeyCode,
    KeyAction Action
);

// ---- Relay model messages ----

/// <summary>
/// Sent by a Host agent when it connects to the relay.
/// LicenseKey identifies which sub-admin tenant this host belongs to.
/// </summary>
public readonly record struct HostRegisterMessage(
    string MachineId,
    string MachineName,
    string OsVersion,
    string HostVersion,
    string AuthToken,
    string LicenseKey    // tenant identifier baked into the Host installer
);

public readonly record struct HostRegisterAckMessage(
    bool Accepted,
    string? RejectReason
);

public record class HostInfoMessage(
    string MachineId,
    string MachineName,
    string OsVersion,
    bool IsOnline,
    DateTime LastSeen,
    string TenantId,                 // included so super admin can see which tenant owns the host
    string TenantName = "",          // human-readable sub-admin display name (for super admin)
    bool HiddenFromSubAdmin = false, // true when hidden from sub-admin (either Super Admin takeover or over-limit hold)
    bool PendingSeatUpgrade = false  // true when held over seat limit until MaxHosts increases or a seat frees up
)
{
    /// <summary>First 8 chars of MachineId - shown in node card as a short unique fingerprint.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ShortId => MachineId.Length >= 8 ? MachineId[..8].ToUpper() : MachineId.ToUpper();
};

public readonly record struct HostListMessage(
    HostInfoMessage[] Hosts
);

public readonly record struct RequestHostListMessage();

public readonly record struct ConnectToHostMessage(string MachineId);

public readonly record struct SessionStartedMessage(
    string MachineId,
    string MachineName,
    int ScreenWidth,
    int ScreenHeight
);

public readonly record struct DisconnectFromHostMessage(string MachineId);

public readonly record struct HostOfflineMessage(string MachineId, string MachineName);

public readonly record struct HostOnlineMessage(
    string MachineId,
    string MachineName,
    string TenantId,
    string TenantName = "",
    bool HiddenFromSubAdmin = false,
    bool PendingSeatUpgrade = false
);

/// <summary>
/// Sent by a viewer (sub-admin or super admin) to authenticate with the relay.
/// - Sub-admins: set LicenseKey to their tenant's license key, IsSuperAdmin = false.
/// - Super admin: set IsSuperAdmin = true, LicenseKey can be empty/null.
/// </summary>
public readonly record struct AdminAuthMessage(
    string AuthToken,
    string? LicenseKey,
    bool IsSuperAdmin
);

public readonly record struct AdminAuthAckMessage(
    bool Accepted,
    string? RejectReason,
    bool IsSuperAdmin       // echoed back so the viewer UI knows which mode to show
);

// ---- File transfer messages ----

public readonly record struct FileTransferRequestMessage(
    string TransferId,
    string FileName,
    long FileSize,
    string? DestinationPath
);

public readonly record struct FileTransferAcceptMessage(string TransferId);

public readonly record struct FileTransferDataMessage(
    string TransferId,
    int ChunkIndex,
    int TotalChunks,
    byte[] Data
);

public readonly record struct FileTransferCompleteMessage(
    string TransferId,
    string Checksum
);

public readonly record struct FileTransferCancelMessage(
    string TransferId,
    string? Reason
);

// ---- Monitor selection ----

public readonly record struct MonitorListMessage(
    MonitorInfoData[] Monitors
);

public readonly record struct MonitorInfoData(
    int Index,
    string Name,
    int Width,
    int Height,
    bool IsPrimary
);

public readonly record struct MonitorSelectMessage(int MonitorIndex);

// ---- Multi-tenant messages ----

/// <summary>
/// A lightweight summary of one sub-admin tenant, sent in the tenant list to the super admin.
/// LicenseKey and AdminToken are included so super admin can view/share them at any time.
/// </summary>
public readonly record struct TenantInfoMessage(
    string TenantId,
    string DisplayName,
    string AdminEmail,
    int OnlineNodeCount,
    int TotalNodeCount,
    bool IsActive,
    DateTime CreatedAt,
    string LicenseKey,   // shown in super admin detail view; also needed for BuildHostForSubAdmin.bat
    string AdminToken,   // shown in super admin detail view
    string HostToken,    // per-tenant; baked into Host.exe - also shown in detail view
    int MaxHosts = 0,    // 0 = unlimited, >0 = maximum allowed active sub-admin hosts for this tenant
    int PendingSeatCount = 0 // number of over-limit machines waiting for a seat upgrade
);

public readonly record struct TenantListMessage(
    TenantInfoMessage[] Tenants
);

/// <summary>
/// Super admin sends this to create a new sub-admin tenant.
/// The relay generates a LicenseKey and AdminToken, returns them in CreateTenantAck.
/// </summary>
public readonly record struct CreateTenantMessage(
    string DisplayName,
    string AdminEmail,
    int MaxHosts = 0
);

public readonly record struct CreateTenantAckMessage(
    bool Success,
    string? Error,
    string? TenantId,
    string? LicenseKey,     // embed this into the Host installer for this sub-admin
    string? AdminToken,     // sub-admin uses this to log into the Viewer
    string? HostToken       // per-tenant host auth token; baked into Host.exe
);

public readonly record struct SuspendTenantMessage(string TenantId);
public readonly record struct ResumeTenantMessage(string TenantId);
public readonly record struct RotateAdminTokenMessage(string TenantId);
public readonly record struct UpdateTenantMaxHostsMessage(string TenantId, int MaxHosts);
public readonly record struct SetHostVisibilityMessage(string TenantId, string MachineId, bool HiddenFromSubAdmin);
public readonly record struct TenantSeatQuotaMessage(int UsedSeats, int MaxHosts, int PendingSeatCount);

// ---- Remote Console messages ----

/// <summary>Viewer sends a line of text to the remote PowerShell stdin.</summary>
public readonly record struct ShellInputMessage(string Input);

/// <summary>Host streams a chunk of stdout or stderr back to the viewer.</summary>
public readonly record struct ShellOutputMessage(string Text, bool IsError);

// ShellStarted and ShellEnded carry no payload - empty byte[] is used.

// ---- System Monitor messages ----

/// <summary>Viewer asks the Host to start or stop sending SystemStats.</summary>
public readonly record struct StatsRequestMessage(bool Enable);

/// <summary>Per-volume live storage usage.</summary>
public readonly record struct VolumeUsageData(
    string DriveLetter,
    long TotalBytes,
    long FreeBytes,
    long UsedBytes,
    double UsedPercent
);

/// <summary>Per-physical-disk live I/O metrics.</summary>
public readonly record struct DiskIoData(
    string DiskName,
    double ReadBytesPerSec,
    double WriteBytesPerSec
);

/// <summary>Per-network-interface live throughput.</summary>
public readonly record struct NetworkTrafficData(
    string AdapterName,
    double BytesReceivedPerSec,
    double BytesSentPerSec
);

/// <summary>A snapshot of system health sent by the Host every ~2 seconds.</summary>
public readonly record struct SystemStatsMessage(
    double CpuPercent,
    float[] PerCoreCpu,
    long RamUsedMb,
    long RamTotalMb,
    long TotalRamBytes,
    long UsedRamBytes,
    long AvailableRamBytes,
    double DiskReadMbps,
    double DiskWriteMbps,
    double NetSentMbps,
    double NetRecvMbps,
    VolumeUsageData[] Volumes,
    DiskIoData[] Disks,
    NetworkTrafficData[] NetworkAdapters,
    ProcessInfoData[] TopProcesses,
    long UptimeSeconds
);

public readonly record struct ProcessInfoData(
    int Pid,
    string Name,
    double CpuPercent,
    long RamMb
);

// ---- System Inventory (Hardware specs & topology) ----

public readonly record struct CpuInfoData(
    string Name,
    string Architecture,
    int PhysicalCores,
    int LogicalCores,
    int MaxClockSpeedMhz,
    string L2CacheSize,
    string L3CacheSize,
    string Socket
);

public readonly record struct MemoryModuleData(
    string BankLabel,
    string DeviceLocator,
    long CapacityBytes,
    int SpeedMhz,
    string Manufacturer,
    string PartNumber,
    string MemoryType
);

public readonly record struct PhysicalDiskData(
    int Index,
    string Model,
    string InterfaceType,
    long SizeBytes,
    string MediaType, // SSD, HDD, NVMe
    string SerialNumber
);

public readonly record struct VolumeData(
    string DriveLetter,
    string Label,
    string FileSystem,
    long TotalBytes,
    long FreeBytes,
    string DriveType // Fixed, Removable, Network, CD-ROM
);

public readonly record struct NetworkAdapterData(
    string Id,
    string Name,
    string Description,
    string MacAddress,
    string AdapterType,
    long SpeedBps,
    string[] IPv4Addresses,
    string[] IPv6Addresses,
    string[] Gateways,
    string[] DnsServers,
    bool IsDhcpEnabled
);

public readonly record struct GpuData(
    string Name,
    string DriverVersion,
    long VideoMemoryBytes,
    string CurrentResolution,
    int RefreshRateHz
);

public readonly record struct BatteryData(
    int EstimatedChargePercent,
    string BatteryStatus,
    int EstimatedRunTimeMinutes
);

public readonly record struct SystemInventoryMessage(
    string MotherboardManufacturer,
    string MotherboardProduct,
    string BiosVersion,
    CpuInfoData Cpu,
    MemoryModuleData[] MemoryModules,
    PhysicalDiskData[] PhysicalDisks,
    VolumeData[] Volumes,
    NetworkAdapterData[] NetworkAdapters,
    GpuData[] Gpus,
    BatteryData? Battery
);

public readonly record struct KillProcessMessage(int Pid);

// ---- Device Info ----

/// <summary>Rich device snapshot sent once at session start.</summary>
public readonly record struct DeviceInfoMessage(
    string MachineName,
    string OsVersion,
    string OsBuild,
    string CpuModel,
    int CpuCores,
    long RamTotalMb,
    string[] IpAddresses,
    string Username,
    string Domain,
    long UptimeSeconds,
    string Timezone,
    string SystemDrive,
    long SystemDriveFreeGb,
    long SystemDriveTotalGb
);

// ---- Silent mode ----

public readonly record struct SetSilentModeMessage(bool Silent);

// ---- File Manager ----

public readonly record struct DirectoryListMessage(string Path);

public readonly record struct DirectoryEntryData(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTime LastModified
);

public readonly record struct DirectoryListResponseMessage(
    string Path,
    DirectoryEntryData[] Entries,
    string? Error
);

public readonly record struct FileDeleteMessage(string Path);

// ---- Camera payloads ----

/// <summary>One capture format advertised by a camera (e.g. MJPG 1280x720 @ 30fps).</summary>
public readonly record struct CameraFormatData(
    int Width,
    int Height,
    int Fps,
    string SubType        // four-CC pixel format, e.g. "MJPG" / "YUY2" / "NV12"
);

/// <summary>One camera device on the remote machine.</summary>
public readonly record struct CameraDeviceData(
    string Id,            // stable device id (symbolic link) used to select it
    string Name,          // friendly name for the UI
    bool IsDefault,
    CameraFormatData[] Formats
);

public readonly record struct CameraListRequestMessage();

public readonly record struct CameraListResponseMessage(
    CameraDeviceData[] Devices,
    string? Error
);

public readonly record struct CameraStartMessage(
    string DeviceId,
    int Width,
    int Height,
    int Fps
);

public readonly record struct CameraStopMessage();

public readonly record struct CameraSnapshotMessage(string DeviceId);

public readonly record struct CameraSnapshotResponseMessage(
    string DeviceId,
    byte[]? Jpeg,
    string? Error
);

public readonly record struct CameraStatusMessage(
    bool Streaming,
    string? DeviceId,
    string? Error
);
