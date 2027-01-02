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

    // per-tenant registration lock so concurrent new-machine joins enforce MaxHosts atomically
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _tenantRegLocks = new();

    private readonly object _notifyLock = new();

    public ConnectionHub(string superAdminToken, TenantStore tenantStore,
        IDbContextFactory<RelayDbContext> dbFactory)
    {
        _superAdminToken = superAdminToken;
        _tenantStore = tenantStore;
        _dbFactory = dbFactory;
    }

    /// <summary>
    /// Entry point for every new WebSocket connection. Reads the first frame (with a strict 10s deadline)
    /// to determine role and always releases the pre-auth handshake gate as soon as auth completes.
    /// </summary>
    public async Task HandleConnectionAsync(WebSocket ws, string ip, ConnectionRateLimiter rateLimiter,
        SemaphoreSlim handshakeGate, CancellationToken ct)
    {
        bool gateReleased = false;
        void ReleaseGate()
        {
            if (!gateReleased)
            {
                gateReleased = true;
                handshakeGate.Release();
            }
        }

        using var stream = new WebSocketStreamAdapter(ws);
        try
        {
            MessageType type;
            byte[] payload;
            using (var authTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                authTimeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    (type, payload) = await MessageFraming.ReadFrameAsync(stream, authTimeoutCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    CloseReplacedSocketBestEffort(ws, "Authentication timeout");
                    return;
                }
            }

            switch (type)
            {
                case MessageType.HostRegister:
                    await HandleHostConnectionAsync(ws, stream, payload, ip, rateLimiter, ReleaseGate, ct);
                    break;

                case MessageType.AdminAuth:
                    await HandleAdminConnectionAsync(ws, stream, payload, ip, rateLimiter, ReleaseGate, ct);
                    break;

                default:
                    if (rateLimiter.RecordFailure(ip))
                        RecordIpBanAudit(ip, "/relay");
                    await ws.CloseAsync(WebSocketCloseStatus.InvalidPayloadData,
                        "Expected HostRegister or AdminAuth as first message", ct);
                    break;
            }
        }
        finally
        {
            ReleaseGate();
        }
    }

    // -------------------------------------------------------------------------
    // HOST SIDE
    // -------------------------------------------------------------------------

    private async Task HandleHostConnectionAsync(WebSocket ws, WebSocketStreamAdapter stream,
        byte[] payload, string ip, ConnectionRateLimiter rateLimiter, Action releaseHandshakeGate, CancellationToken ct)
    {
        var register = JsonSerializer.Deserialize<HostRegisterMessage>(payload);

        // 1. Validate license key -> tenant
        // Note: Hosts of suspended tenants are still allowed to connect so the Super Admin retains
        // full visibility and control over all deployed hosts even when a sub-admin is suspended.
        var tenant = await _tenantStore.GetByLicenseKeyAsync(register.LicenseKey);
        if (tenant is null)
        {
            if (rateLimiter.RecordFailure(ip))
                RecordIpBanAudit(ip, "/relay");
            WriteAudit("HostRegister", "host", "", register.MachineId ?? "", ip, "Denied", "Unknown license key");
            var reject = new HostRegisterAckMessage(false, "Unknown license key");
            await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
                JsonSerializer.SerializeToUtf8Bytes(reject), ct);
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Auth failed", ct);
            return;
        }

        // 2. Validate per-tenant host auth token (constant-time, fail-closed if empty)
        var expectedHostToken = GetHostTokenForTenant(tenant);
        if (string.IsNullOrEmpty(expectedHostToken) || !FixedEquals(register.AuthToken, expectedHostToken))
        {
            if (rateLimiter.RecordFailure(ip))
                RecordIpBanAudit(ip, "/relay");
            WriteAudit("HostRegister", "host", tenant.TenantId, register.MachineId ?? "", ip, "Denied", "Invalid host auth token");
            var reject = new HostRegisterAckMessage(false, "Invalid host auth token");
            await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
                JsonSerializer.SerializeToUtf8Bytes(reject), ct);
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Auth failed", ct);
            return;
        }

        rateLimiter.RecordSuccess(ip);

        // 3. Atomic per-tenant seat limit + MachineId tracking (eliminates concurrent TOCTOU race)
        bool hiddenFromSubAdmin = false;
        bool pendingSeatUpgrade = false;
        bool seatQuotaChanged = false;
        const int MaxPendingOverLimitPerTenant = 25;

        var regLock = _tenantRegLocks.GetOrAdd(tenant.TenantId, _ => new SemaphoreSlim(1, 1));
        await regLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var knownHost = await db.RegisteredHosts
                .FirstOrDefaultAsync(h => h.TenantId == tenant.TenantId
                                       && h.MachineId == register.MachineId, ct);

            if (knownHost is null)
            {
                // New machine - count ONLY active seats currently under the Sub-Admin
                // (nodes taken over by Super Admin do not consume Sub-Admin seats)
                if (tenant.MaxHosts > 0)
                {
                    var currentActiveCount = await db.RegisteredHosts
                        .CountAsync(h => h.TenantId == tenant.TenantId
                                      && h.IsAllowed
                                      && !h.HiddenFromSubAdmin
                                      && !h.PendingSeatUpgrade, ct);

                    if (currentActiveCount >= tenant.MaxHosts)
                    {
                        var pendingCount = await db.RegisteredHosts
                            .CountAsync(h => h.TenantId == tenant.TenantId
                                          && h.IsAllowed
                                          && h.PendingSeatUpgrade, ct);

                        if (pendingCount >= MaxPendingOverLimitPerTenant)
                        {
                            WriteAudit("HostRegister", "host", tenant.TenantId, register.MachineId, ip, "Rejected", "Seat limit and holding queue full");
                            var reject = new HostRegisterAckMessage(false,
                                $"Seat limit reached ({tenant.MaxHosts} hosts) and holding queue is full. Contact your admin to upgrade.");
                            await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
                                JsonSerializer.SerializeToUtf8Bytes(reject), ct);
                            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Seat limit reached", ct);
                            return;
                        }

                        // Register-and-Hold: visible to Super Admin as Over Seat Limit, hidden from Sub-Admin until upgraded
                        hiddenFromSubAdmin = true;
                        pendingSeatUpgrade = true;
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
                    HiddenFromSubAdmin = hiddenFromSubAdmin,
                    PendingSeatUpgrade = pendingSeatUpgrade
                });
                await db.SaveChangesAsync(ct);
                seatQuotaChanged = true;
                WriteAudit("HostRegister", "host", tenant.TenantId, register.MachineId, ip,
                    pendingSeatUpgrade ? "HeldOverLimit" : "Registered",
                    $"Machine={register.MachineName}");
                Console.WriteLine(pendingSeatUpgrade
                    ? $"[Hub] Over-limit host held (PendingSeatUpgrade): {register.MachineName} ({register.MachineId}) | Tenant: {tenant.DisplayName}"
                    : $"[Hub] New machine registered: {register.MachineName} ({register.MachineId}) | Tenant: {tenant.DisplayName}");
            }
            else
            {
                // Known machine - check if it's been banned
                if (!knownHost.IsAllowed)
                {
                    WriteAudit("HostRegister", "host", tenant.TenantId, register.MachineId, ip, "Blocked", "Machine IsAllowed=false");
                    var reject = new HostRegisterAckMessage(false, "This machine has been blocked by the admin.");
                    await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
                        JsonSerializer.SerializeToUtf8Bytes(reject), ct);
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Machine blocked", ct);
                    return;
                }

                // Self-healing promotion: if this machine was waiting over-limit and a seat is now open, promote it
                if (knownHost.PendingSeatUpgrade)
                {
                    bool canPromote = tenant.MaxHosts == 0;
                    if (!canPromote)
                    {
                        var currentActiveCount = await db.RegisteredHosts
                            .CountAsync(h => h.TenantId == tenant.TenantId
                                          && h.IsAllowed
                                          && !h.HiddenFromSubAdmin
                                          && !h.PendingSeatUpgrade, ct);
                        canPromote = currentActiveCount < tenant.MaxHosts;
                    }

                    if (canPromote)
                    {
                        knownHost.PendingSeatUpgrade = false;
                        knownHost.HiddenFromSubAdmin = false;
                        seatQuotaChanged = true;
                        Console.WriteLine($"[Hub] Auto-promoted waiting host on reconnect: {register.MachineName} ({register.MachineId}) | Tenant: {tenant.DisplayName}");
                    }
                }

                hiddenFromSubAdmin = knownHost.HiddenFromSubAdmin;
                pendingSeatUpgrade = knownHost.PendingSeatUpgrade;

                // Update last seen & OS version
                knownHost.LastSeenAt  = DateTime.UtcNow;
                knownHost.MachineName = register.MachineName; // name may change if user renamed PC
                if (!string.IsNullOrWhiteSpace(register.OsVersion))
                    knownHost.OsVersion = register.OsVersion;
                await db.SaveChangesAsync(ct);
            }
        }
        finally
        {
            regLock.Release();
        }

        var host = new ConnectedHost
        {
            MachineId = register.MachineId,
            MachineName = register.MachineName,
            OsVersion = register.OsVersion,
            TenantId = tenant.TenantId,
            HiddenFromSubAdmin = hiddenFromSubAdmin,
            PendingSeatUpgrade = pendingSeatUpgrade,
            WebSocket = ws,
            Stream = stream,
            ConnectedAt = DateTime.UtcNow
        };

        var tenantHosts = _tenantHosts.GetOrAdd(tenant.TenantId, _ => new ConcurrentDictionary<string, ConnectedHost>());
        if (tenantHosts.TryGetValue(register.MachineId, out var prevHost) && !ReferenceEquals(prevHost, host))
        {
            CloseReplacedSocketBestEffort(prevHost.WebSocket, "Replaced by newer Host connection");
        }
        tenantHosts[register.MachineId] = host;

        Console.WriteLine($"[Hub] Host connected: {register.MachineName} ({register.MachineId}) | Tenant: {tenant.DisplayName}");

        // Ack
        var ack = new HostRegisterAckMessage(true, null);
        await MessageFraming.WriteFrameAsync(stream, MessageType.HostRegisterAck,
            JsonSerializer.SerializeToUtf8Bytes(ack), ct);

        await NotifyAdminHostOnlineAsync(host, tenant, ct);
        if (seatQuotaChanged)
        {
            await PushSeatQuotaToSubAdminAsync(tenant.TenantId, ct);
            if (_admins.TryGetValue(SuperAdminKey, out var sa) && sa.WebSocket.State == WebSocketState.Open)
            {
                try { await SendTenantListAsync(sa, ct); }
                catch { /* best effort */ }
            }
        }

        // Auth & registration complete - release pre-auth handshake slot before entering long-lived read loop
        releaseHandshakeGate();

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
            // Remove ONLY if this connection instance still owns the dictionary slot
            bool removedOwned = tenantHosts.TryRemove(KeyValuePair.Create(register.MachineId, host));
            Console.WriteLine($"[Hub] Host disconnected: {register.MachineName} ({register.MachineId})");

            // If an active session was attached to this host, stop it
            if (host.ActiveSession != null)
            {
                var s = host.ActiveSession;
                host.ActiveSession = null;
                s.Stop();
            }

            if (removedOwned)
                await NotifyAdminHostOfflineAsync(host, tenant, ct);
        }
    }

    /// <summary>
    /// Returns the per-tenant HostToken expected from Host.exe.
    /// Fails closed (returns empty string) if a tenant has no HostToken - zero global token fallback.
    /// </summary>
    private static string GetHostTokenForTenant(Tenant tenant) => tenant.HostToken ?? "";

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
        byte[] payload, string ip, ConnectionRateLimiter rateLimiter, Action releaseHandshakeGate, CancellationToken ct)
    {
        var auth = JsonSerializer.Deserialize<AdminAuthMessage>(payload);

        // Determine if this is the super admin or a sub-admin (constant-time comparison)
        bool isSuperAdmin = FixedEquals(auth.AuthToken, _superAdminToken);
        Tenant? tenant = null;

        if (!isSuperAdmin)
        {
            tenant = await _tenantStore.GetByAdminTokenAsync(auth.AuthToken);
            bool licenseMismatch = tenant is not null
                && !string.IsNullOrWhiteSpace(auth.LicenseKey)
                && !FixedEquals(auth.LicenseKey.Trim(), tenant.LicenseKey);

            if (tenant is null || !tenant.IsActive || licenseMismatch)
            {
                if (rateLimiter.RecordFailure(ip))
                    RecordIpBanAudit(ip, "/relay");
                var failReason = tenant is null
                    ? "Invalid admin token"
                    : (!tenant.IsActive ? "Tenant is suspended" : "License key does not match admin token");
                WriteAudit("AdminAuth", "admin", tenant?.TenantId ?? "", "", ip, "Denied", failReason);
                var reject = new AdminAuthAckMessage(false, failReason, false);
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
            OperatorDisplayName = isSuperAdmin ? "Super Admin" : tenant!.DisplayName,
            IpAddress = ip
        };

        if (_admins.TryGetValue(tenantKey, out var prevAdmin) && !ReferenceEquals(prevAdmin, admin))
        {
            CloseReplacedSocketBestEffort(prevAdmin.WebSocket, "Signed in from another Viewer session");
        }
        _admins[tenantKey] = admin;

        WriteAudit("AdminAuth", admin.OperatorId, isSuperAdmin ? "*" : tenant!.TenantId, "", ip, "Allowed",
            isSuperAdmin ? "Super Admin login" : $"Sub-Admin login ({tenant!.DisplayName})");
        Console.WriteLine($"[Hub] Admin connected: {(isSuperAdmin ? "SUPER ADMIN" : tenant!.DisplayName)}");

        // Ack
        var ack = new AdminAuthAckMessage(true, null, isSuperAdmin);
        await MessageFraming.WriteFrameAsync(stream, MessageType.AdminAuthAck,
            JsonSerializer.SerializeToUtf8Bytes(ack), ct);

        // Send initial host list (scoped)
        await SendHostListAsync(admin, ct);

        // Auth complete - release pre-auth handshake slot before entering long-lived command loop
        releaseHandshakeGate();

        try
        {
            await AdminCommandLoopAsync(admin, ct);
        }
        finally
        {
            // Remove ONLY if this connection instance still owns the admin slot
            bool removedOwned = _admins.TryRemove(KeyValuePair.Create(tenantKey, admin));

            if (removedOwned && _activeSessions.TryRemove(tenantKey, out var session))
                session.Stop();

            Console.WriteLine($"[Hub] Admin disconnected: {(isSuperAdmin ? "SUPER ADMIN" : tenant?.DisplayName)}");
        }
    }

    private async Task AdminCommandLoopAsync(ConnectedAdmin admin, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && admin.WebSocket.State == WebSocketState.Open)
        {
            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readTimeoutCts.CancelAfter(TimeSpan.FromMinutes(5));

            MessageType type;
            byte[] payload;
            try
            {
                (type, payload) = await MessageFraming.ReadFrameAsync(admin.Stream, readTimeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Console.WriteLine($"[Hub] Admin heartbeat/idle timeout (5m): {admin.OperatorDisplayName}");
                return;
            }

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
                    WriteAudit("TenantSuspended", admin.OperatorId, suspend.TenantId, "", admin.IpAddress, "Success", "Suspended and disconnected");
                    Console.WriteLine($"[Hub] Tenant suspended and kicked: {suspend.TenantId}");
                    break;

                case MessageType.ResumeTenant when admin.IsSuperAdmin:
                    var resume = JsonSerializer.Deserialize<ResumeTenantMessage>(payload);
                    await _tenantStore.SetActiveAsync(resume.TenantId, true);
                    await SendTenantListAsync(admin, ct);
                    WriteAudit("TenantResumed", admin.OperatorId, resume.TenantId, "", admin.IpAddress, "Success", "Resumed");
                    Console.WriteLine($"[Hub] Tenant resumed: {resume.TenantId}");
                    break;

                case MessageType.RotateAdminToken when admin.IsSuperAdmin:
                    var rotate = JsonSerializer.Deserialize<RotateAdminTokenMessage>(payload);
                    await _tenantStore.RotateAdminTokenAsync(rotate.TenantId);
                    await DisconnectTenantAdminAsync(rotate.TenantId, ct);
                    await SendTenantListAsync(admin, ct);
                    WriteAudit("AdminTokenRotated", admin.OperatorId, rotate.TenantId, "", admin.IpAddress, "Success", "Token rotated and old session kicked");
                    break;

                case MessageType.UpdateTenantMaxHosts when admin.IsSuperAdmin:
                    var updateLimit = JsonSerializer.Deserialize<UpdateTenantMaxHostsMessage>(payload);
                    await _tenantStore.UpdateMaxHostsAsync(updateLimit.TenantId, updateLimit.MaxHosts);
                    var promotedOnUpgrade = await PromotePendingHostsAsync(updateLimit.TenantId, ct);
                    await SendTenantListAsync(admin, ct);
                    if (promotedOnUpgrade > 0)
                        await SendHostListAsync(admin, ct);
                    if (_admins.TryGetValue(updateLimit.TenantId, out var upgradedSub) &&
                        upgradedSub.WebSocket.State == WebSocketState.Open)
                    {
                        try { await SendHostListAsync(upgradedSub, ct); }
                        catch { /* best effort */ }
                    }
                    WriteAudit("MaxHostsUpdated", admin.OperatorId, updateLimit.TenantId, "", admin.IpAddress, "Success", $"MaxHosts={updateLimit.MaxHosts}, Promoted={promotedOnUpgrade}");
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
        WriteAudit("SessionStarted", admin.OperatorId, host.TenantId, host.MachineId, admin.IpAddress, "Success", $"Host={host.MachineName}");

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
                reg.HiddenFromSubAdmin,
                reg.PendingSeatUpgrade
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
                if (!admin.IsSuperAdmin && (h.HiddenFromSubAdmin || h.PendingSeatUpgrade))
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

        if (!admin.IsSuperAdmin)
            await SendSeatQuotaToAdminAsync(admin, ct);
    }

    private static HostInfoMessage ToHostInfo(ConnectedHost h, string tenantName) => new(
        h.MachineId, h.MachineName, h.OsVersion,
        h.WebSocket.State == WebSocketState.Open,
        h.LastHeartbeat, h.TenantId, tenantName, h.HiddenFromSubAdmin, h.PendingSeatUpgrade);

    private async Task SendSeatQuotaToAdminAsync(ConnectedAdmin subAdmin, CancellationToken ct)
    {
        if (subAdmin.IsSuperAdmin || subAdmin.WebSocket.State != WebSocketState.Open) return;

        var tenants = await _tenantStore.GetAllAsync();
        var tenant = tenants.FirstOrDefault(t => t.TenantId == subAdmin.TenantId);
        if (tenant is null) return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var usedSeats = await db.RegisteredHosts
            .AsNoTracking()
            .CountAsync(h => h.TenantId == subAdmin.TenantId
                          && h.IsAllowed
                          && !h.HiddenFromSubAdmin
                          && !h.PendingSeatUpgrade, ct);
        var pendingSeats = await db.RegisteredHosts
            .AsNoTracking()
            .CountAsync(h => h.TenantId == subAdmin.TenantId
                          && h.IsAllowed
                          && h.PendingSeatUpgrade, ct);

        var quota = new TenantSeatQuotaMessage(usedSeats, tenant.MaxHosts, pendingSeats);
        try
        {
            await MessageFraming.WriteFrameAsync(subAdmin.Stream, MessageType.TenantSeatQuota,
                JsonSerializer.SerializeToUtf8Bytes(quota), ct);
        }
        catch { /* best effort */ }
    }

    private async Task PushSeatQuotaToSubAdminAsync(string tenantId, CancellationToken ct)
    {
        if (_admins.TryGetValue(tenantId, out var subAdmin) && subAdmin.WebSocket.State == WebSocketState.Open)
            await SendSeatQuotaToAdminAsync(subAdmin, ct);
    }

    /// <summary>
    /// Automatically promotes oldest waiting PendingSeatUpgrade machines into active Sub-Admin seats
    /// whenever MaxHosts is raised or a Super Admin takeover frees up a seat.
    /// </summary>
    private async Task<int> PromotePendingHostsAsync(string tenantId, CancellationToken ct)
    {
        var tenants = await _tenantStore.GetAllAsync();
        var tenant = tenants.FirstOrDefault(t => t.TenantId == tenantId);
        if (tenant is null) return 0;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        int activeCount = await db.RegisteredHosts
            .CountAsync(h => h.TenantId == tenantId
                          && h.IsAllowed
                          && !h.HiddenFromSubAdmin
                          && !h.PendingSeatUpgrade, ct);

        int availableSlots = tenant.MaxHosts == 0
            ? int.MaxValue
            : Math.Max(0, tenant.MaxHosts - activeCount);

        if (availableSlots <= 0) return 0;

        var waitingQuery = db.RegisteredHosts
            .Where(h => h.TenantId == tenantId && h.IsAllowed && h.PendingSeatUpgrade)
            .OrderBy(h => h.FirstSeenAt);

        var toPromote = availableSlots == int.MaxValue
            ? await waitingQuery.ToListAsync(ct)
            : await waitingQuery.Take(availableSlots).ToListAsync(ct);

        if (toPromote.Count == 0) return 0;

        foreach (var row in toPromote)
        {
            row.PendingSeatUpgrade = false;
            row.HiddenFromSubAdmin = false;

            if (_tenantHosts.TryGetValue(tenantId, out var pool) &&
                pool.TryGetValue(row.MachineId, out var live))
            {
                live.PendingSeatUpgrade = false;
                live.HiddenFromSubAdmin = false;
            }
        }

        await db.SaveChangesAsync(ct);
        Console.WriteLine($"[Hub] Promoted {toPromote.Count} waiting host(s) for tenant {tenant.DisplayName} ({tenantId})");
        return toPromote.Count;
    }

    private async Task HandleSetHostVisibilityAsync(ConnectedAdmin superAdmin, SetHostVisibilityMessage req, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var hostRow = await db.RegisteredHosts
            .FirstOrDefaultAsync(h => h.TenantId == req.TenantId && h.MachineId == req.MachineId, ct);

        if (hostRow is not null)
        {
            hostRow.HiddenFromSubAdmin = req.HiddenFromSubAdmin;
            // Explicit Super Admin takeover or restore clears PendingSeatUpgrade
            hostRow.PendingSeatUpgrade = false;
            await db.SaveChangesAsync(ct);
        }

        if (_tenantHosts.TryGetValue(req.TenantId, out var pool) &&
            pool.TryGetValue(req.MachineId, out var liveHost))
        {
            liveHost.HiddenFromSubAdmin = req.HiddenFromSubAdmin;
            liveHost.PendingSeatUpgrade = false;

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

        // Taking over a node frees a Sub-Admin seat - auto-promote any oldest waiting over-limit PC
        if (req.HiddenFromSubAdmin)
            await PromotePendingHostsAsync(req.TenantId, ct);

        Console.WriteLine($"[Hub] Super Admin set HiddenFromSubAdmin={req.HiddenFromSubAdmin} for host {req.MachineId} (Tenant: {req.TenantId})");
        WriteAudit("HostVisibilityChanged", superAdmin.OperatorId, req.TenantId, req.MachineId, superAdmin.IpAddress, "Success", $"HiddenFromSubAdmin={req.HiddenFromSubAdmin}");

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
        var seatStats = await db.RegisteredHosts
            .AsNoTracking()
            .Where(h => h.IsAllowed)
            .GroupBy(h => h.TenantId)
            .Select(g => new
            {
                TenantId = g.Key,
                ActiveSeats = g.Count(h => !h.HiddenFromSubAdmin && !h.PendingSeatUpgrade),
                PendingSeats = g.Count(h => h.PendingSeatUpgrade)
            })
            .ToDictionaryAsync(x => x.TenantId, x => x, ct);

        var infos = tenants.Select(t =>
        {
            var onlineCount  = _tenantHosts.TryGetValue(t.TenantId, out var pool) ? pool.Count : 0;
            var stat         = seatStats.GetValueOrDefault(t.TenantId);
            var activeSeats  = stat?.ActiveSeats ?? 0;
            var pendingSeats = stat?.PendingSeats ?? 0;
            return new TenantInfoMessage(
                t.TenantId, t.DisplayName, t.AdminEmail,
                onlineCount, activeSeats,
                t.IsActive, t.CreatedAt,
                t.LicenseKey, t.AdminToken, t.HostToken, t.MaxHosts, pendingSeats);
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
            WriteAudit("TenantCreated", admin.OperatorId, tenant.TenantId, "", admin.IpAddress, "Success", $"Name={tenant.DisplayName}, MaxHosts={tenant.MaxHosts}");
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
        var msg = new HostOnlineMessage(host.MachineId, host.MachineName, tenant.TenantId, tenant.DisplayName, host.HiddenFromSubAdmin, host.PendingSeatUpgrade);
        await NotifyAdminsAsync(host.TenantId, MessageType.HostOnline,
            JsonSerializer.SerializeToUtf8Bytes(msg), ct, skipSubAdmin: host.HiddenFromSubAdmin || host.PendingSeatUpgrade);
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

    public void RecordIpBanAudit(string ip, string endpoint) =>
        WriteAudit("IpBanned", "ratelimiter", "", "", ip, "Banned", $"Exceeded auth failure threshold on {endpoint}");

    private void WriteAudit(string eventType, string actor, string tenantId, string machineId, string ip, string outcome, string details)
    {
        static string Trim(string s, int max) => s.Length <= max ? s : s[..max];

        var entry = new AuditLogEntry
        {
            TimestampUtc = DateTime.UtcNow,
            EventType    = Trim(eventType, 64),
            Actor        = Trim(actor, 128),
            TenantId     = Trim(tenantId, 64),
            MachineId    = Trim(machineId, 64),
            IpAddress    = Trim(ip, 64),
            Outcome      = Trim(outcome, 32),
            Details      = Trim(details, 512)
        };

        _ = Task.Run(async () =>
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync();
                db.AuditLogs.Add(entry);
                await db.SaveChangesAsync();
            }
            catch { /* audit logging must never disrupt active connections */ }
        });
    }

    private static void CloseReplacedSocketBestEffort(WebSocket ws, string reason)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cts = new CancellationTokenSource(1500);
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, reason, cts.Token);
                }
            }
            catch
            {
                try { ws.Abort(); } catch { }
            }
        });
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
    public bool PendingSeatUpgrade { get; set; }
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
    public string IpAddress { get; init; } = "unknown";
}
