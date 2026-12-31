using System.Buffers.Binary;

namespace RemoteAdminTool.Shared;

public enum WebWorkspaceInputKind : byte
{
    MouseMove = 0,
    MouseDown = 1,
    MouseUp = 2,
    MouseWheel = 3,
    KeyDown = 4,
    KeyUp = 5,
    TextInput = 6
}

public enum WebWorkspaceCommandKind : byte
{
    Navigate = 0,
    Back = 1,
    Forward = 2,
    Reload = 3,
    Resize = 4,
    ClearProfile = 5
}

/// <summary>
/// Viewer -> Relay -> Host: requests explicit local interactive approval to open a visible
/// side-by-side browser workspace on the Host desktop with independent CDP input.
/// RelayServer overwrites OperatorId and OperatorDisplayName from the authenticated Admin session.
/// </summary>
public readonly record struct WebWorkspaceRequestMessage(
    int Version,
    string WorkspaceId,
    string InitialUrl,
    int ViewportWidth,
    int ViewportHeight,
    string OperatorId,
    string OperatorDisplayName
);

/// <summary>Host -> Relay -> Viewer: local Host user explicitly approved this workspace.</summary>
public readonly record struct WebWorkspaceApprovalMessage(
    int Version,
    string WorkspaceId,
    string OperatorId,
    string CurrentUrl,
    int ViewportWidth,
    int ViewportHeight
);

/// <summary>Host -> Relay -> Viewer: local Host user denied or Host could not launch workspace.</summary>
public readonly record struct WebWorkspaceDenialMessage(
    int Version,
    string WorkspaceId,
    string Reason
);

/// <summary>Either direction: cleanly closes the workspace or revokes access from Host.</summary>
public readonly record struct WebWorkspaceStopMessage(
    int Version,
    string WorkspaceId,
    string Reason,
    bool RevokedByHost = false
);

/// <summary>
/// Viewer -> Relay -> Host: independent mouse/keyboard input dispatched directly via Chromium CDP
/// (never touches Win32 SendInput or steals the Host user's mouse cursor / keyboard focus).
/// </summary>
public readonly record struct WebWorkspaceInputMessage(
    int Version,
    string WorkspaceId,
    WebWorkspaceInputKind Kind,
    double X = 0,
    double Y = 0,
    byte Button = 0,       // 0=Left, 1=Right, 2=Middle
    int ClickCount = 1,
    double DeltaX = 0,
    double DeltaY = 0,
    int Modifiers = 0,     // CDP bitmask: Alt=1, Ctrl=2, Meta=4, Shift=8
    int VirtualKeyCode = 0,
    string? Key = null,
    string? Code = null,
    string? Text = null
);

/// <summary>Viewer -> Relay -> Host: browser navigation, viewport resize, or profile reset command.</summary>
public readonly record struct WebWorkspaceCommandMessage(
    int Version,
    string WorkspaceId,
    WebWorkspaceCommandKind Kind,
    string? Url = null,
    int Width = 0,
    int Height = 0
);

/// <summary>Host -> Relay -> Viewer: live status sync (URL, page title, input paused state, dimensions).</summary>
public readonly record struct WebWorkspaceStatusMessage(
    int Version,
    string WorkspaceId,
    bool IsActive,
    bool InputEnabled,
    string CurrentUrl,
    string PageTitle,
    int ViewportWidth,
    int ViewportHeight,
    string? Message = null
);

public static class WebWorkspaceProtocol
{
    public const int ProtocolVersion = 1;
    public const int MaxUrlLength = 2048;
    public const int MinViewportWidth = 320;
    public const int MaxViewportWidth = 1920;
    public const int MinViewportHeight = 240;
    public const int MaxViewportHeight = 1200;
    public const string DefaultUrl = "https://www.google.com";

    public static bool IsWebWorkspaceMessage(MessageType type) => type is
        MessageType.WebWorkspaceRequest or
        MessageType.WebWorkspaceApproval or
        MessageType.WebWorkspaceDenial or
        MessageType.WebWorkspaceStop or
        MessageType.WebWorkspaceFrame or
        MessageType.WebWorkspaceInput or
        MessageType.WebWorkspaceCommand or
        MessageType.WebWorkspaceStatus;

    public static bool IsValidGuidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        Guid.TryParse(id, out var g) &&
        g != Guid.Empty;

    /// <summary>
    /// Validates and normalizes navigation URLs. Only http:// and https:// schemes are permitted
    /// (blocks file://, javascript:, chrome://, edge://, etc.).
    /// </summary>
    public static (bool IsValid, string NormalizedUrl, string? Error) TryNormalizeSafeUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return (true, DefaultUrl, null);

        var trimmed = rawUrl.Trim();
        if (trimmed.Length > MaxUrlLength)
            return (false, string.Empty, "URL exceeds maximum length.");

        // Convenience: auto-prefix https:// if the user typed a bare domain like "google.com"
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            // Reject explicit dangerous schemes written without "://" such as "javascript:..." or "data:..."
            int colonIdx = trimmed.IndexOf(':');
            if (colonIdx > 0 && !trimmed[..colonIdx].Contains('.'))
            {
                // Could be "localhost:3000" or "javascript:alert(1)"
                var beforeColon = trimmed[..colonIdx];
                if (!string.Equals(beforeColon, "localhost", StringComparison.OrdinalIgnoreCase))
                    return (false, string.Empty, "Only http:// and https:// URLs are allowed.");
            }
            trimmed = trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)
                ? "http://" + trimmed
                : "https://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return (false, string.Empty, "Invalid URL format.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return (false, string.Empty, $"Scheme '{uri.Scheme}://' is not allowed. Only http:// and https:// are permitted.");
        }

        return (true, uri.AbsoluteUri, null);
    }

    public static (bool IsValid, string? Error) ValidateRequest(WebWorkspaceRequestMessage msg)
    {
        if (msg.Version != ProtocolVersion)
            return (false, $"Unsupported WebWorkspace protocol version {msg.Version}.");
        if (!IsValidGuidId(msg.WorkspaceId))
            return (false, "Invalid or empty WorkspaceId.");

        var (urlOk, _, urlErr) = TryNormalizeSafeUrl(msg.InitialUrl);
        if (!urlOk)
            return (false, urlErr);

        return (true, null);
    }

    public static (int Width, int Height) ClampViewport(int width, int height)
    {
        int w = width <= 0 ? 1024 : Math.Clamp(width, MinViewportWidth, MaxViewportWidth);
        int h = height <= 0 ? 720 : Math.Clamp(height, MinViewportHeight, MaxViewportHeight);
        return (w, h);
    }
}

/// <summary>
/// Binary codec for WebWorkspaceFrame:
///   [0..16]  16B WorkspaceId GUID
///   [16..20] int32 viewport width (LE)
///   [20..24] int32 viewport height (LE)
///   [24..]   JPEG bytes
/// </summary>
public static class WebWorkspaceFrameCodec
{
    public const int HeaderSize = 24;

    public static byte[] Pack(Guid workspaceId, int width, int height, ReadOnlySpan<byte> jpegBytes)
    {
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("WorkspaceId cannot be empty.", nameof(workspaceId));

        var buf = new byte[HeaderSize + jpegBytes.Length];
        workspaceId.TryWriteBytes(buf.AsSpan(0, 16));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), height);
        jpegBytes.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    public static bool TryUnpack(
        ReadOnlySpan<byte> payload,
        out Guid workspaceId,
        out int width,
        out int height,
        out ReadOnlySpan<byte> jpegBytes)
    {
        workspaceId = Guid.Empty;
        width = 0;
        height = 0;
        jpegBytes = ReadOnlySpan<byte>.Empty;

        if (payload.Length <= HeaderSize) return false;
        workspaceId = new Guid(payload.Slice(0, 16));
        if (workspaceId == Guid.Empty) return false;

        width = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(20, 4));
        if (width <= 0 || height <= 0) return false;

        jpegBytes = payload.Slice(HeaderSize);
        return true;
    }

    public static bool TryReadWorkspaceId(ReadOnlySpan<byte> payload, out Guid workspaceId)
    {
        workspaceId = Guid.Empty;
        if (payload.Length < HeaderSize) return false;
        workspaceId = new Guid(payload.Slice(0, 16));
        return workspaceId != Guid.Empty;
    }
}
