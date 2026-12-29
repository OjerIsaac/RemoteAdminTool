using System.Buffers.Binary;

namespace RemoteAdminTool.Shared;

/// <summary>
/// Dual-mode access levels for Consent-Based Remote Desktop (VNC).
/// VIEW_ONLY streams the desktop and strictly blocks all remote input.
/// VIEW_AND_CONTROL streams the desktop and permits authorized mouse/keyboard input.
/// </summary>
public enum RemoteDesktopAccessMode : byte
{
    None           = 0,
    ViewOnly       = 1,
    ViewAndControl = 2
}

/// <summary>
/// Authoritative Remote Desktop session lifecycle state reported by the Host.
/// </summary>
public enum RemoteDesktopSessionState : byte
{
    Idle                 = 0,
    PendingApproval      = 1,
    ActiveViewOnly       = 2,
    ActiveViewAndControl = 3,
    Denied               = 4,
    Revoked              = 5,
    Disconnected         = 6,
    Error                = 7
}

/// <summary>
/// Input event kinds permitted exclusively during an authorized VIEW_AND_CONTROL session.
/// </summary>
public enum RemoteDesktopInputKind : byte
{
    MouseMove   = 0,
    MouseButton = 1,
    MouseWheel  = 2,
    Key         = 3
}

/// <summary>
/// Viewer -> Relay -> Host: requests explicit local authorization for a Remote Desktop session
/// or requests escalation from VIEW_ONLY to VIEW_AND_CONTROL.
/// Note: RelayServer always overwrites OperatorId and OperatorDisplayName from the authenticated Admin session.
/// </summary>
public readonly record struct RemoteDesktopRequestMessage(
    int Version,
    string SessionId,
    RemoteDesktopAccessMode RequestedMode,
    string OperatorId,
    string OperatorDisplayName,
    bool IsEscalation = false,
    int MonitorIndex = 0
);

/// <summary>
/// Host -> Relay -> Viewer: explicit local approval bound to SessionId, OperatorId, mode, and expiry.
/// </summary>
public readonly record struct RemoteDesktopApprovalMessage(
    int Version,
    string SessionId,
    RemoteDesktopAccessMode GrantedMode,
    string OperatorId,
    DateTimeOffset ExpiresAtUtc,
    int DesktopWidth,
    int DesktopHeight,
    int MonitorIndex
);

/// <summary>
/// Host -> Relay -> Viewer: explicit local denial (or non-interactive/policy rejection).
/// </summary>
public readonly record struct RemoteDesktopDenialMessage(
    int Version,
    string SessionId,
    RemoteDesktopAccessMode RequestedMode,
    string Reason
);

/// <summary>
/// Viewer -> Relay -> Host: configures/starts streaming parameters for an already-approved SessionId.
/// </summary>
public readonly record struct RemoteDesktopStartMessage(
    int Version,
    string SessionId,
    int MonitorIndex = 0,
    int TargetFps = 15,
    int Quality = 60
);

/// <summary>
/// Either direction: stops an active or pending Remote Desktop session immediately.
/// </summary>
public readonly record struct RemoteDesktopStopMessage(
    int Version,
    string SessionId,
    string Reason,
    bool RevokedByHost = false
);

/// <summary>
/// Viewer -> Relay -> Host: mouse or keyboard input bound to an active VIEW_AND_CONTROL SessionId.
/// </summary>
public readonly record struct RemoteDesktopInputMessage(
    int Version,
    string SessionId,
    RemoteDesktopInputKind Kind,
    int X = 0,
    int Y = 0,
    MouseButtonKind Button = MouseButtonKind.Left,
    MouseButtonAction ButtonAction = MouseButtonAction.Down,
    int WheelDelta = 0,
    int VirtualKeyCode = 0,
    KeyAction KeyAction = KeyAction.Down
);

/// <summary>
/// Host -> Relay -> Viewer: authoritative status update for the Remote Desktop session.
/// </summary>
public readonly record struct RemoteDesktopStatusMessage(
    int Version,
    string SessionId,
    RemoteDesktopSessionState State,
    RemoteDesktopAccessMode ActiveMode,
    string Message,
    int DesktopWidth = 0,
    int DesktopHeight = 0,
    DateTimeOffset? ExpiresAtUtc = null
);

/// <summary>
/// Decoded representation of a binary RemoteDesktopFrame wire payload (keyframe or dirty-region update).
/// </summary>
public readonly record struct RemoteDesktopFrameData(
    int Version,
    Guid SessionId,
    bool IsKeyFrame,
    bool IsDirtyRegion,
    int SequenceNumber,
    int DesktopWidth,
    int DesktopHeight,
    int RectX,
    int RectY,
    int RectWidth,
    int RectHeight,
    byte[] JpegBytes
);

/// <summary>
/// Helper utilities for Remote Desktop message identification, validation, and binary frame packing.
/// </summary>
public static class RemoteDesktopProtocol
{
    public const int ProtocolVersion = 1;
    public const int MaxDesktopDimension = 16384;
    public const int MinTargetFps = 1;
    public const int MaxTargetFps = 30;
    public const int MinJpegQuality = 20;
    public const int MaxJpegQuality = 95;
    public const int MaxSessionIdLength = 64;
    public const int MaxOperatorDisplayLength = 128;

    public static bool IsRemoteDesktopMessage(MessageType type) => type is
        MessageType.RemoteDesktopRequest or
        MessageType.RemoteDesktopApproval or
        MessageType.RemoteDesktopDenial or
        MessageType.RemoteDesktopStart or
        MessageType.RemoteDesktopStop or
        MessageType.RemoteDesktopFrame or
        MessageType.RemoteDesktopInput or
        MessageType.RemoteDesktopStatus;

    public static string FormatAccessMode(RemoteDesktopAccessMode mode) => mode switch
    {
        RemoteDesktopAccessMode.ViewOnly       => "VIEW_ONLY",
        RemoteDesktopAccessMode.ViewAndControl => "VIEW_AND_CONTROL",
        _                                      => "NONE"
    };

    public static bool IsValidSessionId(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) &&
        sessionId.Length <= MaxSessionIdLength &&
        Guid.TryParse(sessionId, out var g) &&
        g != Guid.Empty;

    public static (bool IsValid, string? Error) ValidateRequest(RemoteDesktopRequestMessage msg)
    {
        if (msg.Version != ProtocolVersion)
            return (false, $"Unsupported Remote Desktop protocol version {msg.Version}.");
        if (!IsValidSessionId(msg.SessionId))
            return (false, "Invalid or empty Remote Desktop SessionId.");
        if (msg.RequestedMode is not (RemoteDesktopAccessMode.ViewOnly or RemoteDesktopAccessMode.ViewAndControl))
            return (false, "Requested access mode must be VIEW_ONLY or VIEW_AND_CONTROL.");
        if (msg.MonitorIndex < 0 || msg.MonitorIndex > 16)
            return (false, "Invalid monitor index.");
        return (true, null);
    }

    public static (bool IsValid, string? Error) ValidateStart(RemoteDesktopStartMessage msg)
    {
        if (msg.Version != ProtocolVersion)
            return (false, $"Unsupported Remote Desktop protocol version {msg.Version}.");
        if (!IsValidSessionId(msg.SessionId))
            return (false, "Invalid or empty Remote Desktop SessionId.");
        if (msg.MonitorIndex < 0 || msg.MonitorIndex > 16)
            return (false, "Invalid monitor index.");
        if (msg.TargetFps < MinTargetFps || msg.TargetFps > MaxTargetFps)
            return (false, $"TargetFps must be between {MinTargetFps} and {MaxTargetFps}.");
        if (msg.Quality < MinJpegQuality || msg.Quality > MaxJpegQuality)
            return (false, $"Quality must be between {MinJpegQuality} and {MaxJpegQuality}.");
        return (true, null);
    }

    public static (bool IsValid, string? Error) ValidateStop(RemoteDesktopStopMessage msg)
    {
        if (msg.Version != ProtocolVersion)
            return (false, $"Unsupported Remote Desktop protocol version {msg.Version}.");
        if (!string.IsNullOrWhiteSpace(msg.SessionId) && !IsValidSessionId(msg.SessionId))
            return (false, "Invalid Remote Desktop SessionId.");
        return (true, null);
    }

    public static (bool IsValid, string? Error) ValidateInput(RemoteDesktopInputMessage msg)
    {
        if (msg.Version != ProtocolVersion)
            return (false, $"Unsupported Remote Desktop protocol version {msg.Version}.");
        if (!IsValidSessionId(msg.SessionId))
            return (false, "Invalid or empty Remote Desktop SessionId.");
        if (!Enum.IsDefined(msg.Kind))
            return (false, "Unknown Remote Desktop input kind.");

        switch (msg.Kind)
        {
            case RemoteDesktopInputKind.MouseMove:
                if (msg.X < -MaxDesktopDimension || msg.X > MaxDesktopDimension ||
                    msg.Y < -MaxDesktopDimension || msg.Y > MaxDesktopDimension)
                    return (false, "Mouse coordinates out of valid bounds.");
                break;

            case RemoteDesktopInputKind.MouseButton:
                if (!Enum.IsDefined(msg.Button) || !Enum.IsDefined(msg.ButtonAction))
                    return (false, "Invalid mouse button or action.");
                if (msg.X < -MaxDesktopDimension || msg.X > MaxDesktopDimension ||
                    msg.Y < -MaxDesktopDimension || msg.Y > MaxDesktopDimension)
                    return (false, "Mouse coordinates out of valid bounds.");
                break;

            case RemoteDesktopInputKind.MouseWheel:
                if (msg.WheelDelta == 0 || Math.Abs(msg.WheelDelta) > 12000)
                    return (false, "Invalid mouse wheel delta.");
                break;

            case RemoteDesktopInputKind.Key:
                if (!Enum.IsDefined(msg.KeyAction))
                    return (false, "Invalid keyboard action.");
                if (msg.VirtualKeyCode <= 0 || msg.VirtualKeyCode > 0xFE)
                    return (false, "Virtual key code out of valid Win32 range.");
                break;
        }

        return (true, null);
    }
}

/// <summary>
/// Binary wire codec for RemoteDesktopFrame (keyframe and dirty-region JPEG updates).
/// Wire layout (46-byte header + JPEG bytes):
///   [0]      uint8  version (1)
///   [1..17]  16B    SessionId (GUID bytes)
///   [17]     uint8  flags (bit0 = IsKeyFrame, bit1 = IsDirtyRegion)
///   [18..22] int32  sequenceNumber
///   [22..26] int32  desktopWidth
///   [26..30] int32  desktopHeight
///   [30..34] int32  rectX
///   [34..38] int32  rectY
///   [38..42] int32  rectWidth
///   [42..46] int32  rectHeight
///   [46..]   byte[] JPEG bytes
/// </summary>
public static class RemoteDesktopFrameCodec
{
    public const int HeaderSize = 46;
    private const byte FlagKeyFrame    = 0x01;
    private const byte FlagDirtyRegion = 0x02;

    public static byte[] Pack(
        Guid sessionId,
        bool isKeyFrame,
        bool isDirtyRegion,
        int sequenceNumber,
        int desktopWidth,
        int desktopHeight,
        int rectX,
        int rectY,
        int rectWidth,
        int rectHeight,
        byte[] jpegBytes)
    {
        if (sessionId == Guid.Empty)
            throw new ArgumentException("SessionId cannot be empty.", nameof(sessionId));
        if (desktopWidth <= 0 || desktopWidth > RemoteDesktopProtocol.MaxDesktopDimension ||
            desktopHeight <= 0 || desktopHeight > RemoteDesktopProtocol.MaxDesktopDimension)
            throw new ArgumentOutOfRangeException(nameof(desktopWidth), "Desktop dimensions out of range.");
        if (rectX < 0 || rectY < 0 || rectWidth <= 0 || rectHeight <= 0 ||
            rectX + rectWidth > desktopWidth || rectY + rectHeight > desktopHeight)
            throw new ArgumentOutOfRangeException(nameof(rectX), "Frame rectangle exceeds desktop bounds.");
        if (jpegBytes is null || jpegBytes.Length < 2 || jpegBytes[0] != 0xFF || jpegBytes[1] != 0xD8)
            throw new ArgumentException("Frame payload must be a valid JPEG image.", nameof(jpegBytes));

        var buffer = new byte[HeaderSize + jpegBytes.Length];
        buffer[0] = (byte)RemoteDesktopProtocol.ProtocolVersion;
        sessionId.TryWriteBytes(buffer.AsSpan(1, 16));

        byte flags = 0;
        if (isKeyFrame) flags |= FlagKeyFrame;
        if (isDirtyRegion) flags |= FlagDirtyRegion;
        buffer[17] = flags;

        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(18, 4), sequenceNumber);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(22, 4), desktopWidth);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(26, 4), desktopHeight);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(30, 4), rectX);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(34, 4), rectY);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(38, 4), rectWidth);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(42, 4), rectHeight);

        Buffer.BlockCopy(jpegBytes, 0, buffer, HeaderSize, jpegBytes.Length);
        return buffer;
    }

    public static bool TryUnpack(ReadOnlySpan<byte> payload, out RemoteDesktopFrameData frame, out string? error)
    {
        frame = default;
        if (payload.Length < HeaderSize + 2)
        {
            error = "RemoteDesktopFrame payload is truncated.";
            return false;
        }

        int version = payload[0];
        if (version != RemoteDesktopProtocol.ProtocolVersion)
        {
            error = $"Unsupported RemoteDesktopFrame version {version}.";
            return false;
        }

        var sessionId = new Guid(payload.Slice(1, 16));
        if (sessionId == Guid.Empty)
        {
            error = "RemoteDesktopFrame has an empty SessionId.";
            return false;
        }

        byte flags        = payload[17];
        bool isKeyFrame   = (flags & FlagKeyFrame) != 0;
        bool isDirty      = (flags & FlagDirtyRegion) != 0;
        int seq           = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(18, 4));
        int desktopWidth  = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(22, 4));
        int desktopHeight = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(26, 4));
        int rectX         = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(30, 4));
        int rectY         = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(34, 4));
        int rectWidth     = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(38, 4));
        int rectHeight    = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(42, 4));

        if (desktopWidth <= 0 || desktopWidth > RemoteDesktopProtocol.MaxDesktopDimension ||
            desktopHeight <= 0 || desktopHeight > RemoteDesktopProtocol.MaxDesktopDimension)
        {
            error = "RemoteDesktopFrame desktop dimensions are out of range.";
            return false;
        }

        if (rectX < 0 || rectY < 0 || rectWidth <= 0 || rectHeight <= 0 ||
            rectX + rectWidth > desktopWidth || rectY + rectHeight > desktopHeight)
        {
            error = "RemoteDesktopFrame rectangle is outside desktop bounds.";
            return false;
        }

        var jpegSpan = payload.Slice(HeaderSize);
        if (jpegSpan.Length < 2 || jpegSpan[0] != 0xFF || jpegSpan[1] != 0xD8)
        {
            error = "RemoteDesktopFrame payload does not contain valid JPEG SOI header.";
            return false;
        }

        frame = new RemoteDesktopFrameData(
            version,
            sessionId,
            isKeyFrame,
            isDirty,
            seq,
            desktopWidth,
            desktopHeight,
            rectX,
            rectY,
            rectWidth,
            rectHeight,
            jpegSpan.ToArray());

        error = null;
        return true;
    }

    public static bool TryReadSessionId(ReadOnlySpan<byte> payload, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        if (payload.Length < HeaderSize + 2 || payload[0] != RemoteDesktopProtocol.ProtocolVersion)
            return false;
        sessionId = new Guid(payload.Slice(1, 16));
        return sessionId != Guid.Empty;
    }
}
