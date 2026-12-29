namespace RemoteAdminTool.Shared;

/// <summary>
/// Viewer -> Relay -> Host: requests explicit local user approval to open a TCP tunnel
/// to TargetHost:TargetPort on the Host's network (e.g. local web portal or Multi-Session RDP).
/// RelayServer overwrites OperatorId and OperatorDisplayName from the authenticated Admin session.
/// </summary>
public readonly record struct TunnelRequestMessage(
    int Version,
    string TunnelId,
    string TargetHost,
    int TargetPort,
    int LocalPort,
    string Label,
    string OperatorId,
    string OperatorDisplayName
);

/// <summary>Host -> Relay -> Viewer: local Host user explicitly approved this tunnel.</summary>
public readonly record struct TunnelApprovalMessage(
    int Version,
    string TunnelId,
    string TargetHost,
    int TargetPort,
    int LocalPort,
    string OperatorId
);

/// <summary>Host -> Relay -> Viewer: local Host user denied (or Service mode rejected) this tunnel.</summary>
public readonly record struct TunnelDenialMessage(
    int Version,
    string TunnelId,
    string TargetHost,
    int TargetPort,
    string Reason
);

/// <summary>Either direction: closes a specific tunnel (or all tunnels if TunnelId is empty).</summary>
public readonly record struct TunnelStopMessage(
    int Version,
    string TunnelId,
    string Reason,
    bool RevokedByHost = false
);

/// <summary>Viewer -> Host: open a new TCP connection under an approved TunnelId.</summary>
public readonly record struct TunnelConnOpenMessage(
    int Version,
    string TunnelId,
    string ConnectionId
);

/// <summary>Host -> Viewer: reports whether the Host-side TCP connect succeeded.</summary>
public readonly record struct TunnelConnAckMessage(
    int Version,
    string TunnelId,
    string ConnectionId,
    bool Success,
    string? Error = null
);

/// <summary>Either direction: gracefully close a specific proxied TCP socket.</summary>
public readonly record struct TunnelConnCloseMessage(
    int Version,
    string TunnelId,
    string ConnectionId,
    string? Reason = null
);

public static class TunnelProtocol
{
    public const int ProtocolVersion = 1;
    public const int MaxTargetHostLength = 255;
    public const int MaxChunkBytes = 32 * 1024;
    public const int MaxConnectionsPerTunnel = 32;

    public static bool IsTunnelMessage(MessageType type) => type is
        MessageType.TunnelRequest or
        MessageType.TunnelApproval or
        MessageType.TunnelDenial or
        MessageType.TunnelStop or
        MessageType.TunnelConnOpen or
        MessageType.TunnelConnAck or
        MessageType.TunnelConnData or
        MessageType.TunnelConnClose;

    public static bool IsValidGuidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        Guid.TryParse(id, out var g) &&
        g != Guid.Empty;

    public static (bool IsValid, string? Error) ValidateRequest(TunnelRequestMessage msg)
    {
        if (msg.Version != ProtocolVersion)
            return (false, $"Unsupported Tunnel protocol version {msg.Version}.");
        if (!IsValidGuidId(msg.TunnelId))
            return (false, "Invalid or empty TunnelId.");
        if (string.IsNullOrWhiteSpace(msg.TargetHost) || msg.TargetHost.Length > MaxTargetHostLength)
            return (false, "Invalid TargetHost.");
        if (msg.TargetHost.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return (false, "TargetHost contains invalid characters.");
        if (msg.TargetPort < 1 || msg.TargetPort > 65535)
            return (false, "TargetPort must be between 1 and 65535.");
        if (msg.LocalPort < 1024 || msg.LocalPort > 65535)
            return (false, "LocalPort must be between 1024 and 65535.");
        return (true, null);
    }
}

/// <summary>
/// Binary codec for TunnelConnData:
///   [0..16]  16B TunnelId GUID
///   [16..32] 16B ConnectionId GUID
///   [32..]   raw TCP payload bytes
/// </summary>
public static class TunnelDataCodec
{
    public const int HeaderSize = 32;

    public static byte[] Pack(Guid tunnelId, Guid connectionId, ReadOnlySpan<byte> data)
    {
        if (tunnelId == Guid.Empty) throw new ArgumentException("TunnelId cannot be empty.", nameof(tunnelId));
        if (connectionId == Guid.Empty) throw new ArgumentException("ConnectionId cannot be empty.", nameof(connectionId));

        var buf = new byte[HeaderSize + data.Length];
        tunnelId.TryWriteBytes(buf.AsSpan(0, 16));
        connectionId.TryWriteBytes(buf.AsSpan(16, 16));
        data.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    public static bool TryUnpack(ReadOnlySpan<byte> payload, out Guid tunnelId, out Guid connectionId, out ReadOnlySpan<byte> data)
    {
        tunnelId = Guid.Empty;
        connectionId = Guid.Empty;
        data = ReadOnlySpan<byte>.Empty;

        if (payload.Length < HeaderSize) return false;
        tunnelId = new Guid(payload.Slice(0, 16));
        connectionId = new Guid(payload.Slice(16, 16));
        if (tunnelId == Guid.Empty || connectionId == Guid.Empty) return false;

        data = payload.Slice(HeaderSize);
        return true;
    }

    public static bool TryReadTunnelId(ReadOnlySpan<byte> payload, out Guid tunnelId)
    {
        tunnelId = Guid.Empty;
        if (payload.Length < HeaderSize) return false;
        tunnelId = new Guid(payload.Slice(0, 16));
        return tunnelId != Guid.Empty;
    }
}
