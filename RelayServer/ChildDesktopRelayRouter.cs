using System.Text.Json;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.RelayServer;

/// <summary>
/// Per-session security router for Consented Side-by-Side Child Desktop attached to a single SessionRelay.
/// Stamps authenticated OperatorId/OperatorDisplayName on ChildDesktopRequest, enforces the Host-approved
/// SessionId, blocks unapproved input/frames, and synthesizes ChildDesktopStop on session teardown.
/// </summary>
public sealed class ChildDesktopRelayRouter
{
    private readonly object _sync = new();
    private readonly string _operatorId;
    private readonly string _operatorDisplayName;
    private Guid _approvedSessionId = Guid.Empty;

    public ChildDesktopRelayRouter(string operatorId, string operatorDisplayName)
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
                    case MessageType.ChildDesktopRequest:
                    {
                        var req = JsonSerializer.Deserialize<ChildDesktopRequestMessage>(payload);
                        var (valid, err) = ChildDesktopProtocol.ValidateRequest(req);
                        if (!valid) return (false, Array.Empty<byte>(), err);

                        var (w, h) = ChildDesktopProtocol.ClampSize(req.Width, req.Height);
                        var stamped = req with
                        {
                            Width = w,
                            Height = h,
                            OperatorId = _operatorId,
                            OperatorDisplayName = _operatorDisplayName
                        };
                        return (true, JsonSerializer.SerializeToUtf8Bytes(stamped), null);
                    }

                    case MessageType.ChildDesktopStop:
                    {
                        var stop = JsonSerializer.Deserialize<ChildDesktopStopMessage>(payload);
                        if (!Guid.TryParse(stop.SessionId, out var sid) || sid == Guid.Empty || sid == _approvedSessionId)
                            _approvedSessionId = Guid.Empty;

                        var normalized = stop with { RevokedByHost = false };
                        return (true, JsonSerializer.SerializeToUtf8Bytes(normalized), null);
                    }

                    case MessageType.ChildDesktopInput:
                    {
                        var input = JsonSerializer.Deserialize<ChildDesktopInputMessage>(payload);
                        if (_approvedSessionId == Guid.Empty ||
                            !Guid.TryParse(input.SessionId, out var sid) ||
                            sid != _approvedSessionId)
                        {
                            return (false, Array.Empty<byte>(), "Rejected ChildDesktopInput for unapproved SessionId.");
                        }
                        return (true, payload, null);
                    }

                    default:
                        return (false, Array.Empty<byte>(), $"Message {type} is not allowed from Admin to Host.");
                }
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<byte>(), $"Malformed ChildDesktop message from Admin: {ex.Message}");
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
                    case MessageType.ChildDesktopApproval:
                    {
                        var app = JsonSerializer.Deserialize<ChildDesktopApprovalMessage>(payload);
                        if (app.Version != ChildDesktopProtocol.ProtocolVersion ||
                            !Guid.TryParse(app.SessionId, out var sid) || sid == Guid.Empty)
                            return (false, Array.Empty<byte>(), "Invalid ChildDesktopApproval payload.");
                        if (!string.Equals(app.OperatorId, _operatorId, StringComparison.Ordinal))
                            return (false, Array.Empty<byte>(), "ChildDesktopApproval OperatorId mismatch.");

                        _approvedSessionId = sid;
                        return (true, payload, null);
                    }

                    case MessageType.ChildDesktopDenial:
                        return (true, payload, null);

                    case MessageType.ChildDesktopStop:
                    {
                        var stop = JsonSerializer.Deserialize<ChildDesktopStopMessage>(payload);
                        if (!Guid.TryParse(stop.SessionId, out var sid) || sid == Guid.Empty || sid == _approvedSessionId)
                            _approvedSessionId = Guid.Empty;
                        return (true, payload, null);
                    }

                    case MessageType.ChildDesktopStatus:
                        return (true, payload, null);

                    case MessageType.ChildDesktopFrame:
                    {
                        if (_approvedSessionId == Guid.Empty ||
                            !ChildDesktopFrameCodec.TryReadSessionId(payload, out var sid) ||
                            sid != _approvedSessionId)
                        {
                            return (false, Array.Empty<byte>(), "Dropped ChildDesktopFrame for inactive SessionId.");
                        }
                        return (true, payload, null);
                    }

                    default:
                        return (false, Array.Empty<byte>(), $"Message {type} is not allowed from Host to Admin.");
                }
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<byte>(), $"Malformed ChildDesktop message from Host: {ex.Message}");
            }
        }
    }

    public byte[]? EndSessionAndBuildStopPayload(string reason)
    {
        lock (_sync)
        {
            if (_approvedSessionId == Guid.Empty) return null;
            var sid = _approvedSessionId.ToString("D");
            _approvedSessionId = Guid.Empty;
            var stop = new ChildDesktopStopMessage(ChildDesktopProtocol.ProtocolVersion, sid, reason, RevokedByHost: false);
            return JsonSerializer.SerializeToUtf8Bytes(stop);
        }
    }
}
