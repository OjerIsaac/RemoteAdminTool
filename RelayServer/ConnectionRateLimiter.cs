using System.Collections.Concurrent;

namespace RemoteAdminTool.RelayServer;

/// <summary>
/// Simple in-memory rate limiter for WebSocket connection attempts.
/// - Allows up to MaxConnectionsPerMinute new connections per IP per minute.
/// - After MaxFailuresBeforeBan consecutive auth failures from the same IP,
///   that IP is banned for BanDurationMinutes minutes.
/// Thread-safe. No external dependencies.
/// </summary>
public sealed class ConnectionRateLimiter
{
    private const int MaxConnectionsPerMinute = 15;
    private const int MaxFailuresBeforeBan    = 5;
    private const int BanDurationMinutes      = 10;
    private const int FailureWindowMinutes    = 15;
    private const int MaxTrackedIps           = 10_000;

    private record ConnectionWindow(int Count, DateTime WindowStart);
    private record BanEntry(DateTime BannedUntil);
    private record FailureEntry(int Count, DateTime LastFailureUtc);

    private readonly ConcurrentDictionary<string, ConnectionWindow> _windows  = new();
    private readonly ConcurrentDictionary<string, BanEntry>         _banned   = new();
    private readonly ConcurrentDictionary<string, FailureEntry>     _failures = new();
    private readonly Timer _cleanupTimer;

    public ConnectionRateLimiter()
    {
        // Clean up old entries every 5 minutes
        _cleanupTimer = new Timer(_ => Cleanup(), null,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// Returns true if this IP is allowed to make a new connection attempt.
    /// Call this BEFORE accepting the WebSocket.
    /// </summary>
    public bool IsAllowed(string ip)
    {
        var now = DateTime.UtcNow;

        // Check if IP is currently banned
        if (_banned.TryGetValue(ip, out var ban))
        {
            if (now < ban.BannedUntil) return false;
            _banned.TryRemove(ip, out _);
        }

        // Prevent unbounded memory growth under distributed IP floods
        if (_windows.Count >= MaxTrackedIps && !_windows.ContainsKey(ip))
        {
            Cleanup();
            if (_windows.Count >= MaxTrackedIps)
                return false;
        }

        // Check connection rate
        var window = _windows.AddOrUpdate(ip,
            _ => new ConnectionWindow(1, now),
            (_, existing) =>
            {
                if ((now - existing.WindowStart).TotalMinutes >= 1)
                    return new ConnectionWindow(1, now);     // new window
                return existing with { Count = existing.Count + 1 };
            });

        return window.Count <= MaxConnectionsPerMinute;
    }

    /// <summary>
    /// Record an authentication failure for this IP.
    /// Returns true if this failure triggered a new temporary IP ban.
    /// </summary>
    public bool RecordFailure(string ip)
    {
        var now = DateTime.UtcNow;

        if (_failures.Count >= MaxTrackedIps && !_failures.ContainsKey(ip))
            Cleanup();

        var entry = _failures.AddOrUpdate(ip,
            _ => new FailureEntry(1, now),
            (_, existing) =>
            {
                if ((now - existing.LastFailureUtc).TotalMinutes >= FailureWindowMinutes)
                    return new FailureEntry(1, now);
                return new FailureEntry(existing.Count + 1, now);
            });

        if (entry.Count >= MaxFailuresBeforeBan)
        {
            if (_banned.Count >= MaxTrackedIps) Cleanup();
            _banned[ip] = new BanEntry(now.AddMinutes(BanDurationMinutes));
            _failures.TryRemove(ip, out _);
            Console.WriteLine($"[RateLimit] IP {ip} banned for {BanDurationMinutes} min after {MaxFailuresBeforeBan} auth failures.");
            return true;
        }

        return false;
    }

    /// <summary>
    /// Clear failures for an IP after a successful auth (so legitimate slow users aren't penalised).
    /// </summary>
    public void RecordSuccess(string ip)
    {
        _failures.TryRemove(ip, out _);
    }

    private void Cleanup()
    {
        var now = DateTime.UtcNow;

        foreach (var (ip, ban) in _banned)
            if (now >= ban.BannedUntil) _banned.TryRemove(ip, out _);

        foreach (var (ip, win) in _windows)
            if ((now - win.WindowStart).TotalMinutes >= 2) _windows.TryRemove(ip, out _);

        foreach (var (ip, fail) in _failures)
            if ((now - fail.LastFailureUtc).TotalMinutes >= FailureWindowMinutes) _failures.TryRemove(ip, out _);
    }
}
