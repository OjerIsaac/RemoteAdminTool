using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Viewer.Tunnels;

/// <summary>
/// Viewer-side loopback-only TCP listener manager for Consented Tunnels.
/// Binds strictly to 127.0.0.1:<LocalPort> (never exposed on LAN), preserves exact TCP byte ordering
/// via a per-connection FIFO Channel<byte[]> writer, flushes buffered data cleanly before close,
/// and surfaces Host connection errors and live byte/socket telemetry to the Viewer UI.
/// </summary>
public sealed class ViewerTunnelService : IDisposable
{
    private sealed class ActiveTunnelListener : IDisposable
    {
        public required Guid TunnelId { get; init; }
        public required int LocalPort { get; init; }
        public required TcpListener Listener { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public long TotalBytesTransferred;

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
        public TaskCompletionSource<(bool Success, string? Error)> AckTcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<byte[]> WriteChannel { get; } = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        private int _disposed;

        public void CompleteWrites() => WriteChannel.Writer.TryComplete();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            AckTcs.TrySetResult((false, "Connection closed."));
            WriteChannel.Writer.TryComplete();
            try { Cts.Cancel(); } catch { }
            try { Stream.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
            try { Cts.Dispose(); } catch { }
        }
    }

    private readonly ConcurrentDictionary<Guid, ActiveTunnelListener> _listeners = new();
    private readonly ConcurrentDictionary<Guid, ProxiedConnection> _connections = new();

    private Func<TunnelConnOpenMessage, Task>? _sendOpen;
    private Func<byte[], Task>? _sendData;
    private Func<TunnelConnCloseMessage, Task>? _sendClose;

    public event Action<Guid, string>? TunnelErrorOccurred;
    public event Action<Guid, int, long>? TunnelStatsUpdated;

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
            conn.AckTcs.TrySetResult((ack.Success, ack.Error));
            if (!ack.Success)
            {
                if (!string.IsNullOrWhiteSpace(ack.Error) && Guid.TryParse(ack.TunnelId, out var tid))
                    TunnelErrorOccurred?.Invoke(tid, ack.Error!);
                CloseConnection(cid);
            }
        }
    }

    /// <summary>
    /// Enqueues incoming TCP payload bytes synchronously in exact WebSocket arrival order (strict FIFO).
    /// </summary>
    public void HandleConnData(byte[] payload)
    {
        if (!TunnelDataCodec.TryUnpack(payload, out var tid, out var cid, out var data)) return;
        if (!_connections.TryGetValue(cid, out var conn) || conn.TunnelId != tid) return;

        var copy = data.ToArray();
        conn.WriteChannel.Writer.TryWrite(copy);

        if (_listeners.TryGetValue(tid, out var listener))
        {
            long total = Interlocked.Add(ref listener.TotalBytesTransferred, copy.Length);
            NotifyStats(tid, total);
        }
    }

    public void HandleConnClose(TunnelConnCloseMessage close)
    {
        if (Guid.TryParse(close.ConnectionId, out var cid) &&
            _connections.TryGetValue(cid, out var conn))
        {
            // Complete the FIFO write channel so all already-received bytes flush cleanly to the browser/RDP client before EOF!
            conn.CompleteWrites();
        }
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
                _ = Task.Run(() => HandleAcceptedClientAsync(entry, client, entry.Cts.Token));
            }
        }
        catch { /* listener stopped */ }
    }

    private async Task HandleAcceptedClientAsync(ActiveTunnelListener entry, TcpClient client, CancellationToken tunnelCt)
    {
        var tunnelId = entry.TunnelId;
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

        NotifyStats(tunnelId, Interlocked.Read(ref entry.TotalBytesTransferred));

        try
        {
            if (_sendOpen is null || _sendData is null) return;

            await _sendOpen(new TunnelConnOpenMessage(
                TunnelProtocol.ProtocolVersion,
                tunnelId.ToString("D"),
                connId.ToString("D"))).ConfigureAwait(false);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var reg = timeout.Token.Register(() => conn.AckTcs.TrySetResult((false, "Timed out waiting for Host target connection.")));
            var (ok, ackErr) = await conn.AckTcs.Task.ConfigureAwait(false);
            if (!ok)
            {
                if (!string.IsNullOrWhiteSpace(ackErr))
                    TunnelErrorOccurred?.Invoke(tunnelId, ackErr);
                return;
            }

            // Start the dedicated FIFO writer task now that the Host target socket is connected.
            var writeTask = Task.Run(() => WriteLocalSocketLoopAsync(conn), connCts.Token);

            var buffer = new byte[16 * 1024];
            while (!conn.Cts.Token.IsCancellationRequested)
            {
                int read = await conn.Stream.ReadAsync(buffer, conn.Cts.Token).ConfigureAwait(false);
                if (read <= 0) break;

                var packed = TunnelDataCodec.Pack(tunnelId, connId, buffer.AsSpan(0, read));
                await _sendData(packed).ConfigureAwait(false);

                long total = Interlocked.Add(ref entry.TotalBytesTransferred, read);
                NotifyStats(tunnelId, total);
            }

            // Wait briefly for any remaining Host -> Local response bytes to finish flushing.
            try { await writeTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        catch { /* closed or cancelled */ }
        finally
        {
            CloseConnection(connId);
            NotifyStats(tunnelId, Interlocked.Read(ref entry.TotalBytesTransferred));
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

    private async Task WriteLocalSocketLoopAsync(ProxiedConnection conn)
    {
        try
        {
            await foreach (var chunk in conn.WriteChannel.Reader.ReadAllAsync(conn.Cts.Token).ConfigureAwait(false))
            {
                await conn.Stream.WriteAsync(chunk, conn.Cts.Token).ConfigureAwait(false);
            }
            // All Host->Local bytes flushed cleanly! Half-close send side so browser/RDP sees clean EOF.
            try { conn.Client.Client.Shutdown(SocketShutdown.Send); } catch { }
        }
        catch
        {
            CloseConnection(conn.ConnectionId);
        }
    }

    private void NotifyStats(Guid tunnelId, long totalBytes)
    {
        int activeCount = _connections.Values.Count(c => c.TunnelId == tunnelId);
        TunnelStatsUpdated?.Invoke(tunnelId, activeCount, totalBytes);
    }

    private void CloseConnection(Guid connectionId)
    {
        if (_connections.TryRemove(connectionId, out var conn))
            conn.Dispose();
    }

    public void Dispose() => StopAll();
}
