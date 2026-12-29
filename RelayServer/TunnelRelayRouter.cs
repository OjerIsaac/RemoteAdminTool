using System.Text.Json;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.RelayServer;

/// <summary>
/// Per-session security router for Consented TCP Tunnels attached to a single SessionRelay.
/// Stamps authenticated OperatorId/OperatorDisplayName on TunnelRequest, tracks Host-approved
/// TunnelIds, blocks traffic for unapproved or cross-session tunnels, and cleans up on disconnect.
/// </summary>
public sealed class TunnelRelayRouter
{
    private readonly object _sync = new();
    private readonly string _operatorId;
    private readonly string _operatorDisplayName;
    private readonly HashSet<Guid> _approvedTunnels = new();

    public TunnelRelayRouter(string operatorId, string operatorDisplayName)
    {
        _operatorId = string.IsNullOrWhiteSpace(operatorId) ? "unknown" : operatorId;
        _operatorDisplayName = string.IsNullOrWhiteSpace(operatorDisplayName) ? "Authorized Admin" : operatorDisplayName;
    }

    public (bool Forward, byte[] Payload, string? RejectReason) ProcessAdminToHost(MessageType type, byte[] payload)
    {
        lock (_sync)
        {
            try
            {
                switch (type)
                {
                    case MessageType.TunnelRequest:
                    {
                        var req = JsonSerializer.Deserialize<TunnelRequestMessage>(payload);
                        var (valid, err) = TunnelProtocol.ValidateRequest(req);
                        if (!valid) return (false, Array.Empty<byte>(), err);

                        // Stamp authentic operator identity from RelayServer auth state
                        var stamped = req with
                        {
                            OperatorId = _operatorId,
                            OperatorDisplayName = _operatorDisplayName
                        };
                        return (true, JsonSerializer.SerializeToUtf8Bytes(stamped), null);
                    }

                    case MessageType.TunnelStop:
                    {
                        var stop = JsonSerializer.Deserialize<TunnelStopMessage>(payload);
                        if (Guid.TryParse(stop.TunnelId, out var tid) && tid != Guid.Empty)
                            _approvedTunnels.Remove(tid);
                        else
                            _approvedTunnels.Clear();

                        var normalized = stop with { RevokedByHost = false };
                        return (true, JsonSerializer.SerializeToUtf8Bytes(normalized), null);
                    }

                    case MessageType.TunnelConnOpen:
                    {
                        var open = JsonSerializer.Deserialize<TunnelConnOpenMessage>(payload);
                        if (!Guid.TryParse(open.TunnelId, out var tid) || !_approvedTunnels.Contains(tid))
                            return (false, Array.Empty<byte>(), "Rejected TunnelConnOpen for unapproved TunnelId.");
                        return (true, payload, null);
                    }

                    case MessageType.TunnelConnClose:
                    {
                        var close = JsonSerializer.Deserialize<TunnelConnCloseMessage>(payload);
                        if (!Guid.TryParse(close.TunnelId, out var tid) || !_approvedTunnels.Contains(tid))
                            return (false, Array.Empty<byte>(), "Rejected TunnelConnClose for unapproved TunnelId.");
                        return (true, payload, null);
                    }

                    case MessageType.TunnelConnData:
                    {
                        if (!TunnelDataCodec.TryReadTunnelId(payload, out var tid) || !_approvedTunnels.Contains(tid))
                            return (false, Array.Empty<byte>(), "Rejected TunnelConnData for unapproved TunnelId.");
                        return (true, payload, null);
                    }

                    default:
                        return (false, Array.Empty<byte>(), $"Message {type} is not allowed from Admin to Host.");
                }
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<byte>(), $"Malformed Tunnel message from Admin: {ex.Message}");
            }
        }
    }

    public (bool Forward, byte[] Payload, string? RejectReason) ProcessHostToAdmin(MessageType type, byte[] payload)
    {
        lock (_sync)
        {
            try
            {
                switch (type)
                {
                    case MessageType.TunnelApproval:
                    {
                        var app = JsonSerializer.Deserialize<TunnelApprovalMessage>(payload);
                        if (app.Version != TunnelProtocol.ProtocolVersion ||
                            !Guid.TryParse(app.TunnelId, out var tid) || tid == Guid.Empty)
                            return (false, Array.Empty<byte>(), "Invalid TunnelApproval payload.");
                        if (!string.Equals(app.OperatorId, _operatorId, StringComparison.Ordinal))
                            return (false, Array.Empty<byte>(), "TunnelApproval OperatorId mismatch.");

                        _approvedTunnels.Add(tid);
                        return (true, payload, null);
                    }

                    case MessageType.TunnelDenial:
                        return (true, payload, null);

                    case MessageType.TunnelStop:
                    {
                        var stop = JsonSerializer.Deserialize<TunnelStopMessage>(payload);
                        if (Guid.TryParse(stop.TunnelId, out var tid) && tid != Guid.Empty)
                            _approvedTunnels.Remove(tid);
                        else
                            _approvedTunnels.Clear();
                        return (true, payload, null);
                    }

                    case MessageType.TunnelConnAck:
                    case MessageType.TunnelConnClose:
                        return (true, payload, null);

                    case MessageType.TunnelConnData:
                    {
                        if (!TunnelDataCodec.TryReadTunnelId(payload, out var tid) || !_approvedTunnels.Contains(tid))
                            return (false, Array.Empty<byte>(), "Dropped TunnelConnData for inactive TunnelId.");
                        return (true, payload, null);
                    }

                    default:
                        return (false, Array.Empty<byte>(), $"Message {type} is not allowed from Host to Admin.");
                }
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<byte>(), $"Malformed Tunnel message from Host: {ex.Message}");
            }
        }
    }

    public byte[]? EndSessionAndBuildStopAllPayload(string reason)
    {
        lock (_sync)
        {
            if (_approvedTunnels.Count == 0) return null;
            _approvedTunnels.Clear();
            var stop = new TunnelStopMessage(TunnelProtocol.ProtocolVersion, "", reason, RevokedByHost: false);
            return JsonSerializer.SerializeToUtf8Bytes(stop);
        }
    }
}
