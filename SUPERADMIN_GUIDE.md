# RemoteAdminTool - Super Admin Operations Guide

This guide tells you exactly what to do, step by step, with no coding required.
Keep it open whenever you are operating the software.

---

## Platform Capabilities & Feature Showcase (At a Glance)

Use this section when pitching, demoing, or explaining what **RemoteAdminTool** does to clients and Sub-Admins.

### 1. Multi-Tenant SaaS RMM Architecture (FleetDeck-Style)
- **Super Admin (Platform Owner)**: Global visibility over **all Sub-Admins** and **every Host machine** across the entire platform. Can create Sub-Admins, set subscription **Seat Limits (`MaxHosts`)**, **Rotate Admin Tokens** in 1 click, **Suspend/Kick** unpaid Sub-Admins instantly, and **Take Over / Hide** individual nodes away from a Sub-Admin (exclusively visible to Super Admin, with 1-click **Restore** anytime and zero `Host.exe` rebuild).
- **Sub-Admins (Your Paying Clients)**: Each Sub-Admin logs into `Viewer.exe` with their own `AdminToken` and sees **only their own visible Host machines** (100% isolated from other Sub-Admins and Super-Admin-only nodes).
- **NAT-Traversing Cloud Relay**: Hosts and Viewers connect outbound over encrypted WebSockets (`wss://`) through your 24/7 cloud Relay Server. Zero port-forwarding or firewall setup is ever needed on client networks.

### 2. Zero-Friction Single-File Deployment & Watchdog Persistence
- **Just Two Standalone EXEs (`Host.exe` & `Viewer.exe`)**:
  - **`Host.exe`** is a 100% self-contained single-file executable (~60% compressed, no `.NET` install required on the target PC, and **zero** extra `.key`, `.token`, or `.json` files needed).
  - Sub-Admins can rename `Host.exe` to anything (e.g. `zoom.exe`, `support.exe`), upload that single `.exe` to a website, or copy it via USB.
  - **Automatic `C:\Program Files` Installation & Auto-Replace**: When run from `Downloads` or `Desktop`, `Host.exe` cleanly stops and replaces any already-running older `Host.exe` (even renamed EXEs), installs itself into `C:\Program Files\RemoteAdminHost\Host.exe`, and launches the updated agent automatically - no manual kill step required! The downloaded file in `Downloads` can be safely deleted immediately.
  - **Default Administrator Elevation (`requireAdministrator`)**: Launches with full Administrator privileges out of the box so all terminal commands, scripts, and system services have unrestricted elevated access.
  - **Zero Disk Logging**: Never creates a `logs/` directory or junk files on disk, ensuring 100% clean operations.
  - **Low-Memory Optimization for 2 GB VMs**: Built with .NET 8 DATAS low-memory GC, buffer reuse (eliminating 83 MB/s memory churn), and working-set trimming (`EmptyWorkingSet`) when idle or switching tabs.
  - **Watchdog & Reboot Auto-Start Persistence**: Automatically registers a SID-bound Windows Task Scheduler 1.2 task (`RemoteAdminHost`, with 5-second logon delay, CLI fallback, and battery-safe `<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>`). If `Host.exe` is closed in Task Manager, crashes, or the PC reboots, it automatically recovers and reconnects with full Administrator rights (while `--watchdog` checks never interrupt an active session).
  - **Permanent Stop Command**: Both Super Admin and Sub-Admins can decommission or permanently stop a host in 1 click using the **`🛑 Stop Host`** button or the `stop-host` terminal command, cleanly removing the watchdog task.

### 3. Persistent Managed Nodes List, Super Admin Controls & Pagination
- Every machine that registers under a tenant is permanently saved in PostgreSQL and stays visible in the **Managed Nodes** sidebar even when powered off:
  - 🔵 **`Connected`**: Currently in an active remote session.
  - 🟡 **`Disconnected`**: Session was ended by the admin (`End Session`); the Host remains online and ready to reconnect in 1 click.
  - 🟢 **`Online`**: Host PC is online on the Relay and idle/ready.
  - 🔴 **`Offline`**: Host PC is turned off or offline (displays `Last seen <date/time>`).
- **Tenant Ownership Badge (Super Admin)**: Every node card displays which Sub-Admin tenant owns it (`🏢 <Sub-Admin Name>`), or `🔒 Super Admin Only (<Sub-Admin Name>)` when taken over. On the **Tenants** tab, click **`Nodes`** next to any Sub-Admin to jump straight to that Sub-Admin's filtered nodes.
- **Take Over / Restore (Super Admin Only)**: Click **`Take Over`** on any Sub-Admin's node to immediately remove it from that Sub-Admin's Viewer (and terminate any active Sub-Admin session on it). Only you (Super Admin) see and control it - click **`Restore to Sub-Admin`** anytime to make it visible to them again. Persisted in PostgreSQL; no `Host.exe` rebuild needed.
- **Hide / Show From My Sight (Super Admin Only)**: Click **`👁 Hide`** on any node card to tuck it out of sight in your own Viewer without affecting Sub-Admins (persisted locally). Use the **`Show All Hidden (N)`** button or the **`👁 Hidden From My Sight`** filter dropdown to restore all or selectively unhide individual nodes.
- **Search & Pagination (Super Admin & Sub-Admins)**: Both the **Nodes** tab and **Tenants** tab include live search, a page-size selector (`10`, `25`, `50`, or `All`), and `◀ / ▶` page controls so large fleets stay fast and organized.

### 4. Remote Administration Tools (Inside a Session)
- **Live Desktop Screen & Remote Control (`Screen` Tab)**:
  - Real-time 15 FPS adaptive JPEG screen capture with multi-monitor selector.
  - **Watch-Only by Default**: Viewing a remote screen will not hijack the user's cursor or flood the connection with mouse events.
  - **`Control Input` Toggle**: Check the box in the toolbar to enable full interactive mouse clicks, mouse wheel, and keystrokes.
  - **Smart Bandwidth Conservation**: The screen capture loop pauses automatically when you switch to Terminal, Files, Device, or Monitor tabs, dedicating 100% bandwidth to your active task.
- **Direct-Typing Interactive Terminal (`PowerShell` & `CMD`)**:
  - Type commands directly inline at the `PS>` or `CMD>` prompt (just like a native terminal) with `Up`/`Down` command history and `cls`/`clear` support.
  - Runs with full **`🛡️ ADMINISTRATOR`** privileges out of the box.
  - Run `.exe`, `.bat`, `.ps1`, `.vbs` scripts, `Get-ChildItem`, service management, registry edits, or networking tools.
- **Full Remote File Explorer (`Files` Tab)**:
  - Quick Access bar (`All Drives`, `C:\`, `Desktop`, `Downloads`, `Documents`, `Temp`) + clickable path bar and file type icons.
  - **Upload** files from Admin PC to Host, **Download** files from Host to Admin PC, and **Delete** files/folders on the Host.
- **Hardware & OS Inventory (`Device` Tab)**:
  - Instant summary of Hostname, Domain\Username, Windows Version & Build, Timezone, Uptime, CPU model & core count, total RAM, System Drive capacity/free space, and all local IP addresses.
- **Live Performance & Process Manager (`Monitor` Tab)**:
  - Real-time streaming of CPU usage (overall + per-core), RAM usage, Disk Read/Write MB/s, Network Sent/Received MB/s, per-volume storage bars, and **Top Running Processes** with a **Terminate Process (`Kill PID`)** button.
  - Deep hardware inventory (Motherboard, BIOS, physical RAM sticks, GPU, physical disks, and network adapters).
- **Consented Live Camera & Instant Snapshot (`Camera` Tab)**:
  - Discovers attached Windows webcams and supported resolutions/formats via built-in Windows DirectShow (with automatic `RGB24` fallback across HP, Dell, Lenovo, Surface, and USB webcams).
  - **Strict Local User Consent**: Clicking **`Start Stream`** displays a clear local approval prompt on the Host desktop (never bypassed by unattended settings, and denied in headless Windows Service mode). While active, the Host tray shows a visible indicator with a local **`Stop Camera Access`** kill-switch.
  - **Instant `Save Snapshot`**: While live streaming, click **`Save Snapshot`** to instantly freeze and save the current live frame as a `.jpg` file on your PC (zero network lag or timeout).
  - **Clean `Stop` → `Start` Cycle**: Clicking **`Stop`** cleanly releases the camera and revokes authorization without disconnecting the session; clicking **`Start Stream`** again immediately requests fresh local approval.
- **Consented Live Microphone (`Microphone` Tab)**:
  - Zero-dependency Windows `winmm.dll` 16 kHz / 16-bit mono PCM streaming (~32 KB/s) with live RMS **Audio Level Meter**, **Mute**, **Volume (`0-100%`)**, and **Save-As `.wav` Recording** (prompts for your chosen folder and filename before recording starts).
  - **Strict Local Approval & Tray Kill-Switch**: Always prompts the local Host user on the interactive desktop (defaults to **No**, never bypassed by silent/unattended/service mode), shows `MICROPHONE ACTIVE - remote viewer authorized` in the Host tray with **`Stop microphone streaming`**, and revokes consent immediately when stopping or leaving the tab.
- **Consent-Based Remote Desktop / VNC (`Remote Desktop` Tab)**:
  - Dedicated dual-mode remote support session with explicit local approval on the Host: **`VIEW ONLY`** (watch desktop; Host strictly rejects all mouse/keyboard input) or **`VIEW & CONTROL`** (interactive mouse + keyboard control).
  - **Full Screen or Single-Window Share**: The Host user can share their entire desktop OR pick a single open application window (keeping the rest of their screen private, with remote input clamped strictly inside that window).
  - **Escalation & Instant Downgrade/Revoke**: Upgrading from `VIEW ONLY` to `VIEW & CONTROL` triggers a fresh local approval prompt on the Host. While active, a sleek top-center Host banner lets the local user click **`Switch to View Only`** or **`Stop Remote Desktop`** at any time (and automatically releases any held keys/mouse buttons).
  - **GPU Dirty-Region Streaming**: Uses DXGI Desktop Duplication dirty rectangles + bounded 1-slot frame delivery for responsive, low-bandwidth updates.
- **Consented TCP Tunnels (`Tunnels` Tab - Web & Multi-Session RDP)**:
  - Forward any TCP port on the Host's network to `127.0.0.1:<localPort>` on your Admin PC over the encrypted Relay - with explicit local Host approval showing your operator name and exact `TargetHost:TargetPort`.
  - **Web / Intranet Browsing (`🌐 Open Browser`)**: Open local web apps, routers (`192.168.1.1:80`), or internal admin portals right in **your own browser** without touching the Host user's screen, mouse, or keyboard.
  - **Multi-Session RDP / VM (`🖥️ Launch RDP`)**: Forward port `3389` to a Windows Server Multi-Session Host or Hyper-V VM on the Host's network and launch Windows Remote Desktop (`mstsc.exe`) in 1 click for an independent desktop session *(note: connecting RDP to a single-session Windows 10/11 Pro PC locks the local user's screen)*.
  - **Strict Loopback & Local Revocation**: Listeners bind only to `127.0.0.1` on the Viewer PC, show live active connections/KB counters or target errors, and can be cut anytime via **`Stop Active Tunnels`** in the Host system tray.
- **Consented Side-by-Side Web Workspace (`Web Workspace` Tab - Independent Co-Browsing)**:
  - Launches a **visible, resizable browser window** (powered by Windows' pre-installed Microsoft Edge or Chrome over loopback `127.0.0.1` DevTools Protocol - zero extra size added to `Host.exe`) on the right half of the Host screen after explicit local approval.
  - **100% Independent Input (Zero Cursor/Focus Stealing)**: All Viewer clicks, scrolling, navigation, and typing go straight into the browser engine (`Input.dispatchMouseEvent` / `Input.dispatchKeyEvent` / `Input.insertText`) instead of Windows `SendInput` - the local Host user keeps moving their mouse and typing normally in other apps while watching live side-by-side.
  - **Live Viewer Visualizer**: Displays the interactive browser stream directly inside the **`Web Workspace`** tab (with live hover cursor dot, address bar, `Back`/`Forward`/`Reload`, `Clear Data`, `Stop Workspace`, and resolution/FPS readout via hybrid Screencast + `Page.captureScreenshot` fallback).
  - **Isolated Persistent Profile & Hardening**: Uses its own dedicated folder (`%LocalAppData%\RemoteAdminTool\WebWorkspaceProfile`) so it never touches the Host user's personal Chrome/Edge cookies or passwords, while retaining workspace-specific logins across sessions until **`Clear Data`** is clicked. Includes a visible top-right Host control strip (**`Pause Input`** / **`Stop & Close`**), tray kill-switch (**`Stop Active Web Workspace`**), 4-hour consent auto-expiry, download blocking, permission prompt denial, and same-window popup containment.

### 5. Enterprise Security & Silent Auto-Updates
- **Compile-Time Byte Obfuscation**: Every build encrypts `RelayUrl`, `LicenseKeyHash`, and `HostToken` with a random 32-byte XOR key so no plaintext URLs or tokens appear in `strings` or decompilers.
- **Hardware Fingerprinting (`MachineId`)**: Derived from CPU ID + Motherboard Serial + MAC Address so seat limits cannot be bypassed by copying files.
- **Zero-Touch Silent Auto-Updates**: When you release a new `Host.exe` or `Viewer.exe` on GitHub Releases and update Render, every Host and Viewer across every Sub-Admin verifies the `SHA-256` hash, downloads the update, swaps the binary, and restarts silently - while preserving each machine's original Sub-Admin tenant identity.

---

## Before You Start - One-Time Setup

Do this once before anything else.

### 1. Publish Viewer.exe (your admin app)

Open a PowerShell terminal in `C:\c#-projects\RemoteAdminTool\` and run:
```powershell
.\build.ps1 -PublishViewer
```
This produces `dist\<today-date>\viewer\Viewer.exe`. This is the app you will use every day.

> Run this again any time you update your code and want the latest version.

### 2. Make sure the relay is running

Your relay lives on Render and is always on. Check it is live by visiting:
```
https://your-relay-app.onrender.com
```
You should see a response (even just `RemoteAdminTool relay running`). If Render shows the service as "Suspended", resume it from the Render dashboard.

---

## What You Have

Four components, three audiences:

| Component | Who uses it | What it does |
|-----------|-------------|--------------|
| **Viewer.exe** (RemoteAdmin) | You (super admin) AND every sub-admin | The control panel. Log in with your token to manage everything. Sub-admins log in with their token to see their own machines. |
| **Host.exe** (100% Standalone Single-File EXE) | End users (PCs being remotely controlled) | `Host.exe` runs silently in the system tray. The sub-admin's hashed license key and auth token are **compiled directly inside `Host.exe`** (and cached in Registry on first run for auto-updates) - **no extra `.key`, `.token`, or `.json` files needed!** |
| **Relay Server** | Nobody touches this | Runs on Render 24/7. Connects everything together. |
| **.env** | You only | Your local secrets file. Never share or commit this. |

---

## Part 1: Your Daily App - Viewer.exe

### Opening it

Double-click **Viewer.exe** from `dist\<today-date>\viewer\Viewer.exe`.
To (re)publish it: `.\build.ps1 -PublishViewer`

### Logging in as Super Admin

1. In the **Admin Token** field, paste your super admin token (from `.env` → `Auth__SuperAdminToken`)
2. Leave **License Key** completely blank
3. Click **Connect to Relay**
4. You are now connected - the **Tenants** tab appears. Sub-admins do NOT see this tab.

### Logging out

Click the red **Logout** button in the top-left bar at any time to disconnect cleanly.

### What you can do once connected

- **Nodes tab** - Every host machine from every sub-admin currently online
- **Tenants tab** - Manage sub-admins (create, view credentials, suspend, resume)
- **Click any node** - Start a remote session instantly

### Remote session tabs

| Tab | What it shows |
|-----|---------------|
| **Screen** | Real-time **15 FPS adaptive JPEG** remote screen streaming with multi-monitor selector. Default is **Watch-Only** (so mouse movement does not interfere with the remote user). Check the **`Control Input`** checkbox in the toolbar whenever you want to send clicks, mouse wheel, and keystrokes. Screen streaming automatically pauses when navigating to other tabs to dedicate 100% bandwidth. |
| **Terminal** | Direct-typing interactive **PowerShell** or **CMD** console. Runs with full **`🛡️ ADMINISTRATOR`** privileges out of the box. Type directly at the inline `PS>` / `CMD>` prompt, use Up/Down arrows for command history, or type `stop-host` to permanently stop the host. |
| **Files** | Full File Explorer for the remote machine. Includes Quick Access buttons (`All Drives`, `C:\`, `Desktop`, `Downloads`, `Documents`, `Temp`), clickable breadcrumb path bar, and buttons to **Upload**, **Download**, and **Delete** files. |
| **Device** | Machine info - CPU, RAM, OS version, uptime, IP addresses, disk space. Loaded automatically when a session starts. |
| **Monitor** | Live CPU, RAM, disk, network stats and top running processes with a **`Kill PID`** button. |
| **Camera** | Consented live webcam preview (`Start Stream`, `Stop`, instant `Save Snapshot` to `.jpg`). Requires explicit local user approval on the Host each time a stream starts, with an active tray indicator and local stop button on the Host. |
| **Remote Desktop** | Dual-mode consented VNC (`VIEW ONLY` / `VIEW & CONTROL`, upgrade escalation, Full Screen or Single-Window share). Displays a visible top Host banner with **`Switch to View Only`** and **`Stop Remote Desktop`**. |
| **Tunnels** | Consented TCP port forwarding (`127.0.0.1` loopback-only) with 1-click **`Open Browser`** (for LAN/local web portals) and **`Launch RDP`** (for Windows Server Multi-Session / VM desktops) without disturbing the logged-in Host user. |
| **Web Workspace** | Consented visible side-by-side browser window (Edge/Chrome via loopback CDP) with **100% independent mouse/keyboard input** (zero cursor/focus stealing from the Host user), live Viewer visualizer, isolated persistent profile, Host **`Pause Input`** / **`Stop & Close`** bar, and 4-hour auto-expiry. |
| **Microphone** | Consented live microphone listening (zero-dependency `winmm.dll` 16 kHz PCM) with live Audio Level Meter, Mute/Volume controls, and Save-As `.wav` recording. Always requires explicit local Host approval, shows `MICROPHONE ACTIVE` in the Host tray, and revokes authorization on Stop or leaving the tab. |

### Session Toolbar Controls

- **`☰` (Sidebar Toggle Button)**: Collapses or expands the left sidebar (Nodes / Tenants) in 1 click to give 100% of the screen width to the active session (also auto-collapses on tablet/iPad window widths).
- **`Control Input` (Checkbox)**: Unchecked by default (**Watch-Only mode** so your mouse movements never hijack the remote user's cursor). When checked, all mouse movements, left/right/middle clicks, scroll wheel, and keyboard typing on the **Screen** tab are sent directly to the remote PC.
- **`End Session` (Button)**: Closes the active session and returns to the dashboard. The remote host remains online in the background.
- **`🛑 Stop Host` (Button)**: Permanently terminates the remote `Host.exe`, deletes the watchdog auto-restart scheduled task, and removes auto-start on boot. Displays a confirmation prompt before executing. Available to both Super Admin and Sub-Admins.

### Connection Reliability & Resilience
- **Connecting Screen (`Cancel` + 12-Second Timeout)**: If a Host goes offline right as you click it, the Relay immediately notifies `Viewer.exe` so the node flips to **Offline (Red)** instead of hanging. If a Host fails to respond within **12 seconds**, `Viewer.exe` cancels automatically and refreshes the node list (or click **`Cancel`** anytime).
- **Host Crash Resilience**: `Host.exe` catches transient WinForms UI and background task exceptions so they never silently kill the agent process.

---

## Part 2: Local Testing & Development (Testing Host on Your PC First)

Before building and distributing `Host.exe` to real sub-admins, you can run and test everything locally on your development machine.

### How it works
- The relay routes all hosts by tenant license keys.
- **The Super Admin has global visibility**: you can see and remotely control all hosts across all tenants in your **Nodes** tab.
- To test locally without affecting real clients, you simply create a dedicated local test tenant (e.g., `Local Dev`). Once your local Host connects with that test tenant's keys, your PC immediately shows up in your Super Admin Viewer, ready for live testing.

---

### Step 1 - Log into Viewer.exe as Super Admin
1. Open `dist\<today-date>\viewer\Viewer.exe` (or press **F5** on the Viewer project in Visual Studio).
2. In **Admin Token**, paste your `Auth__SuperAdminToken` from `.env`.
3. Leave **License Key** blank.
4. Click **Connect to Relay**.
5. The status turns green (`Connected (Super Admin)`) and the **Tenants** tab appears.

---

### Step 2 - Create a Local Dev/Test Tenant
*(You only need to do this once per database reset)*:
1. In `Viewer.exe`, click the **Tenants** tab.
2. Click **+ New**.
3. Enter:
   - **Name:** `Local Dev` (or `Internal Test`)
   - **Email:** `dev@local`
4. Click **Create Tenant**.
5. A credentials popup appears. Copy the **License Key** and the **Host Token**.
   *(If you already closed the popup, click **Details** next to `Local Dev` in the Tenants tab to copy them anytime).*

---

### Step 3 - Set up your Local Dev Keys
Open PowerShell in `C:\c#-projects\RemoteAdminTool\` and run:

```powershell
.\MakeDevHostKey.ps1 -LicenseKey "<pasted-license-key>" -HostToken "<pasted-host-token>"
```

What this does:
- Writes `host.key`, `host.token`, and metadata to `dist\<today-date>\host_dev\`.
- Also updates `Host\bin\Debug\net8.0-windows\` (for Visual Studio debugging).

---

### Step 4 - Run the Host locally
Choose either method:

* **Method A: Standalone EXE (Quick test)**
  Run `DevBuildHost.bat` (builds `Host.exe` directly into `dist\<today-date>\host_dev\Host.exe`), then run it.
* **Method B: Visual Studio (Debugging & breakpoints)**
  In Visual Studio, right-click the **Host** project → **Set as Startup Project**, then press **F5** or **Ctrl+F5**.

> The Host agent runs in the background and places a small icon in your Windows System Tray (near your clock).

---

### Step 5 - View and Control Your PC in the Viewer
1. Switch back to your open `Viewer.exe`.
2. Click the **Nodes** tab.
3. Your local machine (e.g. `DESKTOP-...`) will appear with a green **Online** indicator and `Tenant: Local Dev`.
4. Click on the node card to launch the session:
   - **Screen Tab:** View your screen and test mouse/keyboard inputs.
   - **Terminal Tab:** Test interactive PowerShell and CMD shell commands.
   - **Files Tab:** Browse your local directories, test file upload, download, and delete.
   - **Device Tab:** Verify hardware specs, IP addresses, and uptime.
   - **Monitor Tab:** View live CPU, RAM, and process stats.
   - **Camera Tab:** Click **Refresh** to list cameras, **Start Stream** to test the local Host consent prompt and live preview, **Save Snapshot** to save a `.jpg`, and **Stop** to release the camera cleanly.
   - **Web Workspace Tab:** Enter a URL (e.g. `https://www.google.com`), click **Launch Workspace**, approve on the Host prompt, and test clicking, scrolling, and typing directly inside the **`Web Workspace`** visualizer while typing locally in Notepad to confirm zero cursor/focus interference.
   - **Microphone Tab:** Select a microphone, click **Start Listen**, approve the local Host prompt, verify live audio playback + Level Meter + Volume/Mute, and test **Record .wav** (choose save location -> record -> stop -> play the saved `.wav` file).

---

### Step 6 - Making Code Changes & Retesting (Fast Iteration Loop)
When you modify code in `Host`:
1. Double-click `KillHost.bat` to stop any currently running Host process.
2. Double-click `DevBuildHost.bat` (or rebuild in Visual Studio). It compiles your new changes while preserving your dev keys in `dist\<today-date>\host_dev\`.
3. Start `dist\<today-date>\host_dev\Host.exe` (or press F5 in Visual Studio).
4. Reconnect from Viewer.

When you modify code in `Viewer`:
1. Close the running Viewer.
2. Rebuild via Visual Studio or run `.\build.ps1 -PublishViewer`.
3. Reopen `dist\<today-date>\viewer\Viewer.exe`.

---

## Part 3: Adding a New Sub-Admin

Do this whenever a new sub-admin joins your platform.

### Step 1 - Create the tenant in the Viewer

1. Open Viewer.exe and log in as super admin
2. Click the **Tenants** tab
3. Click **+ New**
4. Type the sub-admin's **Display Name**, **Admin Email**, and **Max Allowed Hosts (Seat Limit)** (defaults to `25`, or enter `0` for unlimited) → click **Create Tenant**
5. The new sub-admin appears in your **Tenants** list immediately, and the credentials dialog opens - **do not close it yet**

### Step 2 - Copy the credentials

The dialog shows four values. Copy them now:

| Field | Copy it to... |
|-------|--------------|
| **License Key** | Paste into Notepad - you'll need it in Step 3 |
| **Host Token** | Paste into Notepad - you'll also need it in Step 3 |
| **Admin Token** | Save this to give to the sub-admin |
| **Tenant ID** | Reference only - not needed for normal operations |

> You can get these again at any time: Tenants tab → **Details** next to the sub-admin.

### Step 3 - Build Host.exe for this sub-admin

1. Go to your project folder: `C:\c#-projects\RemoteAdminTool\`
2. Double-click **BuildHostForSubAdmin.bat**
3. Type the **Sub-Admin / Company Name** (e.g. `AcmeCorp`) → press **Enter**
4. Paste the **License Key** → press **Enter**
5. Paste the **Host Token** → press **Enter**
6. Wait about 1 minute while it builds
7. When done, the script prints a **SHA-256 hash** - copy it! (you need it in Step 4)

Output files (in `dist\<today-date>\subadmin_<Name>_<KeyPrefix>\`):
```
AcmeCorp_Host_Package.zip  <- ready-to-share ZIP containing ONLY Host.exe and Viewer.exe!
Host.exe                   <- 100% standalone single-file Host agent (credentials compiled inside)
Viewer.exe                 <- 100% standalone single-file Admin Viewer (copied in automatically)
README_FOR_SUBADMIN.txt    <- reference info for you
```

> `Host.exe` is now a **single standalone EXE** with the sub-admin's hashed license key and token compiled directly inside it. No `host.key`, `host.token`, or `appsettings.json` files need to be distributed! On first run, `Host.exe` also saves its tenant identity to `HKCU\Software\RemoteAdminTool\Host` so future universal auto-updates from GitHub Releases always keep the machine's original sub-admin tenant.

### Step 4 - Update Render with the SHA-256 hash

> **When to do this:**
> - **Adding your FIRST sub-admin** → YES, do this now
> - **Adding more sub-admins later** → SKIP - the hash doesn't change (same Host.exe)
> - **Publishing a new version of Host.exe** → YES, update the hash (Part 7)

1. Go to [render.com](https://render.com) -> your relay web service -> **Environment** tab
2. Add/update:
   ```
   HOST_EXE_SHA256 = <paste the hash the script just printed>
   ```
3. Click **Save Changes** - Render redeploys (~2 min)

> **Not using auto-update yet?** If `HOST_DOWNLOAD_URL` is blank in Render, skip this entirely - clients won't check for updates. Come back to it when you set up GitHub Releases (Part 7).

### Step 5 - What to send the sub-admin

Send the sub-admin the ZIP file (or folder) from `dist\<today-date>\subadmin_<Name>_<KeyPrefix>\`:

| What | Where to find it | Purpose |
|------|-----------------|---------|
| **Host Package (ZIP)** | `dist\<date>\subadmin_...\<Name>_Host_Package.zip` | Complete ready-to-send package (or send the individual files) |
| **Admin Token** | From the credentials dialog (Step 2) | They paste this into Viewer.exe to log in |
| **Viewer.exe** | `dist\<date>\viewer\Viewer.exe` | Same app you use - works for sub-admins too |

> **Critical:** `Host.exe`, `host.key`, and `host.token` must always be in the same folder on every end-user machine. If either file is missing, `Host.exe` will exit immediately with an error.

> **Good news on auto-update:** Because `Host.exe` is now a generic binary (no token compiled in), all sub-admins share the same EXE. One `HOST_EXE_SHA256` in Render covers everyone. Only `host.key` and `host.token` are tenant-specific and they are NEVER replaced by auto-update.

---

## Part 4: What Sub-Admins Do

Tell your sub-admin exactly this:

### To log into Viewer.exe

1. Open Viewer.exe
2. Paste your **Admin Token** in the Admin Token field
3. Leave **License Key** blank
4. Click **Connect to Relay**
5. The Nodes tab shows all your machines
6. To disconnect, click the **Logout** button

### To install Host.exe on a PC

1. Copy **just `Host.exe`** (one single file!) to the target PC - or host `Host.exe` (even renamed, e.g. `zoom.exe`) on a download link.
2. Double-click **Host.exe** - it automatically stops and replaces any older running Host on the PC, installs itself into `C:\Program Files\RemoteAdminHost\Host.exe`, and launches the installed service silently into the system tray with full Administrator privileges.
3. **Safe Downloads Cleanup**: You can immediately delete the downloaded `Host.exe` file from `Downloads` (or run `rmdir /s` / `del`) - the running service in `C:\Program Files` is completely independent!
4. **Zero File Logs on Disk**: `Host.exe` writes zero log files or folders to disk, keeping client systems 100% clean.
5. **Watchdog Auto-Restart Persistence**: On first launch, `Host.exe` automatically registers a Windows Scheduled Task (`RemoteAdminHost`) configured with `<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>`. If `Host.exe` is closed in Task Manager, killed, or crashes, Windows automatically relaunches it within **~5 seconds** as Administrator. It also starts automatically when the PC boots.
6. **To Permanently Stop or Uninstall Host**:
   - In Viewer: Click **`🛑 Stop Host`** in the session toolbar and confirm.
   - In Terminal: Type `stop-host` and press Enter.
   - On the machine locally: Run `Host.exe --stop` in PowerShell.
   Any of these will delete the watchdog scheduled task, remove startup auto-run, and terminate the Host process permanently.

### To connect to a machine

1. Log into Viewer.exe
2. The machine appears in the Nodes list (Host.exe must be running on it)
3. Click the machine → the remote session connects silently and immediately (unattended mode by default - no popup is shown on the remote PC).

---

## Part 5: Viewing Credentials, Rotating Tokens & Changing Seat Limits

If you need to view credentials, revoke/rotate a leaked Admin Token, or upgrade/downgrade a sub-admin's Max Hosts seat limit:

1. Open Viewer.exe → log in as super admin
2. Click **Tenants** tab
3. Click **Details** next to the sub-admin
4. Inside the **Credentials** dialog:
   - **Copy Buttons**: Copy `Tenant ID`, `License Key`, `Admin Token`, or `Host Token` at any time.
   - **🔄 Rotate (next to Admin Token)**: Immediately invalidates the sub-admin's old `Admin Token`, kicks out any currently logged-in `Viewer.exe` using the old token, and generates a brand-new `Admin Token` (without affecting any of their deployed `Host.exe` machines!).
   - **💾 Save Limit (next to Max Allowed Hosts)**: Change the sub-admin's maximum allowed host machines (`0` = unlimited, or any number like `10`, `25`, `100`) and click **Save Limit** to apply immediately.

### Fair Seat Counting & Over-Limit Register-and-Hold
- **Fair Active Seat Count**: Only nodes currently assigned to the Sub-Admin count toward their `MaxHosts` limit. If you (the Super Admin) **Take Over** / hide a node from a Sub-Admin, that seat is freed immediately for their next machine.
- **Over-Limit Register-and-Hold (Up to 25 Waiting PCs per Tenant)**: If a Sub-Admin installs Host on more PCs than their `MaxHosts` allows, the extra PCs still register safely with the Relay in holding (`PendingSeatUpgrade`) instead of failing silently:
  - **Super Admin View**: Waiting nodes appear under your **Nodes** list with an **`Over Seat Limit`** badge/filter (fully visible & controllable by you), and the **Tenants** tab displays **`(+N waiting)`** next to their seat count.
  - **Sub-Admin View**: Sub-Admins see a live **Seat Limit Banner** at the top of their Nodes sidebar (`Seats: X / Y` plus how many machines are waiting for a seat upgrade, prompting them to contact their Super Admin).
  - **Automatic FIFO Promotion**: The instant you raise the Sub-Admin's `MaxHosts` limit (or take over one of their existing nodes), waiting PCs are automatically promoted in first-in, first-out order and appear live in the Sub-Admin's Viewer with zero reinstall required.

---

## Part 6: Suspending / Resuming a Sub-Admin

- **Suspend** - immediately kicks the Sub-Admin out of their open `Viewer.exe` (and terminates any active session they are running), blocks them from logging back into `Viewer.exe` (`Rejected: Tenant is suspended`), **while keeping all of their deployed Host machines online and controllable by YOU (the Super Admin)**
- **Resume** - re-activates their `Viewer.exe` login immediately

1. Tenants tab → find the sub-admin
2. Click **Suspend** or **Resume**

---

## Part 7: Pushing Updates to Host.exe (Auto-Update)

When you release a new version of `Host.exe`, **every existing Host across every Sub-Admin updates itself automatically and silently** - you never have to reshare `Host.exe` or `.zip` packages with anyone.

### How auto-update works (Startup + Live Background Check)

`Host.exe` checks your relay at `/api/version` in **three ways**:
1. **On every startup / PC boot**
2. **Immediately when reconnecting after a Render redeploy** (so as soon as you save the new version variables in Render and Render finishes redeploying, every online `Host.exe` reconnects, detects the update, downloads it, and restarts itself within seconds!)
3. **Every 30 minutes in the background** while idle (not in an active remote session)

The relay returns three fields from `/api/version` (authenticated using either the global token or any Sub-Admin's per-tenant `host.token`):

| Field | Render env var | What it means |
|-------|---------------|---------------|
| `host` | `HOST_VERSION` | The latest version number (e.g. `1.0.1`) |
| `hostUrl` | `HOST_DOWNLOAD_URL` | The direct download link to the new `Host.exe` |
| `hostSha256` | `HOST_EXE_SHA256` | SHA-256 fingerprint of that EXE |

If `HOST_VERSION` on Render is higher than the running `Host.exe`'s compiled version (`1.0.0` -> `1.0.1`), `Host.exe` downloads the new binary from `HOST_DOWNLOAD_URL`, verifies its SHA-256 hash matches `HOST_EXE_SHA256`, swaps `Host.exe` on disk using a retry loop, and relaunches silently.

> **Important:** `host.key` and `host.token` on each client machine are **NEVER** touched or overwritten during auto-update. Every machine across every Sub-Admin downloads the exact same generic `Host.exe` and keeps its own tenant credentials.

---

### Step 1 - Bump the version

Open `.env` and increase `HOST_VERSION`:
```ini
HOST_VERSION=1.0.1
```

Also bump it in Render later (Step 4). Both must match your new version.

---

### Step 2 - Build the new Host.exe

Run `BuildHostForSubAdmin.bat` with **any** existing tenant's credentials. Or use build.ps1 directly:
```powershell
.\build.ps1 -PublishHostForTenant <LicenseKey> -HostToken <HostToken>
```
This produces `dist\<today-date>\subadmin_<KeyPrefix>\Host.exe`.

> For auto-update purposes, the new `Host.exe` works for **all tenants** once downloaded - the new binary re-reads `host.key` from disk. You only need to build once.

At the end, the script prints:
```
Host.exe -> dist\<date>\subadmin_<KeyPrefix>\Host.exe

SHA-256 (paste into Render env var HOST_EXE_SHA256):
  a3f8c2d91e0b4c7f...  (64 hex characters)
```
**Copy this hash - you need it in Step 4.**

---

### Step 3 - Upload to GitHub Releases and get the download URL

The `HOST_DOWNLOAD_URL` is the **direct download link** to your `Host.exe` file on GitHub Releases. Here's how to get it:

1. Go to your GitHub repo → click **Releases** (right side of the page)
2. Click **Draft a new release**
3. Click **Choose a tag** → type `v1.0.1` → click **Create new tag: v1.0.1**
4. Give it a title (e.g. `v1.0.1 - Host update`)
5. Under **Attach binaries**, drag and drop `Host.exe` from `dist\<today-date>\subadmin_...`
6. Click **Publish release**
7. After publishing, find `Host.exe` listed under **Assets** → right-click it → **Copy link address**

The URL follows this exact pattern:
```
https://github.com/<your-username>/<your-repo>/releases/download/<tag>/<filename>
```

For example:
```
https://github.com/OjerIsaac/RemoteAdminTool/releases/download/v1.0.1/Host.exe
```

That link is your `HOST_DOWNLOAD_URL`. It is permanent - it never changes for that release.

> **Important:** Do NOT use the GitHub repo homepage URL or a commit URL. It must be the direct `/releases/download/` link.

---

### Step 4 - Update ALL four Render env vars (do all four together)

Go to [render.com](https://render.com) → your relay web service → **Environment** tab.

Update these four variables at the same time - they must all match each other:

```
HOST_VERSION      = 1.0.1
HOST_DOWNLOAD_URL = https://github.com/OjerIsaac/RemoteAdminTool/releases/download/v1.0.1/Host.exe
HOST_EXE_SHA256   = a3f8c2d91e0b4c7f...  ← from Step 2
```

Click **Save Changes** - Render redeploys automatically (~2 min).

> **Why must all three match?**  
> - If `HOST_VERSION` is old, clients won't think there's an update.  
> - If `HOST_DOWNLOAD_URL` points to the wrong file, clients download the wrong EXE.  
> - If `HOST_EXE_SHA256` is stale (from the previous build), clients reject the new download.

---

### Step 5 - Done

On next startup, every running `Host.exe` will:
1. Call `/api/version` (authenticated with its baked-in token)
2. See `HOST_VERSION` is higher than its own version
3. Download the file at `HOST_DOWNLOAD_URL`
4. Compute the SHA-256 of the downloaded file and compare to `HOST_EXE_SHA256`
5. If they match - replace itself and restart silently
6. If they don't match - abort, keep running old version, try again next startup

> **Note:** `host.key` is NEVER replaced during auto-update. Each machine keeps its original `host.key` forever.

---

### Download URL decision table

| When | What to do with `HOST_DOWNLOAD_URL` |
|------|---------------------------------|
| Haven't set up GitHub Releases yet | Leave blank - auto-update is disabled, no error |
| First time publishing a release | Paste the GitHub Releases link → also set `HOST_VERSION` and `HOST_EXE_SHA256` |
| New version released | Update the URL to the new release tag (e.g. `.../v1.0.2/Host.exe`) |
| URL is set but `HOST_VERSION` wasn't bumped | Clients won't download - they think they're already up to date |
| URL is set but `HOST_EXE_SHA256` is wrong | Clients download but reject the file - stays on old version |

---


## Part 8: Pushing Updates to Viewer.exe (Auto-Update)

When you ship a new Viewer (e.g. after adding new features like the Terminal, File Manager, Device tab etc.), every sub-admin's existing `Viewer.exe` downloads and installs it silently the next time they open it. They never have to do anything manually.

### How the Viewer auto-update works

Every time `Viewer.exe` starts, it hits `/api/version` on your relay and reads:

| Field | Render env var | What it means |
|-------|---------------|---------------|
| `viewer` | `VIEWER_VERSION` | The latest version number (e.g. `1.1.0`) |
| `viewerUrl` | `VIEWER_DOWNLOAD_URL` | The direct download link to the new `Viewer.exe` |
| `viewerSha256` | `VIEWER_EXE_SHA256` | SHA-256 fingerprint of that EXE |

If the relay version is higher than the compiled-in version, `Viewer.exe` downloads the file, checks its SHA-256, replaces itself on disk, and relaunches - all in the background.

---

### Step 1 - Bump the version in `.env`

Open `.env` and increase `VIEWER_VERSION`:
```ini
VIEWER_VERSION=1.1.0
```

Pick a number higher than what sub-admins currently have. If they have `1.0.0`, use `1.1.0`.

---

### Step 2 - Build the new Viewer.exe

Open PowerShell in `C:\c#-projects\RemoteAdminTool\` and run:
```powershell
.\build.ps1 -PublishViewer
```

This produces `dist\<today-date>\viewer\Viewer.exe` and prints at the end:
```
  SHA-256 (paste into Render env var VIEWER_EXE_SHA256):
  a3f8c2d91e0b4c7f...  (64 hex characters)
```

**Copy that hash immediately - you need it in Step 4.**

---

### Step 3 - Upload Viewer.exe to a GitHub Release

This is where sub-admins' machines download the update from. GitHub Releases is free and the links are permanent.

1. Go to your GitHub repo → click **Releases** on the right side of the page
2. Click **Draft a new release**
3. Click **Choose a tag** → type `v1.1.0` → click **Create new tag: v1.1.0**
4. Title: `v1.1.0 - Viewer update` (or whatever describes the changes)
5. Under the description box, drag and drop **`dist\<today-date>\viewer\Viewer.exe`** into the assets area
6. If you are also releasing a new Host.exe at the same time, drag **`Host.exe`** from `dist\<today-date>\subadmin_...` here too
7. Click **Publish release**
8. After publishing, scroll down to **Assets** → right-click **Viewer.exe** → **Copy link address**

The URL looks like this (permanent - never changes for this release):
```
https://github.com/OjerIsaac/RemoteAdminTool/releases/download/v1.1.0/Viewer.exe
```

> **Important:** You must use the `/releases/download/` link. Do NOT use the GitHub repo homepage URL or a commit URL - those don't work for direct downloads.

---

### Step 4 - Update three Render env vars

Go to [render.com](https://render.com) → your relay web service → **Environment** tab.

Set all three together - they must all match each other:

```
VIEWER_VERSION      = 1.1.0
VIEWER_DOWNLOAD_URL = https://github.com/OjerIsaac/RemoteAdminTool/releases/download/v1.1.0/Viewer.exe
VIEWER_EXE_SHA256   = <the 64-character hash from Step 2>
```

Click **Save Changes** - Render redeploys automatically (about 2 minutes).

> **Why all three together?**
> - If `VIEWER_VERSION` is old - clients think they are already up to date, skip the download
> - If `VIEWER_DOWNLOAD_URL` points to the wrong file - download fails silently
> - If `VIEWER_EXE_SHA256` is stale - clients download but reject the file, stay on old version

---

### Step 5 - Done

Next time any sub-admin launches their `Viewer.exe`:
1. It calls `/api/version` on your relay
2. Sees `VIEWER_VERSION` (`1.1.0`) is higher than its compiled version (`1.0.0`)
3. Downloads the file at `VIEWER_DOWNLOAD_URL`
4. Verifies the SHA-256 matches `VIEWER_EXE_SHA256`
5. If it matches - writes `Viewer.exe.new` to disk, launches a background PowerShell to swap it, exits
6. New Viewer launches automatically - sub-admin is now on the latest version
7. If hash does not match - silently aborts, keeps running old version, tries again next launch

**The sub-admin does nothing. They just open their app as normal.**

> **Note:** You only need to send them a new `Viewer.exe` manually the very first time. All updates after that are delivered silently through this mechanism.

---

### Viewer update decision table

| Situation | What to do with `VIEWER_DOWNLOAD_URL` |
|-----------|--------------------------------------|
| Sub-admins don't have Viewer.exe yet | Send them `dist\<date>\viewer\Viewer.exe` manually - first distribution only |
| You haven't set up GitHub Releases yet | Leave `VIEWER_DOWNLOAD_URL` blank - auto-update disabled, no error |
| First time setting up auto-update | Follow Steps 1-4 above exactly |
| New feature release | Bump version → build → upload to new release tag → update all 3 Render vars |
| `VIEWER_VERSION` not bumped | Sub-admins won't download - they think they're current |
| `VIEWER_EXE_SHA256` is wrong | Sub-admins download but reject the file - stays on old version |

---

## All Render Env Vars - Complete Reference

This is every variable the relay reads. Keep this as your master checklist.

### Always required (set once, rarely change)

| Variable | Example value | What it does |
|----------|--------------|------------- |
| `Auth__SuperAdminToken` | `f7941a09575e...` | Your super admin login token - keep secret |
| `Auth__HostToken` | `d6a6ac2563a8...` | Global host auth token - also compiled into Viewer |
| `DATABASE_URL` | `postgresql://...` | Auto-set by Render when you link a Postgres DB |
| `RELAY_URL` | `wss://your-relay-app.onrender.com/relay` | Used by build.ps1 to patch into client EXEs |

### Auto-update (update every time you publish a new EXE)

| Variable | When to update | What happens if wrong or blank |
|----------|---------------|-------------------------------|
| `HOST_VERSION` | Every Host.exe release | If stale - clients think they're up to date, skip download |
| `HOST_DOWNLOAD_URL` | Every Host.exe release | If blank - auto-update disabled (no error). If wrong URL - download fails silently |
| `HOST_EXE_SHA256` | Every Host.exe release | If stale - clients reject the download, stay on old version |
| `VIEWER_VERSION` | Every Viewer.exe release | Same as HOST_VERSION |
| `VIEWER_DOWNLOAD_URL` | Every Viewer.exe release | Same as HOST_DOWNLOAD_URL |
| `VIEWER_EXE_SHA256` | Every Viewer.exe release | Same as HOST_EXE_SHA256 |

### The download URL explained

The download URL is a **permanent direct link** to a specific file attached to a GitHub Release. It follows this pattern:

```
https://github.com/<username>/<repo>/releases/download/<tag>/<filename>
```

For your repo:
```
https://github.com/OjerIsaac/RemoteAdminTool/releases/download/v1.0.1/Host.exe
https://github.com/OjerIsaac/RemoteAdminTool/releases/download/v1.0.1/Viewer.exe
```

**How to get it:**
1. Go to GitHub → your repo → Releases
2. Click the release
3. Under **Assets** → right-click the file → **Copy link address**

> **The link is permanent.** Once a release is published, the URL never changes for that version. You only update the URL when you create a new release tag.

### What to update on Render for each type of change

| You did... | Update in Render |
|-----------|------------------|
| New Host.exe feature release | `HOST_VERSION` + `HOST_DOWNLOAD_URL` + `HOST_EXE_SHA256` |
| New Viewer.exe feature release | `VIEWER_VERSION` + `VIEWER_DOWNLOAD_URL` + `VIEWER_EXE_SHA256` |
| Both Host.exe and Viewer.exe released together | Update all 6 variables (`HOST_*` and `VIEWER_*`) |
| Relay server code only | Push to GitHub (`git push`) - Render auto-deploys |
| Created a new sub-admin (same code version) | Nothing on Render needs to change unless you also bumped `HOST_VERSION` |

---


## Part 9: The SHA-256 Hash - When to Update It

The SHA-256 hash is a fingerprint of your EXE file. Clients check it before installing any update - if the file doesn't match the hash you set in Render, they refuse to install it. This stops anyone tampering with the download.

### Simple rule

> **Every time you publish a new EXE → copy the hash → update Render. Same sitting, same step. Never skip it.**

### When does the hash change?

The hash changes **only when the binary changes** - i.e. every time you run `build.ps1 -PublishHostForTenant` or `build.ps1 -PublishViewer`. Two builds of the same source code produce different hashes because the compiler embeds timestamps.

### Decision table - should I update the hash right now?

| Situation | Do I update `HOST_EXE_SHA256`? |
|-----------|-------------------------------|
| I bumped `HOST_VERSION`, built a new `Host.exe`, and uploaded it to GitHub Releases | **YES** - copy the hash printed by `build.ps1` for that exact uploaded `Host.exe` and paste it into Render |
| I bumped `VIEWER_VERSION`, ran `build.ps1 -PublishViewer`, and uploaded `Viewer.exe` to GitHub Releases | **YES** - update `VIEWER_EXE_SHA256` in Render |
| I pushed relay server code only (`git push`) | **NO** - the EXE on GitHub Releases didn't change, hash stays the same |
| I created a new sub-admin (`BuildHostForSubAdmin.bat`) without releasing a new version on GitHub | **NO** - `HOST_EXE_SHA256` must always match the file currently hosted at `HOST_DOWNLOAD_URL` on GitHub Releases |
| I haven't set up auto-update yet (URL is blank) | **SKIP** - leave hash blank, clients won't try to update |
| I forgot to update the hash after uploading a new release | **Fix it now** - go to Render, paste the hash of the uploaded EXE, save. All running Hosts will immediately reconnect and update once Render finishes redeploying. |

### Step-by-step reminder (already covered in Parts 7 & 8, summarised here)

1. Run `build.ps1` → script prints the SHA-256 at the bottom
2. Copy it (it's 64 hex characters, e.g. `a3f8c2d9...`)
3. Go to Render → Environment tab → paste into `HOST_EXE_SHA256` or `VIEWER_EXE_SHA256`
4. Also update the matching `HOST_VERSION` / `VIEWER_VERSION` and `HOST_DOWNLOAD_URL` / `VIEWER_DOWNLOAD_URL`
5. Save → Render redeploys → clients pick up the update on next startup

> **What happens if I forget?**  
> Clients download the new EXE, check the hash, find it doesn't match the (old) hash in Render, and **silently abort** - they keep running the old version. Nothing breaks, but they don't update. Fix it by pasting the correct hash into Render.

> **What if I leave the hash blank?**  
> Hash verification is skipped entirely - the update is applied without checking. This is safe for initial setup before you have a hash, but you should fill it in once you start shipping real updates.

---

## Part 10: Deploying Relay Server Updates

When relay server code changes need to go live:

```powershell
git add .
git commit -m "description of change"
git push origin main
```

Render automatically redeploys. Takes about 2 minutes. Schema migrations run automatically on startup.

---

## Part 11: Rotating Your Free Render PostgreSQL Database (Backup & Restore)

If you are on Render's free PostgreSQL tier (which expires periodically) and want to migrate all **Tenants, Licenses, Tokens, and Registered Hosts** to a brand-new empty Render database without losing any clients:

### Step 1 - Export (Backup) Your Current Database
Before the old database expires, open PowerShell in `C:\c#-projects\RemoteAdminTool\` and run:
```powershell
.\DbBackup.ps1
```
- Reads `ConnectionStrings__Postgres` from `.env`.
- Saves a portable SQL dump to `backups\db_backup_YYYY-MM-DD_HHmmss.sql` (containing schema, indexes, all `Tenants`, and all `RegisteredHosts`).
- Prints the exact row counts exported (e.g., `3 tenants, 5 registered hosts`).
- Uses `psql` + PostgreSQL `format()`, so it works cleanly across PostgreSQL versions (e.g., local `psql 17` → Render `Postgres 18+`).
- `backups/` and `*.sql` are gitignored so client tokens are never committed.

*(Optional: you can also pass a specific source URL with `.\DbBackup.ps1 -SourceUrl "postgresql://..."`.)*

### Step 2 - Create Your New Database & Update Credentials
1. Create your new PostgreSQL database in the Render Dashboard and copy its **External Database URL**.
2. Paste the new URL into `ConnectionStrings__Postgres=` in your local [`.env`](file:///c:/c%23-projects/RemoteAdminTool/.env) file.
3. Update `DATABASE_URL` in your Render Web Service → **Environment** tab to the new database's **Internal Database URL** (or link the new Postgres instance).

### Step 3 - Upload (Restore) Into the New Empty Database
Run:
```powershell
.\DbRestore.ps1
```
- Automatically finds the **newest `.sql` file** in `backups\` (or pass `-File backups\your_file.sql`), shows the masked target DB URL, and asks for confirmation (`y/N`).
- Restores all tables, tenants, tokens, and registered hosts, then prints the verified row counts in the new database.
- *(Optional flags: `-File <path>`, `-TargetUrl "postgresql://..."`, `-Force` to skip the confirmation prompt.)*

### Step 4 - Restart / Redeploy Render Web Service
Trigger a **Manual Deploy / Restart** on your Render Web Service so `RelayServer` loads all restored tenants into its in-memory cache immediately.

---

## Part 12: Building Lightweight MSI & Web Setup Installers (~2-3 MB)

Instead of sending the ~39 MB standalone `Host.exe` (which bundles the full .NET 8 runtime inside it), you can build a **~2-3 MB installer** with zero code changes using WiX Toolset v5.

### What It Produces
Running the MSI builder creates a turnkey folder inside `dist\<today-date>\msi_...\`:
1. **`Install_Host_On_Client_PC.exe` (~2.7 MB - Send & Double-Click on Client PCs)**:
   - Automatically checks if Microsoft **.NET 8 Windows Desktop Runtime (x64)** is already installed on the PC.
   - If missing, it downloads and silently installs the **official Microsoft-signed runtime** from `microsoft.com` once (~15-20 seconds), then installs and starts `Host.exe` automatically.
   - If already installed, it skips the download and finishes in ~2 seconds.
   - **Seamless Upgrade Over Existing `Host.exe`**: Automatically stops any previously running `Host.exe` before copying files (zero "Files in Use" popup) and launches the new build cleanly.
2. **`Viewer.exe`** *(copied automatically in both Local Dev and Sub-Admin builds)* - Open on the **Admin PC** to log in and control machines.
3. **`README_FOR_SUBADMIN.txt`** - The exact same Sub-Admin login & 10-feature guide (updated with MSI install/uninstall notes).
4. **`IT_MSI_Only\RemoteAdminHost.msi` (~1.0 MB - For IT Admins / Intune / GPO)**:
   - Pure Windows Installer `.msi` tucked in a subfolder so everyday users never confuse it with the 1-click installer (`msiexec /i RemoteAdminHost.msi /qn`).
   - Registers cleanly in **Windows Settings -> Apps** (uninstalling automatically runs `Host.exe --stop` to remove the watchdog and stop the agent cleanly).

### Commands

- **For Local Dev Testing (uses your `.env` dev keys):**
  ```powershell
  .\DevBuildMsiHost.bat
  ```
  Output: `dist\<today-date>\msi_dev\Viewer.exe`, `Install_Host_On_Client_PC.exe`, `README_FOR_SUBADMIN.txt`, `LocalDev_Lightweight_Package.zip`, and `IT_MSI_Only\RemoteAdminHost.msi`

- **For a Sub-Admin / Client:**
  ```powershell
  .\BuildMsiForSubAdmin.bat
  ```
  Prompts for **Sub-Admin / Company Name**, **License Key**, **Host Token**, and **Admin Token** (copied from Viewer -> Tenants -> Details).
  Output: `dist\<today-date>\msi_<Name>_<KeyPrefix>\` (includes `Viewer.exe`, `Install_Host_On_Client_PC.exe`, `README_FOR_SUBADMIN.txt`, `<Name>_Lightweight_Package.zip`, and `IT_MSI_Only\RemoteAdminHost.msi`).

> **First-Time Auto-Setup:** On the very first run, the script automatically installs the WiX v5 global `.NET` tool (`wix`) and its Bal/Netfx extensions, plus caches Microsoft's official `.NET 8 Desktop Runtime` metadata under `installer\.cache\` so future builds take seconds.

> **Auto-Update Note:** Existing PCs that only ever ran the old 39 MB self-contained `Host.exe` do not have system-wide `.NET 8 Desktop Runtime` installed. Keep GitHub Releases `HOST_DOWNLOAD_URL` pointing to the self-contained `Host.exe` until all machines have been installed with `RemoteAdminHostSetup.exe` / `RemoteAdminHost.msi`.

---

## Security Notes (Know What Protects You)

| Protection | What it does |
|-----------|--------------|
| **Compile-Time Byte Obfuscation** | Every build generates a random 32-byte key and XOR+salt encodes `RelayUrl`, `DefaultLicenseKeyHash`, and `HostToken` into byte arrays so no plaintext URLs or tokens exist in the `.exe` string table. |
| **Per-Tenant Host Token & Hashed LicenseKey** | Each sub-admin's `Host.exe` carries a unique token and SHA-256 license hash (fails closed with zero global fallback; `Viewer.exe` contains zero `HostToken`). Even if extracted, it can never access another tenant or the Super Admin account. |
| **Constant-Time Token Auth** | The Relay Server uses `CryptographicOperations.FixedTimeEquals` for token and license verification to eliminate timing side-channel attacks. |
| **1-Click Admin Token Rotation** | You can revoke and rotate any sub-admin's `Admin Token` in 1 click (**Tenants → Details → 🔄 Rotate**), immediately kicking any open Viewer session without breaking deployed Hosts. |
| **Atomic Seat Limits (`MaxHosts`) & Hardware MachineId** | Each machine's ID is derived from CPU + motherboard + MAC. Per-tenant registration locks enforce `MaxHosts` atomically on the Relay, and instance-owned socket tracking ensures reconnects can never evict live connections. |
| **Rate Limiting, DDoS & Edge Bypass Guard** | Bounded 10k-IP rate limiter (15 conn/IP/min, 5 auth failures -> 10-min ban), 10s pre-auth timeout, 50 concurrent pre-auth handshake cap (`503`), and optional `EDGE_PROXY_SECRET` (`X-Edge-Secret` -> `403`) to block direct-to-Render bypass when Cloudflare is placed in front. |
| **Mandatory HTTPS + SHA-256 Auto-Update** | Before applying any auto-update, both Host and Viewer require `https://` + a valid 64-hex SHA-256 hash match, pass swap paths via env vars, and preserve each Host's Sub-Admin tenant across reboots via `UpdatedExeHash`. |
| **Append-Only Security Audit Trail (`AuditLogs`)** | RelayServer persists auth attempts, host registrations/holds, session starts, tenant admin actions, and IP bans to PostgreSQL `AuditLogs` (zero raw tokens or secrets stored). |
| **Authenticated `/api/version`** | The version endpoint requires a valid `SuperAdminToken`, per-tenant `HostToken`, or `AdminToken` header (Viewer checks post-login) - anonymous probing returns `401 Unauthorized`. |

---

## Quick Reference

| Task | Action |
|------|--------|
| Open your admin app | Double-click `dist\<today-date>\viewer\Viewer.exe` |
| Log in as super admin | Admin Token = `Auth__SuperAdminToken` from `.env`, License Key = blank |
| Log out | Click red **Logout** button |
| Set up local dev keys for Host | `.\MakeDevHostKey.ps1 -LicenseKey <Key> -HostToken <Token>` |
| Rebuild Host for local dev | Double-click `DevBuildHost.bat` (keys preserved in `dist\<date>\host_dev\`) |
| Build Lightweight MSI for local dev (~2-3 MB) | Double-click `DevBuildMsiHost.bat` (outputs to `dist\<date>\msi_dev\`) |
| Stop running Host process | Double-click `KillHost.bat` |
| Create a sub-admin | Tenants → + New |
| Get sub-admin credentials anytime | Tenants → Details |
| Build Host for a sub-admin (standalone ~39 MB) | Double-click `BuildHostForSubAdmin.bat` → paste License Key → paste Host Token |
| Build Lightweight MSI for a sub-admin (~2-3 MB) | Double-click `BuildMsiForSubAdmin.bat` → paste Name, License Key, Host Token (outputs to `dist\<date>\msi_<Name>_<Key>\`) |
| Files to send sub-admin | Package in `dist\<date>\subadmin_<Key>\` + Admin Token |
| Suspend a sub-admin | Tenants → Suspend |
| Resume a sub-admin | Tenants → Resume |
| Push Host update silently | Bump `HOST_VERSION` → build → upload → update Render: `HOST_DOWNLOAD_URL` + `HOST_EXE_SHA256` + `HOST_VERSION` |
| Push Viewer update silently | 1. Bump `VIEWER_VERSION` in `.env` → 2. `build.ps1 -PublishViewer` → 3. Upload `dist\<date>\viewer\Viewer.exe` to new GitHub Release → 4. Update Render: `VIEWER_VERSION` + `VIEWER_DOWNLOAD_URL` + `VIEWER_EXE_SHA256` → Save |
| Deploy relay server update | `git push origin main` |
| Backup PostgreSQL DB to `backups\` | `.\DbBackup.ps1` |
| Restore latest DB backup to new DB | `.\DbRestore.ps1` (after updating `ConnectionStrings__Postgres` in `.env`) |
| Update SHA-256 after a publish | Copy hash printed by `build.ps1` → Render Environment → `HOST_EXE_SHA256` or `VIEWER_EXE_SHA256` → Save |