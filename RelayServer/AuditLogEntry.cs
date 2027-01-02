using System.ComponentModel.DataAnnotations;

namespace RemoteAdminTool.RelayServer;

/// <summary>
/// Append-only PostgreSQL security audit trail entry.
/// Records authentication, host registration, session starts, tenant admin actions, and rate-limit bans.
/// Never stores raw tokens, passwords, or session screen/clipboard payloads.
/// </summary>
public sealed class AuditLogEntry
{
    public long Id { get; set; }

    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    [MaxLength(64)]
    public string EventType { get; set; } = "";

    [MaxLength(128)]
    public string Actor { get; set; } = "";

    [MaxLength(64)]
    public string TenantId { get; set; } = "";

    [MaxLength(64)]
    public string MachineId { get; set; } = "";

    [MaxLength(64)]
    public string IpAddress { get; set; } = "";

    [MaxLength(32)]
    public string Outcome { get; set; } = "";

    [MaxLength(512)]
    public string Details { get; set; } = "";
}
