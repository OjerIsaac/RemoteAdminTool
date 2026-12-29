using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Viewer.Tunnels;

/// <summary>
/// Viewer-side loopback-only TCP listener manager for Consented Tunnels.
/// Binds strictly to 127.0.0.1:<LocalPort> (never exposed on LAN), accepts connections from the
/// Admin's own web browser or Microsoft Remote Desktop (mstsc.exe), and multiplexes raw TCP bytes
/// over the authenticated Relay session.
/// </summary>
public sealed class ViewerTunnelService : IDisposable
{
    private sealed class ActiveTunnelListener : IDisposable
    {
        public required Guid TunnelId { get; init; }
        public required int LocalPort { get; init; }
        public required TcpListener Listener { get; init; }
        public required CancellationTokenSource Cts { get; init; }

        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            try { Listener.Stop(); } catch { }
            try { Cts.Dispose(); } catch { }
        }
    }

    private sealed class ProxiedConnection : IDisposable
    {
        public required Guid TunnelId { get; init; }
        public required Guid ConnectionId { get; init; }
        public required TcpClient Client { get; init; }
        public required NetworkStream Stream { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public TaskCompletionSource<bool> AckTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim WriteLock { get; } = new(1, 1);

        public void Dispose()
        {
            AckTcs.TrySetResult(false);
            try { Cts.Cancel(); } catch { }
            try { Stream.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
            try { Cts.Dispose(); } catch { }
            try { WriteLock.Dispose(); } catch { }
        }
    }

    private readonly ConcurrentDictionary<Guid, ActiveTunnelListener> _listeners = new();
    private readonly ConcurrentDictionary<Guid, ProxiedConnection> _connections = new();

    private Func<TunnelConnOpenMessage, Task>? _sendOpen;
    private Func<byte[], Task>? _sendData;
    private Func<TunnelConnCloseMessage, Task>? _sendClose;

    public void ConfigureTransport(
        Func<TunnelConnOpenMessage, Task> sendOpen,
        Func<byte[], Task> sendData,
        Func<TunnelConnCloseMessage, Task> sendClose)
    {
        _sendOpen = sendOpen;
        _sendData = sendData;
        _sendClose = sendClose;
    }

    public bool StartLocalListener(Guid tunnelId, int localPort, out string? error)
    {
        error = null;
        StopTunnel(tunnelId);

        try
        {
            var listener = new TcpListener(IPAddress.Loopback, localPort);
            listener.Start();

            var cts = new CancellationTokenSource();
            var entry = new ActiveTunnelListener
            {
                TunnelId = tunnelId,
                LocalPort = localPort,
                Listener = listener,
                Cts = cts
            };

            if (!_listeners.TryAdd(tunnelId, entry))
            {
                entry.Dispose();
                error = "Tunnel listener is already running.";
                return false;
            }

            _ = Task.Run(() => AcceptLoopAsync(entry), cts.Token);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not bind local port 127.0.0.1:{localPort}: {ex.Message}";
            return false;
        }
    }

    public void HandleConnAck(TunnelConnAckMessage ack)
    {
        if (!Guid.TryParse(ack.ConnectionId, out var cid)) return;
        if (_connections.TryGetValue(cid, out var conn))
        {
            conn.AckTcs.TrySetResult(ack.Success);
            if (!ack.Success)
                CloseConnection(cid);
        }
    }

    public void HandleConnData(byte[] payload)
    {
        if (!TunnelDataCodec.TryUnpack(payload, out var tid, out var cid, out var data)) return;
        if (!_connections.TryGetValue(cid, out var conn) || conn.TunnelId != tid) return;

        var copy = data.ToArray();
        _ = Task.Run(async () =>
        {
            try
            {
                await conn.WriteLock.WaitAsync(conn.Cts.Token).ConfigureAwait(false);
                try
                {
                    await conn.Stream.WriteAsync(copy, conn.Cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    conn.WriteLock.Release();
                }
            }
            catch
            {
                CloseConnection(cid);
            }
        });
    }

    public void HandleConnClose(TunnelConnCloseMessage close)
    {
        if (Guid.TryParse(close.ConnectionId, out var cid))
            CloseConnection(cid);
    }

    public void StopTunnel(Guid tunnelId)
    {
        if (_listeners.TryRemove(tunnelId, out var entry))
            entry.Dispose();

        foreach (var kv in _connections.ToArray())
        {
            if (kv.Value.TunnelId == tunnelId && _connections.TryRemove(kv.Key, out var conn))
                conn.Dispose();
        }
    }

    public void StopAll()
    {
        foreach (var kv in _listeners.ToArray())
        {
            if (_listeners.TryRemove(kv.Key, out var entry))
                entry.Dispose();
        }
        foreach (var kv in _connections.ToArray())
        {
            if (_connections.TryRemove(kv.Key, out var conn))
                conn.Dispose();
        }
    }

    private async Task AcceptLoopAsync(ActiveTunnelListener entry)
    {
        try
        {
            while (!entry.Cts.Token.IsCancellationRequested)
            {
                var client = await entry.Listener.AcceptTcpClientAsync(entry.Cts.Token).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleAcceptedClientAsync(entry.TunnelId, client, entry.Cts.Token));
            }
        }
        catch { /* listener stopped */ }
    }

    private async Task HandleAcceptedClientAsync(Guid tunnelId, TcpClient client, CancellationToken tunnelCt)
    {
        var connId = Guid.NewGuid();
        var connCts = CancellationTokenSource.CreateLinkedTokenSource(tunnelCt);
        var conn = new ProxiedConnection
        {
            TunnelId = tunnelId,
            ConnectionId = connId,
            Client = client,
            Stream = client.GetStream(),
            Cts = connCts
        };

        if (!_connections.TryAdd(connId, conn))
        {
            conn.Dispose();
            return;
        }

        try
        {
            if (_sendOpen is null || _sendData is null) return;

            await _sendOpen(new TunnelConnOpenMessage(
                TunnelProtocol.ProtocolVersion,
                tunnelId.ToString("D"),
                connId.ToString("D"))).ConfigureAwait(false);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var reg = timeout.Token.Register(() => conn.AckTcs.TrySetResult(false));
            bool ok = await conn.AckTcs.Task.ConfigureAwait(false);
            if (!ok) return;

            var buffer = new byte[16 * 1024];
            while (!conn.Cts.Token.IsCancellationRequested)
            {
                int read = await conn.Stream.ReadAsync(buffer, conn.Cts.Token).ConfigureAwait(false);
                if (read <= 0) break;

                var packed = TunnelDataCodec.Pack(tunnelId, connId, buffer.AsSpan(0, read));
                await _sendData(packed).ConfigureAwait(false);
            }
        }
        catch { /* closed or cancelled */ }
        finally
        {
            CloseConnection(connId);
            try
            {
                if (_sendClose is not null)
                {
                    await _sendClose(new TunnelConnCloseMessage(
                        TunnelProtocol.ProtocolVersion,
                        tunnelId.ToString("D"),
                        connId.ToString("D"),
                        "Local client closed connection.")).ConfigureAwait(false);
                }
            }
            catch { }
        }
    }

    private void CloseConnection(Guid connectionId)
    {
        if (_connections.TryRemove(connectionId, out var conn))
            conn.Dispose();
    }

    public void Dispose() => StopAll();
}
