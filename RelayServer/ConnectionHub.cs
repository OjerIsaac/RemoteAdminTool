using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.RelayServer;

/// <summary>
/// Multi-tenant central hub.
/// 
/// Tenant isolation:
///   - Each ConnectedHost is stored under its tenant's LicenseKey.
///   - Sub-admins only see hosts in their own tenant.
///   - The super admin (matching SuperAdminToken) sees ALL tenants and ALL hosts.
///   - Super admin can create/suspend/resume tenants and get the full tenant list.
/// 
/// Sessions are per-tenant - an admin can only start a session with a host in their tenant.
/// </summary>
public sealed class ConnectionHub
{
    private readonly string _superAdminToken;
    private readonly TenantStore _tenantStore;
    private readonly IDbContextFactory<RelayDbContext> _dbFactory;

    // tenant-scoped host registry: tenantId -> (machineId -> ConnectedHost)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConnectedHost>> _tenantHosts = new();

    // tenant-scoped admin registry: tenantId -> ConnectedAdmin
    // super admin is stored under the special key "*"
    private const string SuperAdminKey = "*";
    private readonly ConcurrentDictionary<string, ConnectedAdmin> _admins = new();

    // active sessions per tenant: tenantId -> SessionRelay
    private readonly ConcurrentDictionary<string, SessionRelay> _activeSessions = new();

    private readonly object _notifyLock = new();

    public ConnectionHub(string superAdminToken, TenantStore tenantStore,
        IDbContextFactory<RelayDbContext> dbFactory)
    {
        _superAdminToken = superAdminToken;
        _tenantStore = tenantStore;
        _dbFactory = dbFactory;
    }

    /// <summary>
    /// Entry point for every new WebSocket connection. Reads the first frame to determine role.
    /// </summary>
    public async Task HandleConnectionAsync(WebSocket ws, string ip, ConnectionRateLimiter rateLimiter, CancellationToken ct)
    {
        using var stream = new WebSocketStreamAdapter(ws);

        var (type, payload) = await MessageFraming.ReadFrameAsync(stream, ct);

        switch (type)
        {
            case MessageType.HostRegister:
                await HandleHostConnectionAsync(ws, stream, payload, ip, rateLimiter, ct);
                break;

            case MessageType.AdminAuth:
                await HandleAdminConnectionAsync(ws, stream, payload, ip, rateLimiter, ct);
                break;

            default:
                await ws.CloseAsync(WebSocketCloseStatus.InvalidPayloadData,
                    "Expected HostRegister or AdminAuth as first message", ct);
                break;
        }
    }

    // -------------------------------------------------------------------------
    // HOST SIDE
    // -------------------------------------------------------------------------

    private async Task HandleHostConnectionAsync(WebSocket ws, WebSocketStreamAdapter stream,
        byte[] payload, string ip, ConnectionRateLimiter rateLimiter, CancellationToken ct)
    {
        var register = JsonSerializer.Deserialize<HostRegisterMessage>(payload);

        // 1. Validate license key -> tenant
        // Note: Hosts of suspended tenants are still allowed to connect so the Super Admin retains
        // full visibility and control over all deployed hosts even when a sub-admin is suspended.
        var tenant = await _tenantStore.GetByLicenseKeyAsync(register.LicenseKey);
        if (tenant is null)
        {
            rateLimiter.RecordFailure(ip);
            var reject = new HostRegisterAckMessage(false, "Unknown license key");
            await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
                JsonSerializer.SerializeToUtf8Bytes(reject), ct);
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Auth failed", ct);
            return;
        }

        // 2. Validate host auth token (constant-time comparison against timing attacks)
        if (!FixedEquals(register.AuthToken, GetHostTokenForTenant(tenant)))
        {
            rateLimiter.RecordFailure(ip);
            var reject = new HostRegisterAckMessage(false, "Invalid host auth token");
            await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
                JsonSerializer.SerializeToUtf8Bytes(reject), ct);
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Auth failed", ct);
            return;
        }

        rateLimiter.RecordSuccess(ip);

        // 3. Seat limit + MachineId tracking
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var knownHost = await db.RegisteredHosts
            .FirstOrDefaultAsync(h => h.TenantId == tenant.TenantId
                                   && h.MachineId == register.MachineId, ct);

        bool hiddenFromSubAdmin = false;

        if (knownHost is null)
        {
            // New machine - check seat limit before allowing it
            if (tenant.MaxHosts > 0)
            {
                var currentCount = await db.RegisteredHosts
                    .CountAsync(h => h.TenantId == tenant.TenantId && h.IsAllowed, ct);

                if (currentCount >= tenant.MaxHosts)
                {
                    var reject = new HostRegisterAckMessage(false,
                        $"Seat limit reached ({tenant.MaxHosts} hosts). Contact your admin.");
                    await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
                        JsonSerializer.SerializeToUtf8Bytes(reject), ct);
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Seat limit reached", ct);
                    return;
                }
            }

            // Register new machine in DB
            db.RegisteredHosts.Add(new RegisteredHost
            {
                TenantId           = tenant.TenantId,
                MachineId          = register.MachineId,
                MachineName        = register.MachineName,
                OsVersion          = register.OsVersion,
                FirstSeenAt        = DateTime.UtcNow,
                LastSeenAt         = DateTime.UtcNow,
                IsAllowed          = true,
                HiddenFromSubAdmin = false
            });
            await db.SaveChangesAsync(ct);
            Console.WriteLine($"[Hub] New machine registered: {register.MachineName} ({register.MachineId}) | Tenant: {tenant.DisplayName}");
        }
        else
        {
            // Known machine - check if it's been banned
            if (!knownHost.IsAllowed)
            {
                var reject = new HostRegisterAckMessage(false, "This machine has been blocked by the admin.");
                await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
                    JsonSerializer.SerializeToUtf8Bytes(reject), ct);
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Machine blocked", ct);
                return;
            }

            hiddenFromSubAdmin = knownHost.HiddenFromSubAdmin;

            // Update last seen & OS version
            knownHost.LastSeenAt  = DateTime.UtcNow;
            knownHost.MachineName = register.MachineName; // name may change if user renamed PC
            if (!string.IsNullOrWhiteSpace(register.OsVersion))
                knownHost.OsVersion = register.OsVersion;
            await db.SaveChangesAsync(ct);
        }

        var host = new ConnectedHost
        {
            MachineId = register.MachineId,
            MachineName = register.MachineName,
            OsVersion = register.OsVersion,
            TenantId = tenant.TenantId,
            HiddenFromSubAdmin = hiddenFromSubAdmin,
            WebSocket = ws,
            Stream = stream,
            ConnectedAt = DateTime.UtcNow
        };

        var tenantHosts = _tenantHosts.GetOrAdd(tenant.TenantId, _ => new ConcurrentDictionary<string, ConnectedHost>());
        tenantHosts[register.MachineId] = host;

        Console.WriteLine($"[Hub] Host connected: {register.MachineName} ({register.MachineId}) | Tenant: {tenant.DisplayName}");

        // Ack
        var ack = new HostRegisterAckMessage(true, null);
        await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
            JsonSerializer.SerializeToUtf8Bytes(ack), ct);

        await NotifyAdminHostOnlineAsync(host, tenant, ct);

        try
        {
            await HostReadLoopAsync(host, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[Hub] Host read loop error for {register.MachineName}: {ex.Message}");
        }
        finally
        {
            tenantHosts.TryRemove(register.MachineId, out _);
            Console.WriteLine($"[Hub] Host disconnected: {register.MachineName} ({register.MachineId})");

            // If an active session was attached to this host, stop it
            if (host.ActiveSession != null)
            {
                var s = host.ActiveSession;
                host.ActiveSession = null;
                s.Stop();
            }

            await NotifyAdminHostOfflineAsync(host, tenant, ct);
        }
    }

    /// <summary>
    /// Returns the auth token expected from Host.exe for this specific tenant.
    /// After Fix #1: each tenant has their own HostToken stored in the DB.
    /// Falls back to the global env var if tenant.HostToken is empty (pre-migration tenants).
    /// </summary>
    private string GetHostTokenForTenant(Tenant tenant)
    {
        if (!string.IsNullOrEmpty(tenant.HostToken))
            return tenant.HostToken;

        // Fallback: pre-v3 tenants without a HostToken use the global token
        return Environment.GetEnvironmentVariable("Auth__HostToken")
            ?? throw new InvalidOperationException("Auth__HostToken not configured and tenant has no HostToken");
    }

    private async Task HostReadLoopAsync(ConnectedHost host, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && host.WebSocket.State == WebSocketState.Open)
        {
            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            MessageType type;
            byte[] payload;
            try
            {
                (type, payload) = await MessageFraming.ReadFrameAsync(host.Stream, readTimeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Console.WriteLine($"[Hub] Host heartbeat timeout (30s): {host.MachineName} ({host.MachineId})");
                return;
            }

            host.LastHeartbeat = DateTime.UtcNow;

            switch (type)
            {
                case MessageType.Heartbeat:
                    break;

                case MessageType.Disconnect:
                    return;

                default:
                    var session = host.ActiveSession;
                    if (session != null)
                    {
                        await session.ForwardToAdminAsync(type, payload, ct);
                    }
                    break;
            }
        }
    }

    // -------------------------------------------------------------------------
    // ADMIN SIDE
    // -------------------------------------------------------------------------

    private async Task HandleAdminConnectionAsync(WebSocket ws, WebSocketStreamAdapter stream,
        byte[] payload, string ip, ConnectionRateLimiter rateLimiter, CancellationToken ct)
    {
        var auth = JsonSerializer.Deserialize<AdminAuthMessage>(payload);

        // Determine if this is the super admin or a sub-admin (constant-time comparison)
        bool isSuperAdmin = FixedEquals(auth.AuthToken, _superAdminToken);
        Tenant? tenant = null;

        if (!isSuperAdmin)
        {
            tenant = await _tenantStore.GetByAdminTokenAsync(auth.AuthToken);
            if (tenant is null || !tenant.IsActive)
            {
                rateLimiter.RecordFailure(ip);
                var reject = new AdminAuthAckMessage(false,
                    tenant is null ? "Invalid admin token" : "Tenant is suspended", false);
                await MessageFraming.WriteFrameAsync(stream, MessageType.AdminAuthAck,
                    JsonSerializer.SerializeToUtf8Bytes(reject), ct);
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Auth failed", ct);
                return;
            }
        }

        rateLimiter.RecordSuccess(ip);

        var tenantKey = isSuperAdmin ? SuperAdminKey : tenant!.TenantId;

        var admin = new ConnectedAdmin
        {
            WebSocket = ws,
            Stream = stream,
            TenantId = tenantKey,
            IsSuperAdmin = isSuperAdmin,
            OperatorId = isSuperAdmin ? "superadmin" : $"tenant:{tenant!.TenantId}",
            OperatorDisplayName = isSuperAdmin ? "Super Admin" : tenant!.DisplayName
        };

        _admins[tenantKey] = admin;

        Console.WriteLine($"[Hub] Admin connected: {(isSuperAdmin ? "SUPER ADMIN" : tenant!.DisplayName)}");

        // Ack
        var ack = new AdminAuthAckMessage(true, null, isSuperAdmin);
        await MessageFraming.WriteFrameAsync(stream, MessageType.AdminAuthAck,
            JsonSerializer.SerializeToUtf8Bytes(ack), ct);

        // Send initial host list (scoped)
        await SendHostListAsync(admin, ct);

        try
        {
            await AdminCommandLoopAsync(admin, ct);
        }
        finally
        {
            _admins.TryRemove(tenantKey, out _);

            if (_activeSessions.TryRemove(tenantKey, out var session))
                session.Stop();

            Console.WriteLine($"[Hub] Admin disconnected: {(isSuperAdmin ? "SUPER ADMIN" : tenant?.DisplayName)}");
        }
    }

    private async Task AdminCommandLoopAsync(ConnectedAdmin admin, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && admin.WebSocket.State == WebSocketState.Open)
        {
            var (type, payload) = await MessageFraming.ReadFrameAsync(admin.Stream, ct);

            switch (type)
            {
                case MessageType.RequestHostList:
                    await SendHostListAsync(admin, ct);
                    break;

                case MessageType.ConnectToHost:
                    var connect = JsonSerializer.Deserialize<ConnectToHostMessage>(payload);
                    await StartSessionAsync(admin, connect.MachineId, ct);
                    break;

                case MessageType.DisconnectFromHost:
                    if (_activeSessions.TryRemove(admin.TenantId, out var session))
                    {
                        session.Stop();
                        Console.WriteLine("[Hub] Admin ended session");
                    }
                    break;

                case MessageType.Heartbeat:
                    break;

                case MessageType.Disconnect:
                    return;

                // ---- Super admin commands ----
                case MessageType.TenantList when admin.IsSuperAdmin:
                    await SendTenantListAsync(admin, ct);
                    break;

                case MessageType.CreateTenant when admin.IsSuperAdmin:
                    var create = JsonSerializer.Deserialize<CreateTenantMessage>(payload);
                    await HandleCreateTenantAsync(admin, create, ct);
                    break;

                case MessageType.SuspendTenant when admin.IsSuperAdmin:
                    var suspend = JsonSerializer.Deserialize<SuspendTenantMessage>(payload);
                    await _tenantStore.SetActiveAsync(suspend.TenantId, false);
                    await DisconnectTenantAdminAsync(suspend.TenantId, ct);
                    await SendTenantListAsync(admin, ct);
                    Console.WriteLine($"[Hub] Tenant suspended and kicked: {suspend.TenantId}");
                    break;

                case MessageType.ResumeTenant when admin.IsSuperAdmin:
                    var resume = JsonSerializer.Deserialize<ResumeTenantMessage>(payload);
                    await _tenantStore.SetActiveAsync(resume.TenantId, true);
                    await SendTenantListAsync(admin, ct);
                    Console.WriteLine($"[Hub] Tenant resumed: {resume.TenantId}");
                    break;

                case MessageType.RotateAdminToken when admin.IsSuperAdmin:
                    var rotate = JsonSerializer.Deserialize<RotateAdminTokenMessage>(payload);
                    await _tenantStore.RotateAdminTokenAsync(rotate.TenantId);
                    await DisconnectTenantAdminAsync(rotate.TenantId, ct);
                    await SendTenantListAsync(admin, ct);
                    break;

                case MessageType.UpdateTenantMaxHosts when admin.IsSuperAdmin:
                    var updateLimit = JsonSerializer.Deserialize<UpdateTenantMaxHostsMessage>(payload);
                    await _tenantStore.UpdateMaxHostsAsync(updateLimit.TenantId, updateLimit.MaxHosts);
                    await SendTenantListAsync(admin, ct);
                    break;

                case MessageType.SetHostVisibility when admin.IsSuperAdmin:
                    var vis = JsonSerializer.Deserialize<SetHostVisibilityMessage>(payload);
                    await HandleSetHostVisibilityAsync(admin, vis, ct);
                    break;

                default:
                    // Forward input events to host during active session
                    if (_activeSessions.TryGetValue(admin.TenantId, out var activeSession))
                        await activeSession.ForwardToHostAsync(type, payload, ct);
                    break;
            }
        }
    }

    // -------------------------------------------------------------------------
    // SESSIONS
    // -------------------------------------------------------------------------

    private async Task DisconnectTenantAdminAsync(string tenantId, CancellationToken ct)
    {
        if (_activeSessions.TryRemove(tenantId, out var activeSession))
        {
            activeSession.Stop();
        }

        if (_admins.TryRemove(tenantId, out var tenantAdmin))
        {
            try
            {
                if (tenantAdmin.WebSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await tenantAdmin.WebSocket.CloseAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        "Tenant is suspended",
                        ct);
                }
            }
            catch
            {
                // Best effort socket close
            }
        }
    }

    private async Task StartSessionAsync(ConnectedAdmin admin, string machineId, CancellationToken ct)
    {
        if (!admin.IsSuperAdmin)
        {
            var allTenants = await _tenantStore.GetAllAsync();
            var tenant = allTenants.FirstOrDefault(t => t.TenantId == admin.TenantId);
            if (tenant is null || !tenant.IsActive)
            {
                await DisconnectTenantAdminAsync(admin.TenantId, ct);
                return;
            }
        }

        // Determine which tenant's host pool to look in
        ConcurrentDictionary<string, ConnectedHost>? hosts = null;

        if (admin.IsSuperAdmin)
        {
            // Super admin can connect to any host - search all tenants
            foreach (var (_, pool) in _tenantHosts)
            {
                if (pool.ContainsKey(machineId)) { hosts = pool; break; }
            }
        }
        else
        {
            _tenantHosts.TryGetValue(admin.TenantId, out hosts);
        }

        if (hosts is null || !hosts.TryGetValue(machineId, out var host) ||
            (!admin.IsSuperAdmin && host.HiddenFromSubAdmin))
        {
            Console.WriteLine($"[Hub] Session request for unknown/hidden host: {machineId}");
            var offlineMsg = new HostOfflineMessage(machineId, machineId);
            await MessageFraming.WriteFrameAsync(admin.Stream, MessageType.HostOffline,
                JsonSerializer.SerializeToUtf8Bytes(offlineMsg), ct);
            return;
        }

        if (_activeSessions.TryRemove(admin.TenantId, out var old))
            old.Stop();

        // If this host is already in a session with another admin, stop that session
        if (host.ActiveSession != null)
        {
            var prevSession = host.ActiveSession;
            host.ActiveSession = null;
            prevSession.Stop();
        }

        Console.WriteLine($"[Hub] Starting session: Admin ({admin.TenantId}) <-> {host.MachineName}");

        var relay = new SessionRelay(admin, host);
        host.ActiveSession = relay;
        _activeSessions[admin.TenantId] = relay;

        var hostNotify = new SessionStartedMessage(machineId, host.MachineName, 0, 0);
        await MessageFraming.WriteFrameAsync(host.Stream, MessageType.SessionStarted,
            JsonSerializer.SerializeToUtf8Bytes(hostNotify), ct);

        var adminNotify = new SessionStartedMessage(machineId, host.MachineName, 0, 0);
        await MessageFraming.WriteFrameAsync(admin.Stream, MessageType.SessionStarted,
            JsonSerializer.SerializeToUtf8Bytes(adminNotify), ct);
    }

    // -------------------------------------------------------------------------
    // HOST LIST
    // -------------------------------------------------------------------------

    private async Task SendHostListAsync(ConnectedAdmin admin, CancellationToken ct)
    {
        var allTenants = await _tenantStore.GetAllAsync();
        var tenantNames = allTenants.ToDictionary(t => t.TenantId, t => t.DisplayName, StringComparer.Ordinal);

        if (!admin.IsSuperAdmin)
        {
            var tenant = allTenants.FirstOrDefault(t => t.TenantId == admin.TenantId);
            if (tenant is null || !tenant.IsActive)
            {
                await DisconnectTenantAdminAsync(admin.TenantId, ct);
                return;
            }
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.RegisteredHosts.AsNoTracking().Where(h => h.IsAllowed);
        if (!admin.IsSuperAdmin)
            query = query.Where(h => h.TenantId == admin.TenantId && !h.HiddenFromSubAdmin);

        var registered = await query.ToListAsync(ct);
        var merged     = new Dictionary<(string TenantId, string MachineId), HostInfoMessage>();

        foreach (var reg in registered)
        {
            ConnectedHost? live = null;
            if (_tenantHosts.TryGetValue(reg.TenantId, out var pool))
                pool.TryGetValue(reg.MachineId, out live);

            bool isOnline = live is not null && live.WebSocket.State == WebSocketState.Open;
            var tenantName = tenantNames.GetValueOrDefault(reg.TenantId, reg.TenantId);
            merged[(reg.TenantId, reg.MachineId)] = new HostInfoMessage(
                reg.MachineId,
                live?.MachineName ?? reg.MachineName,
                !string.IsNullOrWhiteSpace(live?.OsVersion) ? live!.OsVersion : reg.OsVersion,
                isOnline,
                isOnline ? live!.LastHeartbeat : reg.LastSeenAt,
                reg.TenantId,
                tenantName,
                reg.HiddenFromSubAdmin
            );
        }

        // Also include any live hosts that may not have flushed to RegisteredHosts yet
        var livePools = admin.IsSuperAdmin
            ? _tenantHosts.ToArray()
            : (_tenantHosts.TryGetValue(admin.TenantId, out var singlePool)
                ? [new KeyValuePair<string, ConcurrentDictionary<string, ConnectedHost>>(admin.TenantId, singlePool)]
                : Array.Empty<KeyValuePair<string, ConcurrentDictionary<string, ConnectedHost>>>());

        foreach (var (tId, pool) in livePools)
        {
            var tenantName = tenantNames.GetValueOrDefault(tId, tId);
            foreach (var h in pool.Values)
            {
                if (!admin.IsSuperAdmin && h.HiddenFromSubAdmin)
                    continue;
                merged[(tId, h.MachineId)] = ToHostInfo(h, tenantName);
            }
        }

        var hosts = merged.Values
            .OrderByDescending(h => h.IsOnline)
            .ThenByDescending(h => h.LastSeen)
            .ToArray();

        var list = new HostListMessage(hosts);
        await MessageFraming.WriteFrameAsync(admin.Stream, MessageType.HostList,
            JsonSerializer.SerializeToUtf8Bytes(list), ct);
    }

    private static HostInfoMessage ToHostInfo(ConnectedHost h, string tenantName) => new(
        h.MachineId, h.MachineName, h.OsVersion,
        h.WebSocket.State == WebSocketState.Open,
        h.LastHeartbeat, h.TenantId, tenantName, h.HiddenFromSubAdmin);

    private async Task HandleSetHostVisibilityAsync(ConnectedAdmin superAdmin, SetHostVisibilityMessage req, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var hostRow = await db.RegisteredHosts
            .FirstOrDefaultAsync(h => h.TenantId == req.TenantId && h.MachineId == req.MachineId, ct);

        if (hostRow is not null)
        {
            hostRow.HiddenFromSubAdmin = req.HiddenFromSubAdmin;
            await db.SaveChangesAsync(ct);
        }

        if (_tenantHosts.TryGetValue(req.TenantId, out var pool) &&
            pool.TryGetValue(req.MachineId, out var liveHost))
        {
            liveHost.HiddenFromSubAdmin = req.HiddenFromSubAdmin;

            // If hidden from sub-admin while the sub-admin had an active session on this node, terminate it immediately.
            if (req.HiddenFromSubAdmin &&
                liveHost.ActiveSession != null &&
                _activeSessions.TryGetValue(req.TenantId, out var subSession) &&
                ReferenceEquals(subSession, liveHost.ActiveSession))
            {
                _activeSessions.TryRemove(req.TenantId, out _);
                liveHost.ActiveSession = null;
                subSession.Stop();
            }
        }

        Console.WriteLine($"[Hub] Super Admin set HiddenFromSubAdmin={req.HiddenFromSubAdmin} for host {req.MachineId} (Tenant: {req.TenantId})");

        // Push updated lists immediately to Super Admin and the affected Sub-Admin (if connected)
        await SendHostListAsync(superAdmin, ct);
        await SendTenantListAsync(superAdmin, ct);

        if (_admins.TryGetValue(req.TenantId, out var subAdmin) &&
            subAdmin.WebSocket.State == WebSocketState.Open)
        {
            try { await SendHostListAsync(subAdmin, ct); }
            catch { /* best effort */ }
        }
    }

    // -------------------------------------------------------------------------
    // TENANT LIST (super admin only)
    // -------------------------------------------------------------------------

    private async Task SendTenantListAsync(ConnectedAdmin admin, CancellationToken ct)
    {
        var tenants = await _tenantStore.GetAllAsync();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var hostCounts = await db.RegisteredHosts
            .AsNoTracking()
            .Where(h => h.IsAllowed)
            .GroupBy(h => h.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        var infos = tenants.Select(t =>
        {
            var onlineCount = _tenantHosts.TryGetValue(t.TenantId, out var pool) ? pool.Count : 0;
            var totalCount  = Math.Max(onlineCount, hostCounts.GetValueOrDefault(t.TenantId, 0));
            return new TenantInfoMessage(
                t.TenantId, t.DisplayName, t.AdminEmail,
                onlineCount, totalCount,
                t.IsActive, t.CreatedAt,
                t.LicenseKey, t.AdminToken, t.HostToken, t.MaxHosts);
        }).ToArray();

        var msg = new TenantListMessage(infos);
        await MessageFraming.WriteFrameAsync(admin.Stream, MessageType.TenantList,
            JsonSerializer.SerializeToUtf8Bytes(msg), ct);
    }

    private async Task HandleCreateTenantAsync(ConnectedAdmin admin, CreateTenantMessage req, CancellationToken ct)
    {
        try
        {
            var tenant = await _tenantStore.CreateTenantAsync(req.DisplayName, req.AdminEmail, req.MaxHosts);
            var ack = new CreateTenantAckMessage(
                true, null,
                tenant.TenantId, tenant.LicenseKey, tenant.AdminToken, tenant.HostToken);

            await MessageFraming.WriteFrameAsync(admin.Stream, MessageType.CreateTenantAck,
                JsonSerializer.SerializeToUtf8Bytes(ack), ct);
            await SendTenantListAsync(admin, ct);
        }
        catch (Exception ex)
        {
            var ack = new CreateTenantAckMessage(false, ex.Message, null, null, null, null);

            await MessageFraming.WriteFrameAsync(admin.Stream, MessageType.CreateTenantAck,
                JsonSerializer.SerializeToUtf8Bytes(ack), ct);
            await SendTenantListAsync(admin, ct);
        }
    }

    // -------------------------------------------------------------------------
    // ADMIN NOTIFICATIONS
    // -------------------------------------------------------------------------

    private async Task NotifyAdminHostOnlineAsync(ConnectedHost host, Tenant tenant, CancellationToken ct)
    {
        var msg = new HostOnlineMessage(host.MachineId, host.MachineName, tenant.TenantId, tenant.DisplayName, host.HiddenFromSubAdmin);
        await NotifyAdminsAsync(host.TenantId, MessageType.HostOnline,
            JsonSerializer.SerializeToUtf8Bytes(msg), ct, skipSubAdmin: host.HiddenFromSubAdmin);
    }

    private async Task NotifyAdminHostOfflineAsync(ConnectedHost host, Tenant tenant, CancellationToken ct)
    {
        var msg = new HostOfflineMessage(host.MachineId, host.MachineName);
        await NotifyAdminsAsync(host.TenantId, MessageType.HostOffline,
            JsonSerializer.SerializeToUtf8Bytes(msg), ct, skipSubAdmin: host.HiddenFromSubAdmin);
    }

    /// <summary>
    /// Notify the tenant's own admin (unless hidden from sub-admin) AND the super admin (if connected).
    /// </summary>
    private async Task NotifyAdminsAsync(string tenantId, MessageType type, byte[] payload, CancellationToken ct, bool skipSubAdmin = false)
    {
        // Notify the tenant's own admin unless Super Admin hid/reassigned this node
        if (!skipSubAdmin &&
            _admins.TryGetValue(tenantId, out var tenantAdmin) &&
            tenantAdmin.WebSocket.State == WebSocketState.Open)
        {
            try { await MessageFraming.WriteFrameAsync(tenantAdmin.Stream, type, payload, ct); }
            catch { /* best effort */ }
        }

        // Notify the super admin too (if connected and different from tenant admin)
        if (_admins.TryGetValue(SuperAdminKey, out var superAdmin) &&
            superAdmin.WebSocket.State == WebSocketState.Open)
        {
            try { await MessageFraming.WriteFrameAsync(superAdmin.Stream, type, payload, ct); }
            catch { /* best effort */ }
        }
    }

    private static bool FixedEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        var bytesA = System.Text.Encoding.UTF8.GetBytes(a);
        var bytesB = System.Text.Encoding.UTF8.GetBytes(b);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }
}

public sealed class ConnectedHost
{
    public required string MachineId { get; init; }
    public required string MachineName { get; init; }
    public required string OsVersion { get; init; }
    public required string TenantId { get; init; }
    public bool HiddenFromSubAdmin { get; set; }
    public required WebSocket WebSocket { get; init; }
    public required WebSocketStreamAdapter Stream { get; init; }
    public DateTime ConnectedAt { get; init; }
    public DateTime LastHeartbeat { get; set; } = DateTime.UtcNow;
    public SessionRelay? ActiveSession { get; set; }
}

public sealed class ConnectedAdmin
{
    public required WebSocket WebSocket { get; init; }
    public required WebSocketStreamAdapter Stream { get; init; }
    public required string TenantId { get; init; }   // "*" for super admin
    public required bool IsSuperAdmin { get; init; }
    public string OperatorId { get; init; } = "unknown";
    public string OperatorDisplayName { get; init; } = "Authorized Admin";
}
