# DbBackup.ps1
# ============================================================
# Exports (dumps) the PostgreSQL database configured in .env
# (ConnectionStrings__Postgres) to a portable .sql file in backups\.
# Uses psql + PostgreSQL format() so it works across any Postgres
# server version (e.g. local psql 17 -> Render Postgres 18+).
#
# Usage:
#   .\DbBackup.ps1
#   .\DbBackup.ps1 -SourceUrl "postgresql://..."
# ============================================================

param(
    [string]$SourceUrl = ""
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

function Find-PgTool([string]$toolName) {
    $cmd = Get-Command $toolName -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $found = Get-ChildItem "C:\Program Files\PostgreSQL\*\bin\$toolName.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if ($found) { return $found.FullName }

    throw "$toolName.exe not found. Install PostgreSQL client tools or add PostgreSQL\bin to PATH."
}

function Get-PostgresUrlFromEnv {
    $envFile = Join-Path $root ".env"
    if (-not (Test-Path $envFile)) {
        throw ".env file not found at $envFile"
    }
    $line = Get-Content $envFile | Where-Object { $_ -match "^\s*ConnectionStrings__Postgres=" } | Select-Object -First 1
    if (-not $line) {
        throw "ConnectionStrings__Postgres not found in .env"
    }
    return ($line -split "=", 2)[1].Trim()
}

$psql = Find-PgTool "psql"

$dbUrl = if ($SourceUrl) { $SourceUrl.Trim() } else { Get-PostgresUrlFromEnv }
$dbUrl = $dbUrl -replace "^postgres://", "postgresql://"

$backupDir = Join-Path $root "backups"
New-Item -ItemType Directory -Path $backupDir -Force | Out-Null

$timestamp  = Get-Date -Format "yyyy-MM-dd_HHmmss"
$backupFile = Join-Path $backupDir "db_backup_$timestamp.sql"

Write-Host ""
Write-Host "=== RemoteAdminTool Database Export ===" -ForegroundColor Cyan

$prevSsl = $env:PGSSLMODE
$env:PGSSLMODE = "require"

try {
    Write-Host "Exporting database to $backupFile ..." -ForegroundColor Yellow

    $exportQuery = @'
BEGIN;

CREATE TABLE IF NOT EXISTS "Tenants" (
    "TenantId"       character varying(64)  NOT NULL,
    "DisplayName"    character varying(256) NOT NULL,
    "AdminEmail"     character varying(320) NOT NULL,
    "LicenseKey"     character varying(64)  NOT NULL,
    "LicenseKeyHash" character varying(64)  NOT NULL DEFAULT '',
    "AdminToken"     character varying(64)  NOT NULL,
    "HostToken"      character varying(64)  NOT NULL DEFAULT '',
    "IsActive"       boolean NOT NULL,
    "CreatedAt"      timestamp with time zone NOT NULL,
    "MaxHosts"       integer NOT NULL DEFAULT 0,
    CONSTRAINT "PK_Tenants" PRIMARY KEY ("TenantId")
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_Tenants_LicenseKey" ON "Tenants" ("LicenseKey");
CREATE UNIQUE INDEX IF NOT EXISTS "IX_Tenants_AdminToken" ON "Tenants" ("AdminToken");

CREATE TABLE IF NOT EXISTS "RegisteredHosts" (
    "Id"          serial PRIMARY KEY,
    "TenantId"    character varying(64)  NOT NULL REFERENCES "Tenants" ("TenantId") ON DELETE CASCADE,
    "MachineId"   character varying(64)  NOT NULL,
    "MachineName" character varying(256) NOT NULL DEFAULT '',
    "OsVersion"   character varying(128) NOT NULL DEFAULT '',
    "FirstSeenAt" timestamp with time zone NOT NULL DEFAULT now(),
    "LastSeenAt"         timestamp with time zone NOT NULL DEFAULT now(),
    "IsAllowed"          boolean NOT NULL DEFAULT true,
    "HiddenFromSubAdmin" boolean NOT NULL DEFAULT false,
    "PendingSeatUpgrade" boolean NOT NULL DEFAULT false
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_RegisteredHosts_TenantId_MachineId" ON "RegisteredHosts" ("TenantId", "MachineId");
'@

    $tenantSqlQuery = @'
SELECT format(
    'INSERT INTO "Tenants" ("TenantId","DisplayName","AdminEmail","LicenseKey","LicenseKeyHash","AdminToken","HostToken","IsActive","CreatedAt","MaxHosts") VALUES (%L,%L,%L,%L,%L,%L,%L,%L,%L,%L) ON CONFLICT ("TenantId") DO NOTHING;',
    "TenantId", "DisplayName", "AdminEmail", "LicenseKey", "LicenseKeyHash", "AdminToken", "HostToken", "IsActive", "CreatedAt", "MaxHosts"
) FROM "Tenants" ORDER BY "CreatedAt";
'@

    $hostsSqlQuery = @'
SELECT format(
    'INSERT INTO "RegisteredHosts" ("Id","TenantId","MachineId","MachineName","OsVersion","FirstSeenAt","LastSeenAt","IsAllowed","HiddenFromSubAdmin","PendingSeatUpgrade") VALUES (%L,%L,%L,%L,%L,%L,%L,%L,%L,%L) ON CONFLICT ("TenantId","MachineId") DO NOTHING;',
    "Id", "TenantId", "MachineId", "MachineName", "OsVersion", "FirstSeenAt", "LastSeenAt", "IsAllowed", "HiddenFromSubAdmin", "PendingSeatUpgrade"
) FROM "RegisteredHosts" ORDER BY "Id";
'@

    $tempTenantQuery = [System.IO.Path]::GetTempFileName()
    $tempHostsQuery  = [System.IO.Path]::GetTempFileName()
    [System.IO.File]::WriteAllText($tempTenantQuery, $tenantSqlQuery, [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText($tempHostsQuery, $hostsSqlQuery, [System.Text.UTF8Encoding]::new($false))

    try {
        $tenantInserts = & $psql $dbUrl -t -A -f $tempTenantQuery
        if ($LASTEXITCODE -ne 0) { throw "Failed to export Tenants (psql exit code $LASTEXITCODE)" }

        $hostInserts = & $psql $dbUrl -t -A -f $tempHostsQuery
        if ($LASTEXITCODE -ne 0) { throw "Failed to export RegisteredHosts (psql exit code $LASTEXITCODE)" }

        $countsQuery = [System.IO.Path]::GetTempFileName()
        [System.IO.File]::WriteAllText($countsQuery, 'SELECT (SELECT COUNT(*) FROM "Tenants") || '' tenants, '' || (SELECT COUNT(*) FROM "RegisteredHosts") || '' registered hosts'';', [System.Text.UTF8Encoding]::new($false))
        $counts = & $psql $dbUrl -t -A -f $countsQuery
        Remove-Item $countsQuery -Force -ErrorAction SilentlyContinue
    }
    finally {
        Remove-Item $tempTenantQuery, $tempHostsQuery -Force -ErrorAction SilentlyContinue
    }

    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("-- RemoteAdminTool PostgreSQL Backup")
    [void]$sb.AppendLine("-- Generated: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    [void]$sb.AppendLine($exportQuery)
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("-- Tenants")
    foreach ($row in $tenantInserts) {
        if ($row) { [void]$sb.AppendLine($row) }
    }
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("-- RegisteredHosts")
    foreach ($row in $hostInserts) {
        if ($row) { [void]$sb.AppendLine($row) }
    }
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine('SELECT setval(pg_get_serial_sequence(''"RegisteredHosts"'', ''Id''), COALESCE((SELECT MAX("Id") FROM "RegisteredHosts"), 1), true);')
    [void]$sb.AppendLine("COMMIT;")

    [System.IO.File]::WriteAllText($backupFile, $sb.ToString(), [System.Text.UTF8Encoding]::new($false))

    $sizeKb = [math]::Round((Get-Item $backupFile).Length / 1KB, 2)
    Write-Host "  Backup saved: $backupFile ($sizeKb KB)" -ForegroundColor Green
    if ($counts) {
        Write-Host "  Exported data: $($counts.Trim())" -ForegroundColor Cyan
    }
}
finally {
    $env:PGSSLMODE = $prevSsl
}

Write-Host ""
Write-Host "Next step when rotating Render DB:" -ForegroundColor White
Write-Host "  1. Create your new PostgreSQL database on Render."
Write-Host "  2. Update ConnectionStrings__Postgres in .env (and DATABASE_URL on Render)."
Write-Host "  3. Run: .\DbRestore.ps1"
Write-Host ""
