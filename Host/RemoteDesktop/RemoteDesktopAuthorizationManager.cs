using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.RemoteDesktop;

/// <summary>
/// Decision explicitly chosen by the local interactive user on the Host machine.
/// </summary>
public enum RemoteDesktopConsentDecision : byte
{
    Deny                = 0,
    AllowViewOnly       = 1,
    AllowViewAndControl = 2
}

/// <summary>
/// Full result of the local interactive consent prompt, including the chosen permission level
/// and optional single-window sharing target (IntPtr.Zero = Full Screen).
/// </summary>
public readonly record struct RemoteDesktopConsentResult(
    RemoteDesktopConsentDecision Decision,
    IntPtr SharedWindowHandle = default,
    string? SharedWindowTitle = null
);

/// <summary>
/// Abstraction over the local interactive consent prompt.
/// </summary>
public interface IRemoteDesktopConsentPrompter
{
    RemoteDesktopConsentResult Prompt(
        string operatorDisplayName,
        string operatorId,
        RemoteDesktopAccessMode requestedMode,
        bool isEscalation);
}

/// <summary>
/// Structured authorization and session lifecycle audit record.
/// </summary>
public sealed record RemoteDesktopAuditEvent(
    DateTimeOffset TimestampUtc,
    string EventType,
    string? SessionId,
    string? OperatorId,
    RemoteDesktopAccessMode Mode,
    string Details
);

/// <summary>
/// Result returned by <see cref="RemoteDesktopAuthorizationManager.HandleRequest"/>.
/// </summary>
public sealed record RemoteDesktopRequestResult(
    bool Approved,
    RemoteDesktopAccessMode GrantedMode,
    DateTimeOffset? ExpiresAtUtc,
    string? DenialReason
);

/// <summary>
/// Authoritative Host-side authorization manager for Consent-Based Remote Desktop (VNC).
///
/// Security invariants:
///   - Every new session requires explicit local approval via <see cref="IRemoteDesktopConsentPrompter"/>.
///   - Silent mode, unattended mode, administrator privileges, and Windows Service execution
///     NEVER bypass consent.
///   - Dual-mode enforcement: VIEW_ONLY rejects all mouse and keyboard input; VIEW_AND_CONTROL
///     permits authorized input bound to SessionId + OperatorId + non-expired grant.
///   - Escalation from VIEW_ONLY to VIEW_AND_CONTROL requires a fresh local approval;
///     if denied, the session remains in VIEW_ONLY.
///   - Revocation or disconnect immediately clears authorization.
/// </summary>
public sealed class RemoteDesktopAuthorizationManager
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromHours(4);

    private readonly object _sync = new();
    private readonly bool _interactiveDesktopAvailable;
    private readonly IRemoteDesktopConsentPrompter _prompter;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _sessionLifetime;
    private readonly Action<RemoteDesktopAuditEvent>? _auditSink;
    private readonly List<RemoteDesktopAuditEvent> _auditLog = new();

    private RemoteDesktopSessionState _state = RemoteDesktopSessionState.Idle;
    private string? _activeSessionId;
    private string? _activeOperatorId;
    private string? _activeOperatorDisplayName;
    private RemoteDesktopAccessMode _activeMode = RemoteDesktopAccessMode.None;
    private DateTimeOffset? _expiresAtUtc;
    private IntPtr _sharedWindowHandle;
    private string? _sharedWindowTitle;

    public RemoteDesktopAuthorizationManager(
        bool interactiveDesktopAvailable,
        IRemoteDesktopConsentPrompter prompter,
        Func<DateTimeOffset>? utcNowProvider = null,
        TimeSpan? sessionLifetime = null,
        Action<RemoteDesktopAuditEvent>? auditSink = null)
    {
        _interactiveDesktopAvailable = interactiveDesktopAvailable;
        _prompter = prompter ?? throw new ArgumentNullException(nameof(prompter));
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _sessionLifetime = sessionLifetime is { TotalSeconds: > 0 } ? sessionLifetime.Value : DefaultSessionLifetime;
        _auditSink = auditSink;
    }

    public RemoteDesktopSessionState CurrentState { get { lock (_sync) return _state; } }
    public string? ActiveSessionId { get { lock (_sync) return _activeSessionId; } }
    public string? ActiveOperatorId { get { lock (_sync) return _activeOperatorId; } }
    public string? ActiveOperatorDisplayName { get { lock (_sync) return _activeOperatorDisplayName; } }
    public RemoteDesktopAccessMode ActiveMode { get { lock (_sync) return _activeMode; } }
    public DateTimeOffset? ExpiresAtUtc { get { lock (_sync) return _expiresAtUtc; } }
    public IntPtr SharedWindowHandle { get { lock (_sync) return _sharedWindowHandle; } }
    public string? SharedWindowTitle { get { lock (_sync) return _sharedWindowTitle; } }
    public IReadOnlyList<RemoteDesktopAuditEvent> AuditLog { get { lock (_sync) return _auditLog.ToArray(); } }

    /// <summary>
    /// Evaluates a RemoteDesktopRequest (initial session or VIEW_ONLY -> VIEW_AND_CONTROL escalation)
    /// by requiring an explicit local user decision.
    /// </summary>
    public RemoteDesktopRequestResult HandleRequest(RemoteDesktopRequestMessage req)
    {
        var (valid, err) = RemoteDesktopProtocol.ValidateRequest(req);
        if (!valid)
        {
            RecordAudit("RequestRejected", req.SessionId, req.OperatorId, RemoteDesktopAccessMode.None, err ?? "Invalid request");
            return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.None, null, err ?? "Invalid request.");
        }

        if (string.IsNullOrWhiteSpace(req.OperatorId))
        {
            const string reason = "Authenticated operator identity is required for Remote Desktop.";
            RecordAudit("RequestRejected", req.SessionId, req.OperatorId, RemoteDesktopAccessMode.None, reason);
            return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.None, null, reason);
        }

        if (!_interactiveDesktopAvailable)
        {
            const string reason = "Remote Desktop requires explicit local user approval on an interactive desktop and is disabled in Windows Service / non-interactive mode.";
            lock (_sync)
            {
                if (!req.IsEscalation) _state = RemoteDesktopSessionState.Denied;
                RecordAuditLocked("DeniedNonInteractive", req.SessionId, req.OperatorId, req.RequestedMode, reason);
            }
            return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.None, null, reason);
        }

        // Pre-validate escalation against existing active VIEW_ONLY grant before showing prompt.
        lock (_sync)
        {
            ExpireIfNeededLocked();

            if (req.IsEscalation)
            {
                if (_activeSessionId is null ||
                    !string.Equals(_activeSessionId, req.SessionId, StringComparison.OrdinalIgnoreCase))
                {
                    const string reason = "Cannot escalate: no matching active Remote Desktop session.";
                    RecordAuditLocked("EscalationRejected", req.SessionId, req.OperatorId, req.RequestedMode, reason);
                    return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.None, null, reason);
                }

                if (!string.Equals(_activeOperatorId, req.OperatorId, StringComparison.Ordinal))
                {
                    const string reason = "Cannot escalate: operator identity does not match the active session.";
                    RecordAuditLocked("EscalationRejected", req.SessionId, req.OperatorId, req.RequestedMode, reason);
                    return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.None, null, reason);
                }

                if (req.RequestedMode != RemoteDesktopAccessMode.ViewAndControl)
                {
                    const string reason = "Escalation must request VIEW_AND_CONTROL.";
                    RecordAuditLocked("EscalationRejected", req.SessionId, req.OperatorId, req.RequestedMode, reason);
                    return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.None, null, reason);
                }

                if (_activeMode == RemoteDesktopAccessMode.ViewAndControl)
                {
                    // Already granted VIEW_AND_CONTROL for this session.
                    return new RemoteDesktopRequestResult(true, RemoteDesktopAccessMode.ViewAndControl, _expiresAtUtc, null);
                }

                RecordAuditLocked("EscalationRequested", req.SessionId, req.OperatorId, req.RequestedMode,
                    $"Operator '{req.OperatorDisplayName}' requested escalation from VIEW_ONLY to VIEW_AND_CONTROL.");
            }
            else
            {
                _state = RemoteDesktopSessionState.PendingApproval;
                RecordAuditLocked("Requested", req.SessionId, req.OperatorId, req.RequestedMode,
                    $"Operator '{req.OperatorDisplayName}' requested {RemoteDesktopProtocol.FormatAccessMode(req.RequestedMode)}.");
            }
        }

        // Invoke blocking interactive local prompt outside the lock so revocation/disconnect can never deadlock.
        var displayName = string.IsNullOrWhiteSpace(req.OperatorDisplayName) ? req.OperatorId : req.OperatorDisplayName;
        var consent = _prompter.Prompt(displayName, req.OperatorId, req.RequestedMode, req.IsEscalation);
        var decision = consent.Decision;

        lock (_sync)
        {
            ExpireIfNeededLocked();

            if (req.IsEscalation)
            {
                // Verify the session wasn't stopped/revoked while the escalation dialog was open.
                if (_activeSessionId is null ||
                    !string.Equals(_activeSessionId, req.SessionId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(_activeOperatorId, req.OperatorId, StringComparison.Ordinal))
                {
                    const string reason = "Remote Desktop session ended while awaiting escalation approval.";
                    RecordAuditLocked("EscalationAborted", req.SessionId, req.OperatorId, RemoteDesktopAccessMode.None, reason);
                    return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.None, null, reason);
                }

                if (decision == RemoteDesktopConsentDecision.AllowViewAndControl)
                {
                    _activeMode = RemoteDesktopAccessMode.ViewAndControl;
                    _state = RemoteDesktopSessionState.ActiveViewAndControl;
                    _expiresAtUtc = _utcNow().Add(_sessionLifetime);
                    RecordAuditLocked("EscalationApproved", _activeSessionId, _activeOperatorId, _activeMode,
                        $"Local user approved escalation to VIEW_AND_CONTROL for '{displayName}'.");
                    return new RemoteDesktopRequestResult(true, _activeMode, _expiresAtUtc, null);
                }
                else
                {
                    // Remain safely in VIEW_ONLY!
                    const string reason = "Local user denied escalation to VIEW_AND_CONTROL. Session remains VIEW_ONLY.";
                    RecordAuditLocked("EscalationDenied", _activeSessionId, _activeOperatorId, RemoteDesktopAccessMode.ViewOnly, reason);
                    return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.ViewOnly, _expiresAtUtc, reason);
                }
            }
            else
            {
                if (decision == RemoteDesktopConsentDecision.Deny)
                {
                    ClearGrantLocked(RemoteDesktopSessionState.Denied);
                    const string reason = "Local user denied the Remote Desktop request.";
                    RecordAuditLocked("Denied", req.SessionId, req.OperatorId, RemoteDesktopAccessMode.None, reason);
                    return new RemoteDesktopRequestResult(false, RemoteDesktopAccessMode.None, null, reason);
                }

                // Least privilege: never grant VIEW_AND_CONTROL if Viewer only asked for VIEW_ONLY.
                var grantedMode = (decision == RemoteDesktopConsentDecision.AllowViewAndControl &&
                                   req.RequestedMode == RemoteDesktopAccessMode.ViewAndControl)
                    ? RemoteDesktopAccessMode.ViewAndControl
                    : RemoteDesktopAccessMode.ViewOnly;

                _activeSessionId = req.SessionId;
                _activeOperatorId = req.OperatorId;
                _activeOperatorDisplayName = displayName;
                _activeMode = grantedMode;
                _expiresAtUtc = _utcNow().Add(_sessionLifetime);
                _sharedWindowHandle = consent.SharedWindowHandle;
                _sharedWindowTitle = consent.SharedWindowTitle;
                _state = grantedMode == RemoteDesktopAccessMode.ViewAndControl
                    ? RemoteDesktopSessionState.ActiveViewAndControl
                    : RemoteDesktopSessionState.ActiveViewOnly;

                var scopeDesc = consent.SharedWindowHandle != IntPtr.Zero
                    ? $"Window '{consent.SharedWindowTitle}'"
                    : "Full Screen";
                RecordAuditLocked("Approved", _activeSessionId, _activeOperatorId, _activeMode,
                    $"Local user approved {RemoteDesktopProtocol.FormatAccessMode(_activeMode)} ({scopeDesc}) for '{displayName}'.");

                return new RemoteDesktopRequestResult(true, grantedMode, _expiresAtUtc, null);
            }
        }
    }

    /// <summary>Validates that streaming may continue for the given SessionId.</summary>
    public bool CanStreamFrames(string? sessionId, out string? reason)
    {
        lock (_sync)
        {
            if (ExpireIfNeededLocked())
            {
                reason = "Remote Desktop authorization has expired.";
                return false;
            }

            if (_activeMode == RemoteDesktopAccessMode.None || _activeSessionId is null)
            {
                reason = "No active Remote Desktop authorization.";
                return false;
            }

            if (!string.Equals(_activeSessionId, sessionId, StringComparison.OrdinalIgnoreCase))
            {
                reason = "SessionId does not match the active Remote Desktop session.";
                return false;
            }

            reason = null;
            return true;
        }
    }

    /// <summary>Validates a RemoteDesktopStart configuration message against the active grant.</summary>
    public bool ValidateStart(RemoteDesktopStartMessage start, out string? reason)
    {
        var (valid, err) = RemoteDesktopProtocol.ValidateStart(start);
        if (!valid)
        {
            reason = err;
            return false;
        }
        return CanStreamFrames(start.SessionId, out reason);
    }

    /// <summary>
    /// Host-authoritative gate for EVERY mouse and keyboard event.
    /// Rejects all input unless the session is active, non-expired, matches SessionId + OperatorId,
    /// and has explicit VIEW_AND_CONTROL permission.
    /// </summary>
    public bool ValidateInput(RemoteDesktopInputMessage input, string? authenticatedOperatorId, out string? reason)
    {
        var (valid, err) = RemoteDesktopProtocol.ValidateInput(input);
        if (!valid)
        {
            reason = err;
            RecordAudit("InputRejected", input.SessionId, authenticatedOperatorId, RemoteDesktopAccessMode.None, err ?? "Invalid input");
            return false;
        }

        lock (_sync)
        {
            if (ExpireIfNeededLocked())
            {
                reason = "Remote input rejected: authorization has expired.";
                RecordAuditLocked("InputRejectedExpired", input.SessionId, authenticatedOperatorId, RemoteDesktopAccessMode.None, reason);
                return false;
            }

            if (_activeMode == RemoteDesktopAccessMode.None || _activeSessionId is null)
            {
                reason = "Remote input rejected: no active Remote Desktop session.";
                RecordAuditLocked("InputRejectedInactive", input.SessionId, authenticatedOperatorId, RemoteDesktopAccessMode.None, reason);
                return false;
            }

            if (!string.Equals(_activeSessionId, input.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                reason = "Remote input rejected: invalid SessionId.";
                RecordAuditLocked("InputRejectedInvalidSession", input.SessionId, authenticatedOperatorId, _activeMode, reason);
                return false;
            }

            if (!string.IsNullOrWhiteSpace(authenticatedOperatorId) &&
                !string.Equals(_activeOperatorId, authenticatedOperatorId, StringComparison.Ordinal))
            {
                reason = "Remote input rejected: operator identity mismatch.";
                RecordAuditLocked("InputRejectedInvalidOperator", input.SessionId, authenticatedOperatorId, _activeMode, reason);
                return false;
            }

            if (_activeMode != RemoteDesktopAccessMode.ViewAndControl)
            {
                reason = "Remote input rejected: session is VIEW_ONLY.";
                RecordAuditLocked("InputRejectedViewOnly", input.SessionId, _activeOperatorId, _activeMode, reason);
                return false;
            }

            reason = null;
            return true;
        }
    }

    /// <summary>
    /// Host user downgrades an active VIEW_AND_CONTROL session back to VIEW_ONLY
    /// without terminating the visual share.
    /// </summary>
    public bool DowngradeToViewOnly(string reason)
    {
        lock (_sync)
        {
            if (_activeMode != RemoteDesktopAccessMode.ViewAndControl || _activeSessionId is null)
                return false;

            _activeMode = RemoteDesktopAccessMode.ViewOnly;
            _state = RemoteDesktopSessionState.ActiveViewOnly;
            RecordAuditLocked("DowngradedByHost", _activeSessionId, _activeOperatorId, _activeMode, reason);
            return true;
        }
    }

    /// <summary>Immediately revokes authorization (local Host Stop action).</summary>
    public string? RevokeByHost(string reason) => EndSession(reason, revokedByHost: true);

    /// <summary>Ends authorization immediately (Viewer disconnect, Host disconnect, or revocation).</summary>
    public string? EndSession(string reason, bool revokedByHost)
    {
        lock (_sync)
        {
            var prevSessionId = _activeSessionId;
            var prevOperatorId = _activeOperatorId;
            var prevMode = _activeMode;

            var nextState = revokedByHost
                ? RemoteDesktopSessionState.Revoked
                : RemoteDesktopSessionState.Disconnected;

            ClearGrantLocked(nextState);

            if (prevSessionId is not null || prevMode != RemoteDesktopAccessMode.None)
            {
                RecordAuditLocked(
                    revokedByHost ? "RevokedByHost" : "Disconnected",
                    prevSessionId,
                    prevOperatorId,
                    RemoteDesktopAccessMode.None,
                    reason);
            }

            return prevSessionId;
        }
    }

    private bool ExpireIfNeededLocked()
    {
        if (_activeMode != RemoteDesktopAccessMode.None &&
            _expiresAtUtc.HasValue &&
            _utcNow() >= _expiresAtUtc.Value)
        {
            var expiredId = _activeSessionId;
            var expiredOp = _activeOperatorId;
            ClearGrantLocked(RemoteDesktopSessionState.Disconnected);
            RecordAuditLocked("Expired", expiredId, expiredOp, RemoteDesktopAccessMode.None,
                "Remote Desktop authorization expired.");
            return true;
        }
        return false;
    }

    private void ClearGrantLocked(RemoteDesktopSessionState newState)
    {
        _activeSessionId = null;
        _activeOperatorId = null;
        _activeOperatorDisplayName = null;
        _activeMode = RemoteDesktopAccessMode.None;
        _expiresAtUtc = null;
        _sharedWindowHandle = IntPtr.Zero;
        _sharedWindowTitle = null;
        _state = newState;
    }

    private void RecordAudit(string eventType, string? sessionId, string? operatorId, RemoteDesktopAccessMode mode, string details)
    {
        lock (_sync)
            RecordAuditLocked(eventType, sessionId, operatorId, mode, details);
    }

    private void RecordAuditLocked(string eventType, string? sessionId, string? operatorId, RemoteDesktopAccessMode mode, string details)
    {
        var ev = new RemoteDesktopAuditEvent(_utcNow(), eventType, sessionId, operatorId, mode, details);
        _auditLog.Add(ev);
        if (_auditLog.Count > 500) _auditLog.RemoveAt(0);
        try { _auditSink?.Invoke(ev); } catch { }
    }
}
