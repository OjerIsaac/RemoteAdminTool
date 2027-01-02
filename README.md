<div align="center">

# RemoteAdminTool

**A lightweight, multi-tenant Windows Remote Monitoring & Management (RMM) platform built in C# / .NET 8.**

[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![C# 12](https://img.shields.io/badge/C%23-12-239120?style=for-the-badge&logo=csharp&logoColor=white)](https://learn.microsoft.com/en-us/dotnet/csharp/)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0078D6?style=for-the-badge&logo=windows&logoColor=white)](#)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-Render-4169E1?style=for-the-badge&logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![WebSockets](https://img.shields.io/badge/Transport-WSS%20Relay-0ea5e9?style=for-the-badge)](#architecture)
[![Obfuscar](https://img.shields.io/badge/Release-Obfuscated-cba6f7?style=for-the-badge)](#security-design)

[Overview](#architecture) • [Features](#features) • [Setup](#developer-setup) • [Build Commands](#build-commands) • [Security](#security-design) • [Disclaimer](#disclaimer--authorized-use)

<br/>

<img src="docs/viewer-dashboard.png" alt="RemoteAdminTool Viewer Dashboard" width="900" />

</div>

---

> [!CAUTION]
> ### Disclaimer & Authorized Use
> **RemoteAdminTool** is developed strictly for **authorized IT administration, Managed Service Providers (MSPs), server/VM fleet management, and technical support** on systems owned by you or where you have **explicit, documented authorization** from the device owner.
>
> - **Do not** deploy or use this software on any computer or network without explicit permission.
> - Unauthorized access, surveillance, or control of computer systems is illegal and strictly prohibited.
> - The author and contributors assume **no liability** for any misuse, damage, or legal consequences resulting from the use of this software. End users are solely responsible for complying with all applicable local, national, and international laws.

---

## Architecture

A **hub-and-spoke multi-tenant architecture** where a Super Admin (platform owner) manages multiple isolated Sub-Admins, each managing their own fleet of Windows endpoints:

```text
Relay Server (ASP.NET Core 8 on Render - always on)
        │
        ├── Super Admin ──── Viewer.exe ──── Global visibility over all tenants & nodes
        │
        ├── Sub-Admin A ──── Viewer.exe ──── Strictly isolated to Tenant A nodes
        │        └── Host.exe (PC 1, PC 2, VM 3, ...)
        │
        └── Sub-Admin B ──── Viewer.exe ──── Strictly isolated to Tenant B nodes
                 └── Host.exe (PC 1, PC 2, ...)
```

- **`Viewer.exe`** - Universal WPF dashboard (~44-45 MB single-file EXE) shared by the Super Admin and all Sub-Admins (role & visibility determined by the login token).
- **`Host.exe` / Lightweight MSI Setup** - Ship either the 100% standalone single-file `Host.exe` (~36-37 MB, no `.NET` install required) **or** the WiX v5 Lightweight Web Setup `Install_Host_On_Client_PC.exe` (~2.7 MB, fetches official Microsoft `.NET 8 Desktop Runtime` only if missing) / raw `RemoteAdminHost.msi` (~1.0 MB for Intune/GPO). Each Sub-Admin's build has their per-tenant `HostToken` and SHA-256 `LicenseKeyHash` compiled directly inside - **zero `.key`, `.token`, or `.json` sidecar files needed**.
- **`RelayServer`** - Central ASP.NET Core 8 WebSocket hub handling authentication, rate limiting, tenant isolation, PostgreSQL persistence, and silent auto-update manifests.

---

## Features

| Category | Feature | Details |
|----------|---------|---------|
| **Deployment** | **100% Standalone Single-File Host** | Pre-compiled tenant credentials inside `Host.exe` (~36-37 MB, no `.NET` install, zero sidecar files) |
| | **Lightweight WiX v5 MSI & Web Setup (~2.7 MB)** | Optional tiny `Install_Host_On_Client_PC.exe` (~2.7 MB) + `IT_MSI_Only\RemoteAdminHost.msi` (~1.0 MB for Intune/GPO); downloads official Microsoft `.NET 8 Desktop Runtime` only if missing, seamlessly replaces any running `Host.exe` (zero "Files in Use" prompt), and registers cleanly in Windows Apps |
| | **Program Files Auto-Install & Auto-Replace** | Running from `Downloads`/`Desktop` installs to `C:\Program Files\RemoteAdminHost\Host.exe`, unlocks the downloaded file immediately, and cleanly replaces any older running `Host.exe` (even renamed EXEs) without needing `KillHost.bat` first |
| | **Watchdog & Reboot Auto-Start** | Hardened Task Scheduler 1.2 XML (user SID bound, battery-safe, 5s logon delay + CLI fallback) restarts `Host.exe` automatically on reboot or within ~5 seconds if closed (`--watchdog` checks never interrupt active sessions) |
| | **Permanent Stop Commands** | `🛑 Stop Host` button in Viewer toolbar, `stop-host` in Terminal, or `Host.exe --stop` cleanly removes the watchdog and stops the agent |
| | **Zero File Logs on Disk** | No `logs/` folder or temporary log clutter created on client systems |
| | **Low-Memory VM Tuning** | .NET 8 DATAS GC, pre-allocated capture buffers, and `EmptyWorkingSet` trimming optimized for 2 GB cloud VMs |
| **Remote Control** | **Live Desktop (`Screen` Tab)** | Real-time 15 FPS adaptive JPEG DXGI GPU capture (with GDI fallback) and multi-monitor selector |
| | **Remote Desktop (`Remote Desktop` Tab)** | Explicit-consent dual-mode VNC (`VIEW_ONLY` vs `VIEW_AND_CONTROL`) with DXGI GPU dirty-region updates, Full Screen or **Single-Window Share** choice, escalation re-prompting, and a persistent top Host banner (`Switch to View Only` & `Stop Remote Desktop`) |
| | **Consented TCP Tunnels (`Tunnels` Tab)** | Loopback-only (`127.0.0.1`) TCP port forwarding over the Relay with explicit local Host consent - browse Host LAN web apps/routers in your own browser (`Open Browser`) or launch **Windows Server Multi-Session / Hyper-V VM RDP** (`Launch RDP`) without disturbing the Host user *(note: RDP into a single-session Windows 10/11 Pro desktop locks the local user's screen)* |
| | **Side-by-Side Web Workspace (`Web Workspace` Tab)** | Opens a visible, explicitly consented browser window (Edge/Chrome via loopback `127.0.0.1` CDP - 0 KB added to `Host.exe`) on the right half of the Host screen with **100% independent mouse, wheel, and keyboard input** (zero cursor/focus stealing), live Viewer visualizer with hover cursor dot, persistent isolated workspace profile (`WebWorkspaceProfile`), visible Host control bar (`Pause Input` & `Stop & Close`), 4-hour expiry, and download/popup/permission hardening |
| | **Camera (`Camera` Tab)** | DirectShow live camera preview (with automatic `RGB24` fallback across Windows laptops/webcams) and instant `Save Snapshot` (`.jpg`); enforces explicit local Host approval, shows an active tray indicator, and cleanly re-asks permission after `Stop` |
| | **Microphone (`Microphone` Tab)** | Zero-dependency Windows `winmm.dll` 16 kHz PCM live microphone streaming with Mute, Volume slider, live RMS Audio Level Meter, and Save-As `.wav` recording (prompts for save location before recording starts); always requires explicit local Host approval, shows `MICROPHONE ACTIVE` in tray with instant local stop, and revokes authorization on `Stop` or leaving the tab |
| | **Watch-Only & `Control Input`** | Opens in Watch-Only mode by default (no cursor hijacking); check `Control Input` to send mouse clicks, wheel, and keystrokes |
| | **Smart Bandwidth Saver** | Automatically pauses screen streaming on non-Screen tabs (`Terminal` / `Files` / `Device` / `Monitor`) |
| | **Elevated Terminal** | Direct-typing interactive **PowerShell** / **CMD** shell with `requireAdministrator` privileges, Up/Down history, and zero duplicate command echo |
| | **Remote File Manager** | Browse drives & Quick Access folders, upload/download files with progress bar, and delete remote files/folders |
| | **Device & System Monitor** | Full OS/hardware inventory plus live CPU, RAM, disk I/O, network throughput, and active process manager (`End Process`) |
| **Viewer UX** | **Responsive Layout** | Adapts from tablet/iPad widths (`760px+` with collapsible `☰` sidebar & drag splitter) up to 27"/5K iMac displays |
| | **Search & Pagination** | Search box, page-size selector (`10` / `25` / `50` / `All`), and `◀ / ▶` pagination on both **Nodes** (Super Admin & Sub-Admin) and **Tenants** (Super Admin) |
| | **Instant Offline & Timeout** | Clean `<1s` offline notification on stop, 30s server heartbeat timeout, 12s connect timeout, and 1-click `Cancel` button |
| **Multi-Tenant** | **3-Tier Isolation & Fair Seat Quotas** | Super Admin -> Sub-Admins -> Endpoints; create, suspend/resume, adjust `MaxHosts` seat limits, and rotate `AdminToken` in 1 click. Seat counts only include active nodes assigned to the Sub-Admin (nodes taken over/hidden by Super Admin immediately free a seat) |
| | **Over-Limit Register-and-Hold & Live Quota Banner** | Installing on more PCs than a Sub-Admin's `MaxHosts` registers those PCs safely in holding (up to 25 waiting per tenant) instead of dropping them. Super Admin sees an **`Over Seat Limit`** badge/filter and **`(+N waiting)`** count; Sub-Admin sees a live Seat Quota banner in Viewer, and waiting PCs auto-promote FIFO the instant Super Admin increases `MaxHosts` or takes over an existing node |
| | **Super Admin Node Takeover & Visibility** | Every node displays its owning Sub-Admin tenant (`Nodes` button on Tenants tab filters directly); Super Admin can **Take Over** (hide/reassign a node exclusively to Super Admin with zero Host rebuild), **Restore** back to the Sub-Admin, or locally **Hide/Unhide** nodes from sight |
| | **Hardware Fingerprinting** | `MachineId` derived from CPU + motherboard + MAC so seat limits cannot be bypassed by copying files |
| **Security & Ops** | **Release Obfuscation (`Obfuscar`)** | Release builds automatically hide strings and rename internal/private symbols in `Host.dll` & `Viewer.dll` |
| | **Silent Auto-Updates** | Host & Viewer verify SHA-256 hashes from GitHub Releases and self-update with built-in self-hash loop protection |
| | **Database Rotation Scripts** | One-command `DbBackup.ps1` and `DbRestore.ps1` for migrating PostgreSQL tenants & hosts cleanly |

---

## Project Structure

```text
RemoteAdminTool/
├── RelayServer/               ASP.NET Core 8 WebSocket hub (deployed to Render)
├── Viewer/                    WPF admin dashboard (Super Admin + Sub-Admin)
├── Host/                      WinForms tray agent installed on Windows endpoints
├── Shared/                    Wire framing & protocol DTOs shared across all projects
├── installer/                 WiX v5 MSI (Host.wxs) & Web Bootstrapper (Bundle.wxs) definitions
├── docs/                      README media & dashboard preview assets
├── .env.sample                Template of all active environment variables
├── build.ps1                  Master build script (patches constants, obfuscates, publishes EXEs)
├── BuildHostForSubAdmin.bat   Generate a standalone Sub-Admin package (Host + Viewer + README)
├── BuildMsiForSubAdmin.bat    Generate a lightweight (~2.7 MB) Sub-Admin MSI & Web Setup package
├── DevBuildHost.bat           Rebuild standalone local dev Host.exe
├── DevBuildMsiHost.bat        Rebuild lightweight (~2.7 MB) local dev MSI & Web Setup package
├── DevBuildViewer.bat         Rebuild standalone Viewer.exe
├── KillHost.bat               Cleanly disconnect & stop local Host.exe + remove watchdog
├── DbBackup.ps1               Export PostgreSQL Tenants & RegisteredHosts to backups/
├── DbRestore.ps1              Restore latest SQL backup into a new PostgreSQL database
└── SUPERADMIN_GUIDE.md        Full step-by-step operations guide (no coding required)
```

---

## Technology Stack

| Layer | Technology |
|-------|------------|
| Relay Server | ASP.NET Core 8, WebSocket Hub, Entity Framework Core |
| Admin Viewer | WPF .NET 8 (Windows x64) |
| Host Agent | .NET 8 Windows (WinForms tray + Windows Service support) |
| Screen Capture | Windows DXGI Desktop Duplication API (`SharpDX`) + GDI fallback |
| Hardware Fingerprint | WMI (`System.Management`) - CPU + Motherboard + MAC |
| Database & Hosting | PostgreSQL + Render |
| Release Protection | Compile-time XOR byte obfuscation + `Obfuscar` (Release builds) |

---

## Developer Setup

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
- Windows 10 / 11 (x64)
- Render account (Web Service + PostgreSQL)

### First-Time Setup
1. Clone the repository and copy `.env.sample` to `.env`:
   ```powershell
   Copy-Item .env.sample .env
   ```
2. Fill in your `RELAY_URL`, `RENDER_EXTERNAL_URL`, `Auth__SuperAdminToken`, `Auth__HostToken`, and `ConnectionStrings__Postgres` inside `.env`.
3. Build and publish `Viewer.exe`:
   ```powershell
   .\DevBuildViewer.bat
   ```
   Output: `dist\<today-date>\viewer\Viewer.exe` - log in as Super Admin (`Auth__SuperAdminToken`, leave License Key blank).
4. Test `Host.exe` locally:
   ```powershell
   .\DevBuildHost.bat
   ```
   Run `dist\<today-date>\host_dev\Host.exe`. Your machine will appear under **Nodes** in `Viewer.exe`. To stop it cleanly, run `.\KillHost.bat` (or click **`🛑 Stop Host`** in Viewer).

> For distributing to Sub-Admins/clients, double-click **`BuildHostForSubAdmin.bat`** - it outputs a ready-to-send folder with `Host.exe`, `Viewer.exe`, and a customized `README_FOR_SUBADMIN.txt`.

---

## Build Commands

```powershell
# Patch constants + build solution
.\build.ps1

# Publish standalone Viewer.exe to dist\<date>\viewer\
.\DevBuildViewer.bat

# Publish standalone dev Host.exe to dist\<date>\host_dev\
.\DevBuildHost.bat

# Build a Sub-Admin package (Host.exe + Viewer.exe + README_FOR_SUBADMIN.txt)
.\BuildHostForSubAdmin.bat

# Build Lightweight (~2.7 MB) MSI & Web Setup (local dev or Sub-Admin)
.\DevBuildMsiHost.bat
.\BuildMsiForSubAdmin.bat

# Backup / Restore PostgreSQL database (for Render DB rotation)
.\DbBackup.ps1
.\DbRestore.ps1
```

After every publish, `build.ps1` prints the **SHA-256 hash** of the output EXE for your Render auto-update environment variables (`HOST_EXE_SHA256` / `VIEWER_EXE_SHA256`).

---

## Security Design

| Secret / Layer | Where It Lives | How It Is Protected |
|----------------|----------------|---------------------|
| **Relay URL** | `HostConstants.cs`, `ViewerConstants.cs` | Compile-time 32-byte XOR obfuscation + `Obfuscar` string hiding |
| **Per-Tenant Host Token** | `HostConstants.cs` (compiled into `Host.exe` only) | Scoped to one tenant only (fails closed with zero global fallback); never compiled into `Viewer.exe` |
| **License Key (Raw)** | Relay PostgreSQL DB only | Never written to client disk; `Host.exe` only carries its SHA-256 hash; cross-checked on Sub-Admin login |
| **Super Admin Token** | `.env` (gitignored) + Render Env only | Never compiled into any EXE; verified with constant-time `FixedTimeEquals` |
| **Auto-Update Binaries** | GitHub Releases + Render Env | Requires `https://` + mandatory 64-hex SHA-256 hash verification, env-var safe swap paths, self-hash loop guard, post-login `AdminToken` manifest auth for Viewer, and `UpdatedExeHash` Registry persistence so auto-updated Hosts keep their original Sub-Admin tenant across reboots |
| **Rate Limiting, DDoS & Audit Trail** | `RelayServer` & `Shared` | Bounded 10k-IP rate limiter (15 conn/IP/min, 5 auth failures -> 10-min ban), 10s pre-auth frame timeout, 50 concurrent pre-auth handshake cap (`503`), optional Cloudflare `EDGE_PROXY_SECRET` (`403` direct-bypass guard), strict 32 MB `MaxFrameBytes`, atomic per-tenant seat registration locks, and append-only PostgreSQL `AuditLogs` |
| **Consented Access Boundaries** | Host desktop + tray + `RelayServer` | Remote Desktop (`VIEW_ONLY` / `VIEW_AND_CONTROL`), TCP Tunnels, Side-by-Side Web Workspace (loopback-only CDP, isolated profile, download/permission/popup hardening, 4-hour expiry), Camera, and Microphone each enforce explicit local interactive approval (never bypassed by silent/unattended/Windows Service modes), active Host visibility, and instant local revocation |

---

## Operations & Deployment

- For complete day-to-day operations (no coding required), see **[SUPERADMIN_GUIDE.md](SUPERADMIN_GUIDE.md)**.
- Deploying Relay Server updates to Render:
  ```powershell
  git add .
  git commit -m "your message"
  git push origin main
  ```
  Render auto-redeploys on push and applies idempotent PostgreSQL schema migrations automatically on startup.
