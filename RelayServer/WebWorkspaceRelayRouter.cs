using System.Text.Json;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.RelayServer;

/// <summary>
/// Per-session security router for Consented Side-by-Side Web Workspace attached to a single SessionRelay.
/// Stamps authenticated OperatorId/OperatorDisplayName on WebWorkspaceRequest, tracks the Host-approved
/// WorkspaceId, blocks input/commands/frames for unapproved or mismatched workspaces, and cleans up on disconnect.
/// </summary>
public sealed class WebWorkspaceRelayRouter
{
    private readonly object _sync = new();
    private readonly string _operatorId;
    private readonly string _operatorDisplayName;
    private Guid _approvedWorkspaceId = Guid.Empty;

    public WebWorkspaceRelayRouter(string operatorId, string operatorDisplayName)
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
                    case MessageType.WebWorkspaceRequest:
                    {
                        var req = JsonSerializer.Deserialize<WebWorkspaceRequestMessage>(payload);
                        var (valid, err) = WebWorkspaceProtocol.ValidateRequest(req);
                        if (!valid) return (false, Array.Empty<byte>(), err);

                        var (_, normalizedUrl, _) = WebWorkspaceProtocol.TryNormalizeSafeUrl(req.InitialUrl);
                        var (w, h) = WebWorkspaceProtocol.ClampViewport(req.ViewportWidth, req.ViewportHeight);

                        // Stamp authentic operator identity from RelayServer auth state
                        var stamped = req with
                        {
                            InitialUrl = normalizedUrl,
                            ViewportWidth = w,
                            ViewportHeight = h,
                            OperatorId = _operatorId,
                            OperatorDisplayName = _operatorDisplayName
                        };
                        return (true, JsonSerializer.SerializeToUtf8Bytes(stamped), null);
                    }

                    case MessageType.WebWorkspaceStop:
                    {
                        var stop = JsonSerializer.Deserialize<WebWorkspaceStopMessage>(payload);
                        if (!Guid.TryParse(stop.WorkspaceId, out var wid) || wid == Guid.Empty || wid == _approvedWorkspaceId)
                            _approvedWorkspaceId = Guid.Empty;

                        var normalized = stop with { RevokedByHost = false };
                        return (true, JsonSerializer.SerializeToUtf8Bytes(normalized), null);
                    }

                    case MessageType.WebWorkspaceInput:
                    {
                        var input = JsonSerializer.Deserialize<WebWorkspaceInputMessage>(payload);
                        if (_approvedWorkspaceId == Guid.Empty ||
                            !Guid.TryParse(input.WorkspaceId, out var wid) ||
                            wid != _approvedWorkspaceId)
                        {
                            return (false, Array.Empty<byte>(), "Rejected WebWorkspaceInput for unapproved WorkspaceId.");
                        }
                        return (true, payload, null);
                    }

                    case MessageType.WebWorkspaceCommand:
                    {
                        var cmd = JsonSerializer.Deserialize<WebWorkspaceCommandMessage>(payload);
                        if (_approvedWorkspaceId == Guid.Empty ||
                            !Guid.TryParse(cmd.WorkspaceId, out var wid) ||
                            wid != _approvedWorkspaceId)
                        {
                            return (false, Array.Empty<byte>(), "Rejected WebWorkspaceCommand for unapproved WorkspaceId.");
                        }
                        if (cmd.Kind == WebWorkspaceCommandKind.Navigate)
                        {
                            var (urlOk, normalizedUrl, urlErr) = WebWorkspaceProtocol.TryNormalizeSafeUrl(cmd.Url);
                            if (!urlOk)
                                return (false, Array.Empty<byte>(), urlErr ?? "Blocked disallowed URL scheme.");
                            cmd = cmd with { Url = normalizedUrl };
                            return (true, JsonSerializer.SerializeToUtf8Bytes(cmd), null);
                        }
                        return (true, payload, null);
                    }

                    default:
                        return (false, Array.Empty<byte>(), $"Message {type} is not allowed from Admin to Host.");
                }
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<byte>(), $"Malformed WebWorkspace message from Admin: {ex.Message}");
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
                    case MessageType.WebWorkspaceApproval:
                    {
                        var app = JsonSerializer.Deserialize<WebWorkspaceApprovalMessage>(payload);
                        if (app.Version != WebWorkspaceProtocol.ProtocolVersion ||
                            !Guid.TryParse(app.WorkspaceId, out var wid) || wid == Guid.Empty)
                            return (false, Array.Empty<byte>(), "Invalid WebWorkspaceApproval payload.");
                        if (!string.Equals(app.OperatorId, _operatorId, StringComparison.Ordinal))
                            return (false, Array.Empty<byte>(), "WebWorkspaceApproval OperatorId mismatch.");

                        _approvedWorkspaceId = wid;
                        return (true, payload, null);
                    }

                    case MessageType.WebWorkspaceDenial:
                        return (true, payload, null);

                    case MessageType.WebWorkspaceStop:
                    {
                        var stop = JsonSerializer.Deserialize<WebWorkspaceStopMessage>(payload);
                        if (!Guid.TryParse(stop.WorkspaceId, out var wid) || wid == Guid.Empty || wid == _approvedWorkspaceId)
                            _approvedWorkspaceId = Guid.Empty;
                        return (true, payload, null);
                    }

                    case MessageType.WebWorkspaceStatus:
                        return (true, payload, null);

                    case MessageType.WebWorkspaceFrame:
                    {
                        if (_approvedWorkspaceId == Guid.Empty ||
                            !WebWorkspaceFrameCodec.TryReadWorkspaceId(payload, out var wid) ||
                            wid != _approvedWorkspaceId)
                        {
                            return (false, Array.Empty<byte>(), "Dropped WebWorkspaceFrame for inactive WorkspaceId.");
                        }
                        return (true, payload, null);
                    }

                    default:
                        return (false, Array.Empty<byte>(), $"Message {type} is not allowed from Host to Admin.");
                }
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<byte>(), $"Malformed WebWorkspace message from Host: {ex.Message}");
            }
        }
    }

    public byte[]? EndSessionAndBuildStopPayload(string reason)
    {
        lock (_sync)
        {
            if (_approvedWorkspaceId == Guid.Empty) return null;
            var wid = _approvedWorkspaceId.ToString("D");
            _approvedWorkspaceId = Guid.Empty;
            var stop = new WebWorkspaceStopMessage(WebWorkspaceProtocol.ProtocolVersion, wid, reason, RevokedByHost: false);
            return JsonSerializer.SerializeToUtf8Bytes(stop);
        }
    }
}
