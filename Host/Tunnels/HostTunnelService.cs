using System.Collections.Concurrent;
using System.Net.Sockets;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.Tunnels;

/// <summary>
/// Host-side TCP port-forwarding engine for Consented Tunnels (local web portals, LAN admin pages,
/// and Multi-Session RDP / Hyper-V VM desktops). Every tunnel requires explicit local approval,
/// is strictly scoped to the active session, and terminates immediately on local revocation.
/// </summary>
public sealed class HostTunnelService : IDisposable
{
    private sealed record ApprovedTunnel(Guid TunnelId, string TargetHost, int TargetPort, string OperatorId);

    private sealed class ActiveSocket : IDisposable
    {
        public required Guid TunnelId { get; init; }
        public required Guid ConnectionId { get; init; }
        public required TcpClient Client { get; init; }
        public required NetworkStream Stream { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);

        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            try { Stream.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
            try { Cts.Dispose(); } catch { }
            try { WriteLock.Dispose(); } catch { }
        }
    }

    private readonly ConcurrentDictionary<Guid, ApprovedTunnel> _tunnels = new();
    private readonly ConcurrentDictionary<Guid, ActiveSocket> _sockets = new();

    public int ActiveTunnelCount => _tunnels.Count;

    public bool RegisterApprovedTunnel(Guid tunnelId, string targetHost, int targetPort, string operatorId)
    {
        _tunnels[tunnelId] = new ApprovedTunnel(tunnelId, targetHost, targetPort, operatorId);
        return true;
    }

    public bool IsTunnelApproved(Guid tunnelId) => _tunnels.ContainsKey(tunnelId);

    public async Task OpenConnectionAsync(
        Guid tunnelId,
        Guid connectionId,
        Func<TunnelConnAckMessage, CancellationToken, Task> sendAckAsync,
        Func<byte[], CancellationToken, Task> sendDataAsync,
        Func<TunnelConnCloseMessage, CancellationToken, Task> sendCloseAsync,
        CancellationToken sessionCt)
    {
        if (!_tunnels.TryGetValue(tunnelId, out var tunnel))
        {
            await sendAckAsync(new TunnelConnAckMessage(
                TunnelProtocol.ProtocolVersion, tunnelId.ToString("D"), connectionId.ToString("D"),
                false, "Tunnel is not approved or has been revoked."), sessionCt);
            return;
        }

        int currentForTunnel = _sockets.Values.Count(s => s.TunnelId == tunnelId);
        if (currentForTunnel >= TunnelProtocol.MaxConnectionsPerTunnel)
        {
            await sendAckAsync(new TunnelConnAckMessage(
                TunnelProtocol.ProtocolVersion, tunnelId.ToString("D"), connectionId.ToString("D"),
                false, $"Maximum concurrent connections ({TunnelProtocol.MaxConnectionsPerTunnel}) reached for this tunnel."), sessionCt);
            return;
        }

        var client = new TcpClient { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(tunnel.TargetHost, tunnel.TargetPort, connectCts.Token).ConfigureAwait(false);

            var connCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
            var socket = new ActiveSocket
            {
                TunnelId = tunnelId,
                ConnectionId = connectionId,
                Client = client,
                Stream = client.GetStream(),
                Cts = connCts
            };

            if (!_sockets.TryAdd(connectionId, socket))
            {
                socket.Dispose();
                await sendAckAsync(new TunnelConnAckMessage(
                    TunnelProtocol.ProtocolVersion, tunnelId.ToString("D"), connectionId.ToString("D"),
                    false, "Duplicate tunnel connection ID."), sessionCt);
                return;
            }

            await sendAckAsync(new TunnelConnAckMessage(
                TunnelProtocol.ProtocolVersion, tunnelId.ToString("D"), connectionId.ToString("D"),
                true, null), sessionCt);

            _ = Task.Run(() => ReadSocketLoopAsync(socket, sendDataAsync, sendCloseAsync), connCts.Token);
        }
        catch (Exception ex)
        {
            try { client.Dispose(); } catch { }
            await sendAckAsync(new TunnelConnAckMessage(
                TunnelProtocol.ProtocolVersion, tunnelId.ToString("D"), connectionId.ToString("D"),
                false, $"Connect to {tunnel.TargetHost}:{tunnel.TargetPort} failed: {ex.Message}"), sessionCt);
        }
    }

    public async Task WriteDataAsync(Guid tunnelId, Guid connectionId, byte[] data, CancellationToken ct)
    {
        if (!_tunnels.ContainsKey(tunnelId)) return;
        if (!_sockets.TryGetValue(connectionId, out var socket) || socket.TunnelId != tunnelId) return;

        try
        {
            await socket.WriteLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await socket.Stream.WriteAsync(data, ct).ConfigureAwait(false);
            }
            finally
            {
                socket.WriteLock.Release();
            }
        }
        catch
        {
            CloseConnection(connectionId);
        }
    }

    public void CloseConnection(Guid connectionId)
    {
        if (_sockets.TryRemove(connectionId, out var socket))
            socket.Dispose();
    }

    public void StopTunnel(Guid tunnelId)
    {
        _tunnels.TryRemove(tunnelId, out _);
        foreach (var kv in _sockets.ToArray())
        {
            if (kv.Value.TunnelId == tunnelId && _sockets.TryRemove(kv.Key, out var sock))
                sock.Dispose();
        }
    }

    public void StopAllTunnels()
    {
        _tunnels.Clear();
        foreach (var kv in _sockets.ToArray())
        {
            if (_sockets.TryRemove(kv.Key, out var sock))
                sock.Dispose();
        }
    }

    private async Task ReadSocketLoopAsync(
        ActiveSocket socket,
        Func<byte[], CancellationToken, Task> sendDataAsync,
        Func<TunnelConnCloseMessage, CancellationToken, Task> sendCloseAsync)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (!socket.Cts.Token.IsCancellationRequested)
            {
                int read = await socket.Stream.ReadAsync(buffer, socket.Cts.Token).ConfigureAwait(false);
                if (read <= 0) break;

                var packed = TunnelDataCodec.Pack(socket.TunnelId, socket.ConnectionId, buffer.AsSpan(0, read));
                await sendDataAsync(packed, socket.Cts.Token).ConfigureAwait(false);
            }
        }
        catch { /* closed or cancelled */ }
        finally
        {
            if (_sockets.TryRemove(socket.ConnectionId, out var removed))
                removed.Dispose();

            try
            {
                await sendCloseAsync(new TunnelConnCloseMessage(
                    TunnelProtocol.ProtocolVersion,
                    socket.TunnelId.ToString("D"),
                    socket.ConnectionId.ToString("D"),
                    "Remote target closed connection."), CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }
    }

    public void Dispose() => StopAllTunnels();
}
