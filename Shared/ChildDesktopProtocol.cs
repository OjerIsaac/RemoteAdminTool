using System.Buffers.Binary;

namespace RemoteAdminTool.Shared;

public enum ChildDesktopInputKind : byte
{
    MouseMove = 0,
    MouseDown = 1,
    MouseUp = 2,
    MouseWheel = 3,
    KeyDown = 4,
    KeyUp = 5
}

/// <summary>
/// Viewer -> Relay -> Host: requests explicit local interactive approval to open a visible
/// side-by-side Windows Child Session on the Host desktop with 100% independent mouse &amp; keyboard.
/// RelayServer overwrites OperatorId and OperatorDisplayName from the authenticated Admin session.
/// </summary>
public readonly record struct ChildDesktopRequestMessage(
    int Version,
    string SessionId,
    int Width,
    int Height,
    string OperatorId,
    string OperatorDisplayName
);

/// <summary>Host -> Relay -> Viewer: local Host user explicitly approved this Child Session.</summary>
public readonly record struct ChildDesktopApprovalMessage(
    int Version,
    string SessionId,
    string OperatorId,
    int ChildWindowsSessionId,
    int Width,
    int Height
);

/// <summary>Host -> Relay -> Viewer: local user denied or Host OS does not support Child Sessions.</summary>
public readonly record struct ChildDesktopDenialMessage(
    int Version,
    string SessionId,
    string Reason
);

/// <summary>Either direction: cleanly closes/logs off the Child Session or revokes access from Host.</summary>
public readonly record struct ChildDesktopStopMessage(
    int Version,
    string SessionId,
    string Reason,
    bool RevokedByHost = false
);

/// <summary>
/// Viewer -> Relay -> Host: mouse/keyboard input routed via local Named Pipe to the worker running
/// inside Child Session N (never touches the primary desktop's cursor or keyboard focus).
/// </summary>
public readonly record struct ChildDesktopInputMessage(
    int Version,
    string SessionId,
    ChildDesktopInputKind Kind,
    int X = 0,
    int Y = 0,
    byte Button = 0,     // 0=Left, 1=Right, 2=Middle
    int DeltaY = 0,
    int VirtualKeyCode = 0
);

/// <summary>Host -> Relay -> Viewer: live status sync (input enabled/paused, Windows SessionId, dimensions).</summary>
public readonly record struct ChildDesktopStatusMessage(
    int Version,
    string SessionId,
    bool IsActive,
    bool InputEnabled,
    int ChildWindowsSessionId,
    int Width,
    int Height,
    string? Message = null
);

public static class ChildDesktopProtocol
{
    public const int ProtocolVersion = 1;
    public const int MinWidth = 640;
    public const int MaxWidth = 1920;
    public const int MinHeight = 480;
    public const int MaxHeight = 1200;

    public static bool IsChildDesktopMessage(MessageType type) => type is
        MessageType.ChildDesktopRequest or
        MessageType.ChildDesktopApproval or
        MessageType.ChildDesktopDenial or
        MessageType.ChildDesktopStop or
        MessageType.ChildDesktopFrame or
        MessageType.ChildDesktopInput or
        MessageType.ChildDesktopStatus;

    public static bool IsValidGuidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        Guid.TryParse(id, out var g) &&
        g != Guid.Empty;

    public static (bool IsValid, string? Error) ValidateRequest(ChildDesktopRequestMessage msg)
    {
        if (msg.Version != ProtocolVersion)
            return (false, $"Unsupported ChildDesktop protocol version {msg.Version}.");
        if (!IsValidGuidId(msg.SessionId))
            return (false, "Invalid or empty SessionId.");
        return (true, null);
    }

    public static (int Width, int Height) ClampSize(int width, int height)
    {
        int w = width <= 0 ? 1024 : Math.Clamp(width, MinWidth, MaxWidth);
        int h = height <= 0 ? 720 : Math.Clamp(height, MinHeight, MaxHeight);
        return (w, h);
    }
}

/// <summary>
/// Binary codec for ChildDesktopFrame:
///   [0..16]  16B SessionId GUID
///   [16..20] int32 width (LE)
///   [20..24] int32 height (LE)
///   [24..]   JPEG bytes
/// </summary>
public static class ChildDesktopFrameCodec
{
    public const int HeaderSize = 24;

    public static byte[] Pack(Guid sessionId, int width, int height, ReadOnlySpan<byte> jpegBytes)
    {
        if (sessionId == Guid.Empty)
            throw new ArgumentException("SessionId cannot be empty.", nameof(sessionId));

        var buf = new byte[HeaderSize + jpegBytes.Length];
        sessionId.TryWriteBytes(buf.AsSpan(0, 16));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), height);
        jpegBytes.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    public static bool TryUnpack(
        ReadOnlySpan<byte> payload,
        out Guid sessionId,
        out int width,
        out int height,
        out ReadOnlySpan<byte> jpegBytes)
    {
        sessionId = Guid.Empty;
        width = 0;
        height = 0;
        jpegBytes = ReadOnlySpan<byte>.Empty;

        if (payload.Length <= HeaderSize) return false;
        sessionId = new Guid(payload.Slice(0, 16));
        if (sessionId == Guid.Empty) return false;

        width = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(20, 4));
        if (width <= 0 || height <= 0) return false;

        jpegBytes = payload.Slice(HeaderSize);
        return true;
    }

    public static bool TryReadSessionId(ReadOnlySpan<byte> payload, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        if (payload.Length < HeaderSize) return false;
        sessionId = new Guid(payload.Slice(0, 16));
        return sessionId != Guid.Empty;
    }
}
