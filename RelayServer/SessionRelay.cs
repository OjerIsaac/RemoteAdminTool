using System.Net.WebSockets;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.RelayServer;

/// <summary>
/// Bidirectional relay between an admin and a host during an active session.
/// Forwards frames between host and admin with thread-safe write locks.
/// This is a pure pass-through - no processing, just shuttling bytes.
/// </summary>
public sealed class SessionRelay
{
    private readonly ConnectedAdmin _admin;
    private readonly ConnectedHost _host;
    private readonly RemoteDesktopRelayRouter _remoteDesktopRouter;
    private readonly TunnelRelayRouter _tunnelRouter;
    private readonly WebWorkspaceRelayRouter _webWorkspaceRouter;
    private readonly ChildDesktopRelayRouter _childDesktopRouter;
    private readonly SemaphoreSlim _adminWriteLock = new(1, 1);
    private readonly SemaphoreSlim _hostWriteLock = new(1, 1);
    private int _stopped;

    public SessionRelay(ConnectedAdmin admin, ConnectedHost host)
    {
        _admin = admin;
        _host = host;
        _remoteDesktopRouter = new RemoteDesktopRelayRouter(admin.OperatorId, admin.OperatorDisplayName);
        _tunnelRouter = new TunnelRelayRouter(admin.OperatorId, admin.OperatorDisplayName);
        _webWorkspaceRouter = new WebWorkspaceRelayRouter(admin.OperatorId, admin.OperatorDisplayName);
        _childDesktopRouter = new ChildDesktopRelayRouter(admin.OperatorId, admin.OperatorDisplayName);
    }

    /// <summary>
    /// Forwards a frame received from the host to the admin.
    /// </summary>
    public async Task ForwardToAdminAsync(MessageType type, byte[] payload, CancellationToken ct)
    {
        if (Volatile.Read(ref _stopped) == 1) return;

        if (RemoteDesktopProtocol.IsRemoteDesktopMessage(type))
        {
            var (forward, checkedPayload, rejectReason) = _remoteDesktopRouter.ProcessHostToAdmin(type, payload);
            if (!forward)
            {
                Console.WriteLine($"[Relay][RemoteDesktop] Blocked Host->Admin {type}: {rejectReason}");
                return;
            }
            payload = checkedPayload;
        }
        else if (TunnelProtocol.IsTunnelMessage(type))
        {
            var (forward, checkedPayload, rejectReason) = _tunnelRouter.ProcessHostToAdmin(type, payload);
            if (!forward)
            {
                Console.WriteLine($"[Relay][Tunnel] Blocked Host->Admin {type}: {rejectReason}");
                return;
            }
            payload = checkedPayload;
        }
        else if (WebWorkspaceProtocol.IsWebWorkspaceMessage(type))
        {
            var (forward, checkedPayload, rejectReason) = _webWorkspaceRouter.ProcessHostToAdmin(type, payload);
            if (!forward)
            {
                Console.WriteLine($"[Relay][WebWorkspace] Blocked Host->Admin {type}: {rejectReason}");
                return;
            }
            payload = checkedPayload;
        }
        else if (ChildDesktopProtocol.IsChildDesktopMessage(type))
        {
            var (forward, checkedPayload, rejectReason) = _childDesktopRouter.ProcessHostToAdmin(type, payload);
            if (!forward)
            {
                Console.WriteLine($"[Relay][ChildDesktop] Blocked Host->Admin {type}: {rejectReason}");
                return;
            }
            payload = checkedPayload;
        }

        try
        {
            await _adminWriteLock.WaitAsync(ct);
            try
            {
                if (_admin.WebSocket.State == WebSocketState.Open)
                {
                    await MessageFraming.WriteFrameAsync(_admin.Stream, type, payload, ct);
                }
            }
            finally
            {
                _adminWriteLock.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[Relay] Host->Admin forward error: {ex.Message}");
        }
    }

    /// <summary>
    /// Called by the hub when the admin sends an input or command message that should
    /// be forwarded to the host (MouseMove, KeyEvent, ShellInput, StatsRequest, RemoteDesktop*, etc.).
    /// </summary>
    public async Task ForwardToHostAsync(MessageType type, byte[] payload, CancellationToken ct)
    {
        if (Volatile.Read(ref _stopped) == 1) return;

        if (RemoteDesktopProtocol.IsRemoteDesktopMessage(type))
        {
            var (forward, checkedPayload, rejectReason) = _remoteDesktopRouter.ProcessAdminToHost(type, payload);
            if (!forward)
            {
                Console.WriteLine($"[Relay][RemoteDesktop] Blocked Admin->Host {type}: {rejectReason}");
                return;
            }
            payload = checkedPayload;
        }
        else if (TunnelProtocol.IsTunnelMessage(type))
        {
            var (forward, checkedPayload, rejectReason) = _tunnelRouter.ProcessAdminToHost(type, payload);
            if (!forward)
            {
                Console.WriteLine($"[Relay][Tunnel] Blocked Admin->Host {type}: {rejectReason}");
                return;
            }
            payload = checkedPayload;
        }
        else if (WebWorkspaceProtocol.IsWebWorkspaceMessage(type))
        {
            var (forward, checkedPayload, rejectReason) = _webWorkspaceRouter.ProcessAdminToHost(type, payload);
            if (!forward)
            {
                Console.WriteLine($"[Relay][WebWorkspace] Blocked Admin->Host {type}: {rejectReason}");
                return;
            }
            payload = checkedPayload;
        }
        else if (ChildDesktopProtocol.IsChildDesktopMessage(type))
        {
            var (forward, checkedPayload, rejectReason) = _childDesktopRouter.ProcessAdminToHost(type, payload);
            if (!forward)
            {
                Console.WriteLine($"[Relay][ChildDesktop] Blocked Admin->Host {type}: {rejectReason}");
                return;
            }
            payload = checkedPayload;
        }

        try
        {
            await _hostWriteLock.WaitAsync(ct);
            try
            {
                if (_host.WebSocket.State == WebSocketState.Open)
                {
                    await MessageFraming.WriteFrameAsync(_host.Stream, type, payload, ct);
                }
            }
            finally
            {
                _hostWriteLock.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[Relay] Admin->Host forward error: {ex.Message}");
        }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;

        _host.ActiveSession = null;
        var rdStopPayload = _remoteDesktopRouter.EndSessionAndBuildStopPayload("Session disconnected.", revokedByHost: false);
        var tunnelStopPayload = _tunnelRouter.EndSessionAndBuildStopAllPayload("Session disconnected.");
        var webStopPayload = _webWorkspaceRouter.EndSessionAndBuildStopPayload("Session disconnected.");
        var childStopPayload = _childDesktopRouter.EndSessionAndBuildStopPayload("Session disconnected.");

        // Best effort notify host (and admin if Remote Desktop, Tunnels, Web Workspace, or Child Desktop were active)
        _ = Task.Run(async () =>
        {
            try
            {
                await _hostWriteLock.WaitAsync();
                try
                {
                    if (_host.WebSocket.State == WebSocketState.Open)
                    {
                        if (rdStopPayload is not null)
                        {
                            await MessageFraming.WriteFrameAsync(_host.Stream, MessageType.RemoteDesktopStop,
                                rdStopPayload, CancellationToken.None);
                        }
                        if (tunnelStopPayload is not null)
                        {
                            await MessageFraming.WriteFrameAsync(_host.Stream, MessageType.TunnelStop,
                                tunnelStopPayload, CancellationToken.None);
                        }
                        if (webStopPayload is not null)
                        {
                            await MessageFraming.WriteFrameAsync(_host.Stream, MessageType.WebWorkspaceStop,
                                webStopPayload, CancellationToken.None);
                        }
                        if (childStopPayload is not null)
                        {
                            await MessageFraming.WriteFrameAsync(_host.Stream, MessageType.ChildDesktopStop,
                                childStopPayload, CancellationToken.None);
                        }
                        await MessageFraming.WriteFrameAsync(_host.Stream, MessageType.DisconnectFromHost,
                            Array.Empty<byte>(), CancellationToken.None);
                    }
                }
                finally
                {
                    _hostWriteLock.Release();
                }
            }
            catch { /* best effort */ }

            if (rdStopPayload is not null || tunnelStopPayload is not null || webStopPayload is not null || childStopPayload is not null)
            {
                try
                {
                    await _adminWriteLock.WaitAsync();
                    try
                    {
                        if (_admin.WebSocket.State == WebSocketState.Open)
                        {
                            if (rdStopPayload is not null)
                            {
                                await MessageFraming.WriteFrameAsync(_admin.Stream, MessageType.RemoteDesktopStop,
                                    rdStopPayload, CancellationToken.None);
                            }
                            if (tunnelStopPayload is not null)
                            {
                                await MessageFraming.WriteFrameAsync(_admin.Stream, MessageType.TunnelStop,
                                    tunnelStopPayload, CancellationToken.None);
                            }
                            if (webStopPayload is not null)
                            {
                                await MessageFraming.WriteFrameAsync(_admin.Stream, MessageType.WebWorkspaceStop,
                                    webStopPayload, CancellationToken.None);
                            }
                            if (childStopPayload is not null)
                            {
                                await MessageFraming.WriteFrameAsync(_admin.Stream, MessageType.ChildDesktopStop,
                                    childStopPayload, CancellationToken.None);
                            }
                        }
                    }
                    finally
                    {
                        _adminWriteLock.Release();
                    }
                }
                catch { /* best effort */ }
            }
        });
    }
}
