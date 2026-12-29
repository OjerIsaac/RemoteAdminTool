using System.Text.Json;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.RelayServer;

/// <summary>
/// Per-session Remote Desktop (VNC) security router attached to a single authenticated SessionRelay.
/// Enforces:
///   - Authentic OperatorId / OperatorDisplayName stamping (Viewer cannot spoof identity)
///   - Strict session isolation (frames/inputs bound to a single active SessionId)
///   - Defense-in-depth input blocking unless VIEW_AND_CONTROL has been approved by the Host
///   - Clean teardown & RemoteDesktopStop synthesis on disconnect / network interruption
/// </summary>
public sealed class RemoteDesktopRelayRouter
{
    private readonly object _sync = new();
    private readonly string _operatorId;
    private readonly string _operatorDisplayName;

    private string? _pendingSessionId;
    private string? _activeSessionId;
    private RemoteDesktopAccessMode _activeMode = RemoteDesktopAccessMode.None;

    public RemoteDesktopRelayRouter(string operatorId, string operatorDisplayName)
    {
        _operatorId = string.IsNullOrWhiteSpace(operatorId) ? "unknown" : operatorId;
        _operatorDisplayName = string.IsNullOrWhiteSpace(operatorDisplayName) ? "Authorized Admin" : operatorDisplayName;
    }

    public string? ActiveSessionId { get { lock (_sync) return _activeSessionId; } }
    public RemoteDesktopAccessMode ActiveMode { get { lock (_sync) return _activeMode; } }

    /// <summary>
    /// Validates and normalizes an Admin -> Host Remote Desktop message.
    /// Returns Forward=false if invalid, cross-session, or unauthorized.
    /// </summary>
    public (bool Forward, byte[] Payload, string? RejectReason) ProcessAdminToHost(MessageType type, byte[] payload)
    {
        lock (_sync)
        {
            try
            {
                switch (type)
                {
                    case MessageType.RemoteDesktopRequest:
                    {
                        var req = JsonSerializer.Deserialize<RemoteDesktopRequestMessage>(payload);
                        var (valid, err) = RemoteDesktopProtocol.ValidateRequest(req);
                        if (!valid) return (false, Array.Empty<byte>(), err);

                        if (req.IsEscalation)
                        {
                            if (_activeSessionId is null ||
                                !string.Equals(_activeSessionId, req.SessionId, StringComparison.OrdinalIgnoreCase))
                                return (false, Array.Empty<byte>(), "Escalation request does not match active Remote Desktop session.");
                            if (req.RequestedMode != RemoteDesktopAccessMode.ViewAndControl)
                                return (false, Array.Empty<byte>(), "Escalation must request VIEW_AND_CONTROL.");
                        }

                        // Stamp authentic operator identity from RelayServer auth state (never trust client-supplied values)
                        var stamped = req with
                        {
                            OperatorId = _operatorId,
                            OperatorDisplayName = _operatorDisplayName
                        };
                        _pendingSessionId = stamped.SessionId;
                        return (true, JsonSerializer.SerializeToUtf8Bytes(stamped), null);
                    }

                    case MessageType.RemoteDesktopStart:
                    {
                        var start = JsonSerializer.Deserialize<RemoteDesktopStartMessage>(payload);
                        var (valid, err) = RemoteDesktopProtocol.ValidateStart(start);
                        if (!valid) return (false, Array.Empty<byte>(), err);

                        if (_activeSessionId is null ||
                            !string.Equals(_activeSessionId, start.SessionId, StringComparison.OrdinalIgnoreCase))
                            return (false, Array.Empty<byte>(), "RemoteDesktopStart SessionId does not match an approved session.");

                        return (true, payload, null);
                    }

                    case MessageType.RemoteDesktopInput:
                    {
                        var input = JsonSerializer.Deserialize<RemoteDesktopInputMessage>(payload);
                        var (valid, err) = RemoteDesktopProtocol.ValidateInput(input);
                        if (!valid) return (false, Array.Empty<byte>(), err);

                        if (_activeSessionId is null ||
                            !string.Equals(_activeSessionId, input.SessionId, StringComparison.OrdinalIgnoreCase))
                            return (false, Array.Empty<byte>(), "Rejected input for unknown or expired Remote Desktop SessionId.");

                        if (_activeMode != RemoteDesktopAccessMode.ViewAndControl)
                            return (false, Array.Empty<byte>(), "Rejected input: Remote Desktop session is not authorized for VIEW_AND_CONTROL.");

                        return (true, payload, null);
                    }

                    case MessageType.RemoteDesktopStop:
                    {
                        var stop = JsonSerializer.Deserialize<RemoteDesktopStopMessage>(payload);
                        var (valid, err) = RemoteDesktopProtocol.ValidateStop(stop);
                        if (!valid) return (false, Array.Empty<byte>(), err);

                        var targetId = !string.IsNullOrWhiteSpace(stop.SessionId)
                            ? stop.SessionId
                            : (_activeSessionId ?? _pendingSessionId ?? Guid.Empty.ToString("D"));

                        ClearStateLocked();
                        var normalized = stop with { SessionId = targetId, RevokedByHost = false };
                        return (true, JsonSerializer.SerializeToUtf8Bytes(normalized), null);
                    }

                    default:
                        return (false, Array.Empty<byte>(), $"Message {type} is not allowed from Admin to Host.");
                }
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<byte>(), $"Malformed Remote Desktop message from Admin: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Validates a Host -> Admin Remote Desktop message and updates Relay session tracking.
    /// Never broadcasts to any other Admin; only returns Forward=true for the paired Admin.
    /// </summary>
    public (bool Forward, byte[] Payload, string? RejectReason) ProcessHostToAdmin(MessageType type, byte[] payload)
    {
        lock (_sync)
        {
            try
            {
                switch (type)
                {
                    case MessageType.RemoteDesktopApproval:
                    {
                        var approval = JsonSerializer.Deserialize<RemoteDesktopApprovalMessage>(payload);
                        if (approval.Version != RemoteDesktopProtocol.ProtocolVersion ||
                            !RemoteDesktopProtocol.IsValidSessionId(approval.SessionId) ||
                            approval.GrantedMode is not (RemoteDesktopAccessMode.ViewOnly or RemoteDesktopAccessMode.ViewAndControl))
                            return (false, Array.Empty<byte>(), "Invalid RemoteDesktopApproval payload.");

                        if (!string.Equals(approval.OperatorId, _operatorId, StringComparison.Ordinal))
                            return (false, Array.Empty<byte>(), "RemoteDesktopApproval OperatorId mismatch.");

                        _activeSessionId = approval.SessionId;
                        _activeMode = approval.GrantedMode;
                        _pendingSessionId = null;
                        return (true, payload, null);
                    }

                    case MessageType.RemoteDesktopDenial:
                    {
                        var denial = JsonSerializer.Deserialize<RemoteDesktopDenialMessage>(payload);
                        if (denial.Version != RemoteDesktopProtocol.ProtocolVersion)
                            return (false, Array.Empty<byte>(), "Invalid RemoteDesktopDenial version.");

                        // If this was an escalation denial on an active VIEW_ONLY session, keep VIEW_ONLY intact.
                        if (string.Equals(_pendingSessionId, denial.SessionId, StringComparison.OrdinalIgnoreCase))
                            _pendingSessionId = null;

                        return (true, payload, null);
                    }

                    case MessageType.RemoteDesktopFrame:
                    {
                        if (_activeSessionId is null || _activeMode == RemoteDesktopAccessMode.None)
                            return (false, Array.Empty<byte>(), "Dropped frame for inactive Remote Desktop session.");

                        if (!RemoteDesktopFrameCodec.TryReadSessionId(payload, out var frameSessionId) ||
                            !Guid.TryParse(_activeSessionId, out var activeGuid) ||
                            frameSessionId != activeGuid)
                            return (false, Array.Empty<byte>(), "Dropped frame with mismatched Remote Desktop SessionId.");

                        return (true, payload, null);
                    }

                    case MessageType.RemoteDesktopStop:
                    {
                        var stop = JsonSerializer.Deserialize<RemoteDesktopStopMessage>(payload);
                        ClearStateLocked();
                        return (true, payload, null);
                    }

                    case MessageType.RemoteDesktopStatus:
                    {
                        var status = JsonSerializer.Deserialize<RemoteDesktopStatusMessage>(payload);
                        if (status.State is RemoteDesktopSessionState.Revoked or RemoteDesktopSessionState.Disconnected or RemoteDesktopSessionState.Idle)
                        {
                            ClearStateLocked();
                        }
                        else if (status.State == RemoteDesktopSessionState.ActiveViewOnly &&
                                 RemoteDesktopProtocol.IsValidSessionId(status.SessionId))
                        {
                            _activeSessionId = status.SessionId;
                            _activeMode = RemoteDesktopAccessMode.ViewOnly;
                        }
                        else if (status.State == RemoteDesktopSessionState.ActiveViewAndControl &&
                                 RemoteDesktopProtocol.IsValidSessionId(status.SessionId))
                        {
                            _activeSessionId = status.SessionId;
                            _activeMode = RemoteDesktopAccessMode.ViewAndControl;
                        }
                        return (true, payload, null);
                    }

                    default:
                        return (false, Array.Empty<byte>(), $"Message {type} is not allowed from Host to Admin.");
                }
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<byte>(), $"Malformed Remote Desktop message from Host: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Clears state when the relay session ends (disconnect / network interruption) and builds
    /// a RemoteDesktopStop payload if a session was active or pending.
    /// </summary>
    public byte[]? EndSessionAndBuildStopPayload(string reason, bool revokedByHost)
    {
        lock (_sync)
        {
            var id = _activeSessionId ?? _pendingSessionId;
            ClearStateLocked();
            if (string.IsNullOrWhiteSpace(id)) return null;

            var stop = new RemoteDesktopStopMessage(
                RemoteDesktopProtocol.ProtocolVersion,
                id,
                reason,
                revokedByHost);
            return JsonSerializer.SerializeToUtf8Bytes(stop);
        }
    }

    private void ClearStateLocked()
    {
        _activeSessionId = null;
        _pendingSessionId = null;
        _activeMode = RemoteDesktopAccessMode.None;
    }
}
