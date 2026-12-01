# DbRestore.ps1
# ============================================================
# Uploads (restores) a .sql backup into the PostgreSQL database
# configured in .env (ConnectionStrings__Postgres).
#
# Usage:
#   .\DbRestore.ps1                        (restores latest file in backups\)
#   .\DbRestore.ps1 -File backups\foo.sql  (restores a specific file)
#   .\DbRestore.ps1 -TargetUrl "postgresql://..."
# ============================================================

param(
    [string]$File = "",
    [string]$TargetUrl = "",
    [switch]$Force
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

# Resolve backup file
if (-not $File) {
    $backupDir = Join-Path $root "backups"
    $latest = Get-ChildItem -Path $backupDir -Filter "*.sql" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if (-not $latest) {
        throw "No .sql backup files found in $backupDir. Run .\DbBackup.ps1 first or pass -File <path>."
    }
    $File = $latest.FullName
}
elseif (-not (Test-Path $File)) {
    throw "Backup file not found: $File"
}

$dbUrl = if ($TargetUrl) { $TargetUrl.Trim() } else { Get-PostgresUrlFromEnv }
$dbUrl = $dbUrl -replace "^postgres://", "postgresql://"

# Mask password for display
$displayUrl = $dbUrl -replace "://([^:]+):([^@]+)@", "://`$1:****@"

Write-Host ""
Write-Host "=== RemoteAdminTool Database Restore ===" -ForegroundColor Cyan
Write-Host "  Backup File : $File" -ForegroundColor White
Write-Host "  Target DB   : $displayUrl" -ForegroundColor Yellow
Write-Host ""

if (-not $Force) {
    $confirm = Read-Host "Restore this backup into the target database above? (y/N)"
    if ($confirm -notin @("y", "Y", "yes", "YES")) {
        Write-Host "Restore cancelled." -ForegroundColor Yellow
        exit 0
    }
}

$prevSsl = $env:PGSSLMODE
$env:PGSSLMODE = "require"

try {
    Write-Host "Uploading backup to PostgreSQL..." -ForegroundColor Yellow
    & $psql $dbUrl -v ON_ERROR_STOP=1 -f "$File"
    if ($LASTEXITCODE -ne 0) {
        throw "psql exited with code $LASTEXITCODE"
    }

    $countsQuery = [System.IO.Path]::GetTempFileName()
    try {
        [System.IO.File]::WriteAllText($countsQuery, 'SELECT (SELECT COUNT(*) FROM "Tenants") || '' tenants, '' || (SELECT COUNT(*) FROM "RegisteredHosts") || '' registered hosts'';', [System.Text.UTF8Encoding]::new($false))
        $counts = & $psql $dbUrl -t -A -f $countsQuery 2>$null
    }
    finally {
        Remove-Item $countsQuery -Force -ErrorAction SilentlyContinue
    }
    Write-Host ""
    Write-Host "Database restore complete!" -ForegroundColor Green
    if ($LASTEXITCODE -eq 0 -and $counts) {
        Write-Host "  Verified in target DB: $($counts.Trim())" -ForegroundColor Cyan
    }
    Write-Host ""
    Write-Host "Remember to also update DATABASE_URL on Render and redeploy/restart the Relay service." -ForegroundColor Yellow
    Write-Host ""
}
finally {
    $env:PGSSLMODE = $prevSsl
}
