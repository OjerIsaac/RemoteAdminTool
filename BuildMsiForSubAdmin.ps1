# ============================================================
# BuildMsiForSubAdmin.ps1 - Lightweight MSI & Web Installer Builder (~2-3 MB)
# ============================================================
# Builds TWO tiny installers for Host.exe (framework-dependent, ~2 MB instead of ~39 MB)
# with ZERO changes to any C# source code:
#   1. RemoteAdminHost.msi      (~2.0 MB) - Pure Windows Installer MSI (Intune / GPO / PCs with .NET 8)
#   2. RemoteAdminHostSetup.exe (~2.8 MB) - 1-click Web Bootstrapper (checks for Microsoft .NET 8
#                                           Desktop Runtime x64, downloads official signed runtime
#                                           from microsoft.com ONLY if missing, then installs MSI)
#
# Usage:
#   .\BuildMsiForSubAdmin.ps1 -DevMode
#   .\BuildMsiForSubAdmin.ps1 -LicenseKey "<key>" -HostToken "<tok>" -TenantName "AcmeCorp"
# ============================================================

param(
    [string]$LicenseKey   = "",
    [string]$HostToken    = "",
    [string]$AdminToken   = "",
    [string]$TenantName   = "",
    [string]$Manufacturer = "RemoteAdminTool",
    [string]$ProductName  = "RemoteAdminTool Host",
    [switch]$DevMode,
    [switch]$SkipBootstrap
)

$ErrorActionPreference = "Stop"
$root    = $PSScriptRoot
$envFile = Join-Path $root ".env"
$wixVer  = "5.0.2"

# Ensure dotnet and global dotnet tools are on PATH even in fresh terminals
$dotnetDir = "C:\Program Files\dotnet"
$toolsDir  = Join-Path $env:USERPROFILE ".dotnet\tools"
if ((Test-Path $dotnetDir) -and ($env:PATH -notlike "*$dotnetDir*")) {
    $env:PATH = "$dotnetDir;$env:PATH"
}
if ((Test-Path $toolsDir) -and ($env:PATH -notlike "*$toolsDir*")) {
    $env:PATH = "$toolsDir;$env:PATH"
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Error "dotnet CLI not found. Please install the .NET 8 SDK."
    exit 1
}

if (-not (Test-Path $envFile)) {
    Write-Error ".env file not found at $envFile"
    exit 1
}

# ---- Parse .env ----
$envVars = @{}
Get-Content $envFile | Where-Object { $_ -match "^\s*([^#=\s][^=]*)=(.*)" } | ForEach-Object {
    $k, $v = $_ -split "=", 2
    $envVars[$k.Trim()] = $v.Trim()
}

$relayUrl    = $envVars["RELAY_URL"]
$hostVersion = if ($envVars["HOST_VERSION"]) { $envVars["HOST_VERSION"] } else { "1.0.0" }
$relayHttpUrl = ($relayUrl -replace "^wss://", "https://" -replace "^ws://", "http://") -replace "/relay$", ""

if (-not $relayUrl) {
    Write-Error "RELAY_URL is not set in .env"
    exit 1
}

# Normalize version to 4-part numeric Windows Installer version (e.g. 1.0.0 -> 1.0.0.0)
$msiVersion = $hostVersion -replace "[^0-9\.]", ""
$vParts = $msiVersion.Split(".") | Where-Object { $_ -ne "" }
while ($vParts.Count -lt 4) { $vParts += "0" }
$msiVersion = ($vParts[0..3]) -join "."

# ---- Resolve Tenant Credentials ----
$licenseHash = ""
$effectiveHostToken = ""
$outFolderName = ""

if ($DevMode) {
    $licenseHash = $envVars["DEV_LICENSE_KEY_HASH"]
    $effectiveHostToken = $envVars["DEV_HOST_TOKEN"]
    if (-not $licenseHash -or -not $effectiveHostToken) {
        Write-Error "DEV_LICENSE_KEY_HASH or DEV_HOST_TOKEN missing in .env - run MakeDevHostKey.ps1 first."
        exit 1
    }
    $outFolderName = "msi_dev"
} else {
    if ([string]::IsNullOrWhiteSpace($LicenseKey) -or [string]::IsNullOrWhiteSpace($HostToken)) {
        Write-Error "Please provide -LicenseKey and -HostToken (or use -DevMode)."
        exit 1
    }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes   = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($LicenseKey))
        $licenseHash = [System.BitConverter]::ToString($hashBytes).Replace("-", "").ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
    $effectiveHostToken = $HostToken
    $keyPrefix = $LicenseKey.Substring(0, [Math]::Min(8, $LicenseKey.Length))
    $cleanName = if ($TenantName) { ($TenantName -replace "[^a-zA-Z0-9_\-]", "") + "_" } else { "" }
    $outFolderName = "msi_${cleanName}${keyPrefix}"
}

Write-Host ""
Write-Host "=== RemoteAdminTool Lightweight MSI Builder ===" -ForegroundColor Cyan
Write-Host "  Mode         = $(if ($DevMode) { 'Local Dev (.env)' } else { 'Sub-Admin (' + $TenantName + ')' })"
Write-Host "  RELAY_URL    = $relayUrl"
Write-Host "  HOST_VERSION = $hostVersion (MSI: $msiVersion)"
Write-Host ""

# ---- Helper: SHA-256 ----
function Get-FileSha256([string]$path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.IO.File]::ReadAllBytes($path)
        return [System.BitConverter]::ToString($sha.ComputeHash($bytes)).Replace("-", "").ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

# ---- Helper: Obfuscated HostConstants.cs (exact match with build.ps1) ----
function New-RandomKeyBytes() {
    $k   = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($k)
    $rng.Dispose()
    return $k
}

function Format-ByteArray([byte[]]$bytes) {
    if (-not $bytes -or $bytes.Length -eq 0) { return "" }
    return ($bytes | ForEach-Object { "0x{0:X2}" -f $_ }) -join ", "
}

function Encode-ObfuscatedString([string]$plain, [byte[]]$key) {
    if ([string]::IsNullOrEmpty($plain)) { return "" }
    $utf8 = [System.Text.Encoding]::UTF8.GetBytes($plain)
    $out  = New-Object byte[] $utf8.Length
    for ($i = 0; $i -lt $utf8.Length; $i++) {
        $salt    = (($i * 31 + 17) -band 0xFF)
        $out[$i] = [byte]($utf8[$i] -bxor $key[$i % $key.Length] -bxor $salt)
    }
    return (Format-ByteArray $out)
}

$hostConstantsFile = Join-Path $root "Host\HostConstants.cs"
function Set-HostConstants([string]$licHash = "", [string]$tok = "") {
    $k       = New-RandomKeyBytes
    $kLit    = Format-ByteArray $k
    $urlLit  = Encode-ObfuscatedString $relayUrl $k
    $httpLit = Encode-ObfuscatedString $relayHttpUrl $k
    $verLit  = Encode-ObfuscatedString $hostVersion $k
    $licLit  = Encode-ObfuscatedString $licHash $k
    $tokLit  = Encode-ObfuscatedString $tok $k

    Set-Content -Path $hostConstantsFile -Encoding UTF8 -Value @"
namespace RemoteAdminTool.Host;

/// <summary>
/// Compiled-in obfuscated constants for the Host agent.
/// AUTO-GENERATED by build script - do not edit manually.
/// </summary>
internal static class HostConstants
{
    private static readonly byte[] _k    = [ $kLit ];
    private static readonly byte[] _url  = [ $urlLit ];
    private static readonly byte[] _http = [ $httpLit ];
    private static readonly byte[] _ver  = [ $verLit ];
    private static readonly byte[] _lic  = [ $licLit ];
    private static readonly byte[] _tok  = [ $tokLit ];

    public static string RelayUrl              => Decode(_url);
    public static string RelayHttpUrl          => Decode(_http);
    public static string AppVersion            => Decode(_ver);
    public static string DefaultLicenseKeyHash => Decode(_lic);
    public static string DefaultHostToken      => Decode(_tok);

    private static string Decode(byte[] data)
    {
        if (data.Length == 0) return string.Empty;
        var buf = new byte[data.Length];
        for (int i = 0; i < data.Length; i++)
            buf[i] = (byte)(data[i] ^ _k[i % _k.Length] ^ ((i * 31 + 17) & 0xFF));
        return System.Text.Encoding.UTF8.GetString(buf);
    }
}
"@
}

# ---- [1/4] Ensure WiX v5 CLI & Extensions ----
Write-Host "[1/4] Checking WiX Toolset v$wixVer..." -ForegroundColor Yellow
if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    Write-Host "  Installing WiX v$wixVer global .NET tool (one-time setup)..." -ForegroundColor Cyan
    & dotnet tool install --global wix --version $wixVer
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to install WiX toolset. Check internet connection and retry."
        exit 1
    }
    if ($env:PATH -notlike "*$toolsDir*") { $env:PATH = "$toolsDir;$env:PATH" }
}

$balExtRef = "WixToolset.Bal.wixext/$wixVer"
$balDllPath = Join-Path $env:USERPROFILE ".wix\extensions\WixToolset.Bal.wixext\$wixVer\wixext5\WixToolset.BootstrapperApplications.wixext.dll"
$baExtId = "WixToolset.BootstrapperApplications.wixext/$wixVer"

if (-not $SkipBootstrap) {
    $extList = (& wix extension list -g 2>&1) -join "`n"
    if ($extList -match "WixToolset\.BootstrapperApplications\.wixext\s+$wixVer(?!\s*\(damaged\))") {
        $balExtRef = $baExtId
    } else {
        $hasFallback = $false
        try { $hasFallback = Test-Path $balDllPath } catch { $hasFallback = $false }
        if ($hasFallback) {
            $balExtRef = $balDllPath
        } else {
            Write-Host "  Adding $baExtId..." -ForegroundColor Cyan
            & wix extension add -g $baExtId
            if ($LASTEXITCODE -eq 0) {
                $balExtRef = $baExtId
            } else {
                Write-Host "  Fallback: adding WixToolset.Bal.wixext/$wixVer..." -ForegroundColor Cyan
                & wix extension add -g "WixToolset.Bal.wixext/$wixVer"
                $balExtRef = $balDllPath
            }
        }
    }
    if ($extList -notmatch "WixToolset\.Netfx\.wixext") {
        Write-Host "  Adding WixToolset.Netfx.wixext/$wixVer..." -ForegroundColor Cyan
        & wix extension add -g "WixToolset.Netfx.wixext/$wixVer"
        if ($LASTEXITCODE -ne 0) { Write-Error "Failed to add WixToolset.Netfx.wixext"; exit 1 }
    }
}
Write-Host "  WiX ready." -ForegroundColor Green

# ---- [2/4] Resolve latest official Microsoft .NET 8 Desktop Runtime metadata ----
$runtimeInfo = $null
if (-not $SkipBootstrap) {
    Write-Host "[2/4] Resolving official Microsoft .NET 8 Windows Desktop Runtime (x64) metadata..." -ForegroundColor Yellow
    $cacheDir  = Join-Path $root "installer\.cache"
    $cacheFile = Join-Path $cacheDir "dotnet8-runtime.json"
    New-Item -ItemType Directory -Path $cacheDir -Force | Out-Null

    $useCache = $false
    if (Test-Path $cacheFile) {
        $ageDays = ((Get-Date) - (Get-Item $cacheFile).LastWriteTime).TotalDays
        if ($ageDays -lt 7) {
            try {
                $cached = Get-Content $cacheFile -Raw | ConvertFrom-Json
                if ($cached.url -and $cached.size -and $cached.sha512 -and $cached.version) {
                    $runtimeInfo = $cached
                    $useCache = $true
                    Write-Host "  Using cached metadata: .NET Desktop Runtime $($cached.version) ($([Math]::Round($cached.size / 1MB, 1)) MB)" -ForegroundColor Green
                }
            } catch { }
        }
    }

    if (-not $useCache) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $metaUrl = "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/8.0/releases.json"
        $meta = Invoke-RestMethod -Uri $metaUrl -TimeoutSec 20
        $latestRelease = $meta.releases[0]
        $wd = $latestRelease.windowsdesktop
        $exeFile = $wd.files | Where-Object { $_.rid -eq "win-x64" -and $_.name -like "*.exe" } | Select-Object -First 1
        if (-not $exeFile) {
            Write-Error "Could not locate win-x64 Windows Desktop Runtime EXE in Microsoft releases.json."
            exit 1
        }

        $headReq = [System.Net.HttpWebRequest]::Create($exeFile.url)
        $headReq.Method = "HEAD"
        $headReq.Timeout = 15000
        $headResp = $headReq.GetResponse()
        $fileSize = [long]$headResp.ContentLength
        $headResp.Close()

        $verNorm = $wd.version
        $vp = ($verNorm -replace "[^0-9\.]", "").Split(".") | Where-Object { $_ -ne "" }
        while ($vp.Count -lt 4) { $vp += "0" }
        $verNorm = ($vp[0..3]) -join "."

        $runtimeInfo = [PSCustomObject]@{
            version = $verNorm
            url     = $exeFile.url
            size    = $fileSize
            sha512  = $exeFile.hash.ToLowerInvariant()
        }
        $runtimeInfo | ConvertTo-Json | Set-Content -Path $cacheFile -Encoding UTF8
        Write-Host "  Resolved: .NET Desktop Runtime $($runtimeInfo.version) ($([Math]::Round($runtimeInfo.size / 1MB, 1)) MB)" -ForegroundColor Green
    }
}

# ---- [3/4] Publish tiny framework-dependent Host.exe (~2 MB) ----
Write-Host "[3/4] Publishing framework-dependent Host.exe (--self-contained false)..." -ForegroundColor Yellow
$dateStr = (Get-Date).ToString("yyyy-MM-dd")
$distOut = Join-Path $root "dist\$dateStr\$outFolderName"
$stageDir = Join-Path $distOut "_stage"
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

$stagedHostExe = Join-Path $stageDir "Host.exe"
try {
    Set-HostConstants $licenseHash $effectiveHostToken
    & dotnet publish "$root\Host\Host.csproj" -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none -p:DebugSymbols=false -m:1 `
        -o $stageDir
    if ($LASTEXITCODE -ne 0) {
        Write-Error "dotnet publish failed."
        exit 1
    }
}
finally {
    # Always clear tenant secrets from source tree after compile
    Set-HostConstants "" ""
}

if (-not (Test-Path $stagedHostExe)) {
    Write-Error "Expected published Host.exe not found at $stagedHostExe"
    exit 1
}
$hostSizeMb = [Math]::Round((Get-Item $stagedHostExe).Length / 1MB, 2)
Write-Host "  Framework-dependent Host.exe published: $hostSizeMb MB" -ForegroundColor Green

# ---- [4/4] Build RemoteAdminHost.msi & Install_Host_On_Client_PC.exe ----
Write-Host "[4/4] Building MSI and Web Bootstrapper with WiX v$wixVer..." -ForegroundColor Yellow
$msiSubDir = Join-Path $distOut "IT_MSI_Only"
New-Item -ItemType Directory -Path $msiSubDir -Force | Out-Null

$msiPath   = Join-Path $msiSubDir "RemoteAdminHost.msi"
$setupPath = Join-Path $distOut "Install_Host_On_Client_PC.exe"
$hostWxs   = Join-Path $root "installer\Host.wxs"
$bundleWxs = Join-Path $root "installer\Bundle.wxs"

# Clean up any legacy top-level names from earlier builds in the same folder
Remove-Item -Path (Join-Path $distOut "RemoteAdminHost.msi") -Force -ErrorAction SilentlyContinue
Remove-Item -Path (Join-Path $distOut "RemoteAdminHostSetup.exe") -Force -ErrorAction SilentlyContinue
Remove-Item -Path (Join-Path $distOut "README_MSI.txt") -Force -ErrorAction SilentlyContinue

& wix build $hostWxs `
    -arch x64 `
    -d "ProductName=$ProductName" `
    -d "Manufacturer=$Manufacturer" `
    -d "ProductVersion=$msiVersion" `
    -d "HostExePath=$stagedHostExe" `
    -o $msiPath

if ($LASTEXITCODE -ne 0) {
    Write-Error "WiX MSI build failed."
    exit 1
}

if (-not $SkipBootstrap) {
    & wix build $bundleWxs `
        -arch x64 `
        -ext $balExtRef `
        -ext "WixToolset.Netfx.wixext/$wixVer" `
        -d "ProductName=$ProductName" `
        -d "Manufacturer=$Manufacturer" `
        -d "ProductVersion=$msiVersion" `
        -d "HostMsiPath=$msiPath" `
        -d "DotNet8DownloadUrl=$($runtimeInfo.url)" `
        -d "DotNet8FileSize=$($runtimeInfo.size)" `
        -d "DotNet8Sha512=$($runtimeInfo.sha512)" `
        -d "DotNet8Version=$($runtimeInfo.version)" `
        -o $setupPath

    if ($LASTEXITCODE -ne 0) {
        Write-Error "WiX Burn Bootstrapper build failed."
        exit 1
    }
}

# Remove staging folder and any .wixpdb debug artifacts
Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
Get-ChildItem $distOut -Recurse -Filter "*.wixpdb" | Remove-Item -Force -ErrorAction SilentlyContinue

# Copy latest Viewer.exe into package (identical for both Local Dev and Sub-Admin builds)
$copiedViewer = $false
$latestViewer = Get-ChildItem (Join-Path $root "dist") -Directory -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending |
    ForEach-Object { Join-Path $_.FullName "viewer\Viewer.exe" } |
    Where-Object { Test-Path $_ } |
    Select-Object -First 1
if ($latestViewer) {
    $destViewer = Join-Path $distOut "Viewer.exe"
    try {
        Copy-Item $latestViewer $destViewer -Force
        $copiedViewer = $true
    } catch {
        if (Test-Path $destViewer) {
            Write-Host "  Note: $destViewer is currently open - keeping existing Viewer.exe in folder." -ForegroundColor Yellow
            $copiedViewer = $true
        } else {
            throw
        }
    }
} else {
    Write-Host "  Note: No Viewer.exe found in dist\*\viewer\ yet - run DevBuildViewer.bat once to include Viewer.exe automatically." -ForegroundColor Yellow
}

$msiSizeMb   = [Math]::Round((Get-Item $msiPath).Length / 1MB, 2)
$msiHash     = Get-FileSha256 $msiPath
$setupSizeMb = if (Test-Path $setupPath) { [Math]::Round((Get-Item $setupPath).Length / 1MB, 2) } else { 0 }
$setupHash   = if (Test-Path $setupPath) { Get-FileSha256 $setupPath } else { "" }

$displayNameLine = if ($TenantName) { "Tenant / Client:    $TenantName`n" } else { "" }
$adminTokenLine  = if ($AdminToken) { $AdminToken } else { "(paste your Admin Token provided by your Super Admin)" }
$licenseKeyLine  = if ($LicenseKey) { $LicenseKey } else { "(local dev build - uses .env dev tenant)" }

$subAdminReadme = @"
================================================================================
RemoteAdminTool - Lightweight Installer Package (~$setupSizeMb MB)
================================================================================
Generated:          $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
$displayNameLine
WHAT EACH FILE IS FOR (SIMPLE GUIDE):
--------------------------------------------------------------------------------
1. Viewer.exe                     -> Open THIS on YOUR Admin PC to log in and
                                     control your remote machines.
2. Install_Host_On_Client_PC.exe  -> Send and double-click THIS (~$setupSizeMb MB) on
                                     every Client Windows PC you want to manage.
3. IT_MSI_Only\RemoteAdminHost.msi -> (~$msiSizeMb MB) Optional raw MSI for IT teams
                                     deploying silently via Intune or GPO
                                     (msiexec /i RemoteAdminHost.msi /qn).

YOUR LOGIN CREDENTIALS (FOR VIEWER.EXE):
--------------------------------------------------------------------------------
Admin Token:        $adminTokenLine
Tenant License Key: $licenseKeyLine

HOW TO LOG INTO VIEWER.EXE (ON YOUR ADMIN PC):
1. Double-click Viewer.exe
2. In the "Admin Token" field, paste your Admin Token above.
3. In the "License Key (Sub-Admin)" field, paste your Tenant License Key above.
4. Click "Connect to Relay".
5. Your fleet of managed machines will appear in the "Managed Nodes" sidebar.

HOW TO INSTALL ON A CLIENT PC (LIGHTWEIGHT INSTALLER):
- Send ONLY "Install_Host_On_Client_PC.exe" (~$setupSizeMb MB) to the target Windows PC.
- Your tenant credentials are already compiled inside (no .key, .token, or .json files needed!).
- Double-click "Install_Host_On_Client_PC.exe" and click Install:
  * First-Time .NET 8 Check: If the PC does not have Microsoft .NET 8 Windows Desktop
    Runtime (x64) yet, the installer automatically downloads and installs Microsoft's
    official signed runtime once (~15-20 seconds, requires internet).
  * If .NET 8 is already installed on that PC, installation finishes in ~2 seconds!
- Installs cleanly into "C:\Program Files\RemoteAdminHost\Host.exe", replaces any older
  running Host automatically, registers in Windows Settings -> Apps, and starts right away.
- Safe Download Cleanup: You can safely delete "Install_Host_On_Client_PC.exe" from the
  Downloads folder after installation finishes.
- Auto-Start on Reboot: Registers a SID-bound Windows Task Scheduler job (5s logon delay
  + CLI fallback) and Registry entry to auto-start automatically on every PC reboot.

KEY FEATURES AVAILABLE IN YOUR VIEWER:
--------------------------------------------------------------------------------
1. SCREEN (Live Desktop & Remote Control)
   - Real-time 15 FPS adaptive JPEG screen streaming with multi-monitor support.
   - Watch-Only by default: Viewing a remote screen will not hijack the user's cursor.
   - "Control Input" toggle: Check this box in the toolbar whenever you want to move the mouse, click, scroll, and type on the remote machine.
   - "☰" Sidebar Toggle: Click the "☰" button on the left of the session toolbar (or drag the divider) to collapse/resize the sidebar for a full-screen view.
   - Smart Bandwidth Saver: Screen streaming pauses automatically when switching to other tabs to dedicate 100% network bandwidth.

2. TERMINAL (Administrator Console)
   - Native direct-typing interactive terminal (PowerShell or CMD).
   - Runs with full Administrator privileges out of the box.
   - Command history (Up/Down arrow keys) and full script execution support.

3. FILES (Remote File Explorer)
   - Quick Access bar: All Drives, C:\, Desktop, Downloads, Documents, and Temp.
   - Upload files from your PC to the remote host.
   - Download files from the remote host to your PC.
   - Delete files or folders remotely with 1 click.

4. DEVICE (Hardware & OS Overview)
   - Instant summary of Hostname, Domain\User, Windows Build, Uptime, CPU, Total RAM, Drive Capacity, and all Local IP addresses.

5. MONITOR (Live Performance & Process Manager)
   - Real-time CPU, RAM, Disk Read/Write, and Network activity charts.
   - Top Running Processes table with a "Kill PID" button to terminate misbehaving tasks.

6. CAMERA (Consented Live Camera & Instant Snapshot)
   - Click "Refresh" to discover available Windows webcams and formats on the remote PC.
   - Click "Start Stream" to request live video. For privacy, the local user on the Host PC
     must explicitly click "Yes" on the on-screen permission prompt before video starts.
   - While live streaming, click "Save Snapshot" to instantly save the current frame as a .jpg.
   - Click "Stop" anytime to release the camera and revoke authorization without disconnecting.
     (The local user on the Host can also stop camera access anytime from the system tray.)

7. REMOTE DESKTOP (Consented Dual-Mode VNC & Single-Window Share)
   - Choose "Request View Only" (watch only; input blocked by Host) or "Request View & Control".
   - The local user on the Host explicitly approves the access level and can choose to share
     either their Full Screen or a single open application window.
   - Upgrading from VIEW ONLY to VIEW & CONTROL triggers a fresh local approval on the Host.
   - A visible top banner on the Host lets the local user click "Switch to View Only" or
     "Stop Remote Desktop" at any time.

8. TUNNELS (Consented Local Web & Multi-Session RDP Port Forwarding)
   - Forward a port on the Host's network (e.g., a local web app, router admin page, or
     port 3389 on a Windows Server Multi-Session / Hyper-V VM) to 127.0.0.1 on your PC.
   - Every tunnel requires explicit local approval on the Host showing the exact destination.
   - Once approved, click "Open Browser" to browse in your own browser or "Launch RDP" to
     connect to a Windows Server / VM desktop (note: RDP into a single-session Windows
     10/11 Pro PC locks the local user's screen).
   - Local Host users can stop all active tunnels anytime from the system tray.

9. WEB WORKSPACE (Consented Side-by-Side Co-Browsing)
   - Enter a URL and click "Launch Workspace" to request a visible side-by-side browser
     window on the right half of the Host screen (requires explicit local approval on Host).
   - 100% Independent Input: Your clicks, scrolling, and typing inside the Web Workspace tab
     never move the Host user's mouse cursor or steal keyboard focus from their other apps.
   - Live Viewer Visualizer: View and control the browser directly inside the Web Workspace
     tab (Back, Forward, Reload, URL bar, Clear Data, Stop Workspace, hover pointer dot).
   - Isolated Persistent Profile: Uses its own clean profile (never touches the Host user's
     personal Chrome/Edge cookies or passwords) while saving workspace logins across sessions.
   - Full Host Control: A visible control strip on the Host lets the local user click
     "Pause Input" or "Stop & Close" (or close the browser window X) anytime, and sessions
     auto-expire after 4 hours.

10. MICROPHONE (Consented Live Audio & Save-As .wav Recording)
   - Click "Refresh" to list available microphones on the Host PC, then click "Start Listen".
   - For privacy, the local user on the Host PC must explicitly click "Yes" on the on-screen
     permission prompt before audio starts (never bypassed by unattended/silent mode).
   - Monitor live audio with the Audio Level Meter, Mute button, and Volume slider.
   - Click "Record .wav" to choose your exact save folder and filename before recording starts;
     click "Stop Recording" (or Stop / switch tabs) to finalize and save the .wav file.
   - Clicking "Stop", switching tabs, or clicking "Stop microphone streaming" in the Host tray
     immediately ends capture and revokes permission.

11. SEAT QUOTA BANNER, SEARCH & PAGINATION
   - A live Seat Quota bar at the top of Managed Nodes shows your active seats vs plan limit.
     If you install Host on extra machines above your seat limit, those machines stay safely
     registered in holding and appear automatically as soon as your Super Admin increases
     your seat limit (no reinstall needed).
   - Use the search box at the top of the Managed Nodes sidebar to filter machines by name,
     ID, or OS version, and use the pagination bar (10 / 25 / 50 / All) for large fleets.

RELIABILITY, PERSISTENCE & CLEAN FOOTPRINT:
--------------------------------------------------------------------------------
- Zero File Logs on Disk: Host.exe never creates a "logs/" folder or writes temporary log junk on host PCs or servers.
- Low-Memory Optimization: Engineered to run smoothly on small cloud VMs and VPS instances (even 2 GB RAM / 1 vCPU).
- Watchdog Auto-Restart Persistence: If Host.exe is closed in Task Manager or the machine restarts, Windows Task Scheduler automatically recovers and restarts Host.exe within ~5 seconds with full Administrator rights.

HOW TO PERMANENTLY STOP OR UNINSTALL A HOST:
--------------------------------------------------------------------------------
Option A (Windows Apps - MSI Native): Open Windows Settings -> Apps -> Installed Apps ->
         "RemoteAdminTool Host" -> Uninstall. This automatically runs "Host.exe --stop",
         deletes the watchdog scheduled task, and removes C:\Program Files\RemoteAdminHost\.
Option B (From Viewer UI): In an active session, click the red "🛑 Stop Host" button in
         the toolbar and confirm.
Option C (From Terminal): In the Terminal tab, type "stop-host" and press Enter.
Option D (Local CLI on Host): Run "Host.exe --stop" in PowerShell on the target machine.
================================================================================
"@
$readmePath = Join-Path $distOut "README_FOR_SUBADMIN.txt"
Set-Content -Path $readmePath -Encoding UTF8 -Value $subAdminReadme

# Create a ready-to-send ZIP package (identical for both Local Dev and Sub-Admin builds)
# Uses FileShare.ReadWrite so Windows Defender's brief post-copy scan of Viewer.exe never blocks zipping
$zipBase = if ($DevMode) { "LocalDev" } elseif ($TenantName) { ($TenantName -replace "[^a-zA-Z0-9_\-]", "") } else { "SubAdmin" }
$zipPath = Join-Path $distOut "${zipBase}_Lightweight_Package.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

$zipItems = @($readmePath)
if (Test-Path $setupPath) { $zipItems += $setupPath }
if ($copiedViewer) { $zipItems += (Join-Path $distOut "Viewer.exe") }

Add-Type -AssemblyName System.IO.Compression
$zipStream = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
try {
    $archive = New-Object System.IO.Compression.ZipArchive($zipStream, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($itemPath in $zipItems) {
            $entry = $archive.CreateEntry([System.IO.Path]::GetFileName($itemPath), [System.IO.Compression.CompressionLevel]::Optimal)
            $entryStream = $entry.Open()
            try {
                $srcStream = [System.IO.File]::Open($itemPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                try { $srcStream.CopyTo($entryStream) }
                finally { $srcStream.Dispose() }
            } finally { $entryStream.Dispose() }
        }
    } finally { $archive.Dispose() }
} finally { $zipStream.Dispose() }

Write-Host ""
Write-Host "=== Lightweight MSI Package Ready ===" -ForegroundColor Green
Write-Host "  Output Folder : $distOut" -ForegroundColor White
if (Test-Path $setupPath) {
    Write-Host "  Client Setup  : Install_Host_On_Client_PC.exe ($setupSizeMb MB)  <-- Give THIS to Client PCs" -ForegroundColor Cyan
}
if ($copiedViewer) {
    Write-Host "  Admin Viewer  : Viewer.exe                                       <-- Open THIS on Admin PC" -ForegroundColor Cyan
}
Write-Host "  SubAdmin Guide: README_FOR_SUBADMIN.txt" -ForegroundColor Green
Write-Host "  IT Raw MSI    : IT_MSI_Only\RemoteAdminHost.msi ($msiSizeMb MB)  <-- For Intune / GPO only" -ForegroundColor DarkCyan
if ($zipPath -and (Test-Path $zipPath)) {
    Write-Host "  Ready ZIP     : $zipPath" -ForegroundColor Yellow
}
Write-Host ""
Write-Host "  Setup SHA-256 : $setupHash" -ForegroundColor Yellow
Write-Host "  MSI SHA-256   : $msiHash" -ForegroundColor Yellow
Write-Host ""
