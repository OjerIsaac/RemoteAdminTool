using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using RemoteAdminTool.Host;

// ---- No-op logger (file logging disabled so no logs/ folder is created on disk) ----
Log.Logger = new LoggerConfiguration().CreateLogger();

// ---- Handle permanent stop / uninstall command-line switch ----
if (args.Contains("--stop") || args.Contains("--uninstall"))
{
    HostRegistrationHelper.RemoveStartupRegistration();
    try
    {
        using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, @"Global\RemoteAdminTool_Host_StopSignal");
        stopEvent.Set();
        Thread.Sleep(1000);
    }
    catch
    {
    }
    return;
}

// ---- Detect execution mode flags ----
var isService         = args.Contains("--service");
var isWatchdogLaunch  = args.Contains("--watchdog");
var isRelaunchedCopy  = args.Contains("--installed");

// ---- Direct user/installer launch: cleanly stop & replace any currently running Host instance ----
// Automatic Task Scheduler / Watchdog launches pass --watchdog so they never disturb an active session.
if (!isService && !isWatchdogLaunch && !isRelaunchedCopy)
{
    HostRegistrationHelper.StopExistingHostForReplacement();
}

// ---- Standard Desktop Installation (copies from Downloads/Desktop to C:\Program Files\RemoteAdminHost\Host.exe) ----
// Unlocks the downloaded file in Downloads immediately so the user can delete it while the installed Host runs.
if (!isService && HostRegistrationHelper.InstallAndRelaunchIfOutsideInstallDir(args))
{
    return;
}

// ---- Single-Instance OS Mutex (prevents duplicate instances when Task Scheduler Watchdog runs) ----
using var singleInstanceMutex = new Mutex(initiallyOwned: false, @"Global\RemoteAdminTool_Host_SingleInstance");
var hasMutex = false;

try
{
    try
    {
        var waitTime = isWatchdogLaunch ? TimeSpan.Zero : TimeSpan.FromSeconds(5);
        hasMutex = singleInstanceMutex.WaitOne(waitTime, false);
    }
    catch (AbandonedMutexException)
    {
        hasMutex = true;
    }

    if (!hasMutex)
    {
        // Another instance of Host.exe is already active
        return;
    }

    if (isService)
    {
        // Run as a Windows Service (headless, no tray icon, unattended mode)
        Log.Information("Starting as Windows Service");

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options =>
        {
            options.ServiceName = "RemoteAdminHost";
        });

        builder.Configuration
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true);
        // Note: RelayUrl and HostToken are compiled constants in HostConstants.cs

        builder.Services.AddHostedService<HostBackgroundService>();
        builder.Services.AddSerilog();

        var host = builder.Build();
        await host.RunAsync();
    }
    else
    {
        // Must be set BEFORE any WinForms Control (MessageBox / TrayApplicationContext / ContextMenuStrip) is created
        System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.CatchException);
        System.Windows.Forms.Application.ThreadException += (_, argsEx) =>
            Log.Error(argsEx.Exception, "Unhandled UI thread exception in Host");
        AppDomain.CurrentDomain.UnhandledException += (_, argsEx) =>
            Log.Error(argsEx.ExceptionObject as Exception, "Unhandled AppDomain exception in Host");
        TaskScheduler.UnobservedTaskException += (_, argsEx) =>
        {
            Log.Error(argsEx.Exception, "Unobserved task exception in Host");
            argsEx.SetObserved();
        };

        // Run as interactive desktop app with tray icon
        Log.Information("Starting as interactive desktop app");

        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .Build();

        // ---- Resolve LicenseKey & HostToken (supports standalone single-file EXE + sidecar override + auto-update registry) ----
        var (licenseKey, authToken) = await HostCredentials.ResolveAsync();

        if (string.IsNullOrEmpty(licenseKey) || string.IsNullOrEmpty(authToken))
        {
            Log.Error("Host credentials (LicenseKey/HostToken) are missing in {Dir}.", AppContext.BaseDirectory);
            System.Windows.Forms.MessageBox.Show(
                "Host license configuration is missing or invalid.\n\nPlease contact your administrator.",
                "RemoteAdmin Host - License Error",
                System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
            return;
        }

        // ---- Register Watchdog Scheduled Task + HKCU Run so Host auto-restarts if killed & on reboot ----
        HostRegistrationHelper.EnsureStartupRegistration();

        // ---- Auto-update check ----
        var updated = await AutoUpdater.CheckAndUpdateAsync(HostConstants.RelayHttpUrl, HostConstants.AppVersion, authToken);
        if (updated)
        {
            await Log.CloseAndFlushAsync();
            return;
        }

        var relayUrl              = HostConstants.RelayUrl;
        var machineName           = !string.IsNullOrWhiteSpace(config["MachineName"])
                                      ? config["MachineName"]!
                                      : Environment.MachineName;
        var unattendedMode        = !bool.TryParse(config["UnattendedMode"], out var ua) || ua; // default: true
        var allowRemoteSilentMode = !bool.TryParse(config["AllowRemoteSilentMode"], out var arsp) || arsp; // default: true

        // MachineId is derived from hardware (CPU + mobo serial + MAC) - cannot be spoofed by copying a file
        var machineId = await HardwareFingerprint.ComputeAsync();
        Log.Information("Hardware MachineId: {MachineId}", machineId);

        var trayContext = new TrayApplicationContext();
        var agent = new HostAgent(relayUrl, machineId, machineName, authToken, licenseKey,
            unattendedMode, allowRemoteSilentMode);

        agent.SessionStateChanged += (_, isConnected) =>
        {
            trayContext.SetConnectedState(isConnected);
        };
        agent.CameraStateChanged += (_, isStreaming) =>
        {
            trayContext.SetCameraState(isStreaming);
        };
        trayContext.StopCameraRequested += (_, _) => agent.RevokeCameraAccess();

        agent.MicrophoneStateChanged += (_, isStreaming) =>
        {
            trayContext.SetMicrophoneState(isStreaming);
        };
        trayContext.StopMicrophoneRequested += (_, _) => agent.RevokeMicrophoneAccess();

        agent.RemoteDesktopStateChanged += (_, state) =>
        {
            trayContext.SetRemoteDesktopState(state.Mode, state.OperatorDisplayName, state.SharedWindowTitle);
        };
        trayContext.StopRemoteDesktopRequested += (_, _) =>
            agent.RevokeRemoteDesktop("Stopped by local user on Host.");
        trayContext.DowngradeRemoteDesktopToViewOnlyRequested += (_, _) =>
            agent.DowngradeRemoteDesktopToViewOnly("Local user switched Remote Desktop to VIEW ONLY.");

        agent.TunnelsStateChanged += (_, activeCount) =>
        {
            trayContext.SetTunnelsState(activeCount);
        };
        trayContext.StopTunnelsRequested += (_, _) =>
            agent.RevokeAllTunnels("Stopped by local user on Host.");

        agent.WebWorkspaceStateChanged += (_, state) =>
        {
            trayContext.SetWebWorkspaceState(state.IsActive, state.OperatorDisplayName, state.CurrentUrl, state.InputEnabled);
        };
        trayContext.StopWebWorkspaceRequested += (_, _) =>
            agent.RevokeWebWorkspace("Stopped by local user on Host.");
        trayContext.ToggleWebWorkspaceInputRequested += (_, _) =>
            agent.ToggleWebWorkspaceInput();

        agent.ConnectionStateChanged += (_, status) =>
        {
            Log.Information("[HostAgent] {Status}", status);
            trayContext.SetStatus(status);
        };

        _ = agent.RunAsync();

        System.Windows.Forms.Application.Run(trayContext);
    }
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host agent terminated unexpectedly");
}
finally
{
    if (hasMutex)
    {
        try { singleInstanceMutex.ReleaseMutex(); } catch { }
    }
    await Log.CloseAndFlushAsync();
}

namespace RemoteAdminTool.Host
{
    internal static class HostRegistrationHelper
    {
        private static readonly string InstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "RemoteAdminHost");
        private static readonly string InstalledExePath = Path.Combine(InstallDir, "Host.exe");

        /// <summary>
        /// Cleanly shuts down any existing running Host instance (regardless of path or renamed EXE)
        /// so a newly launched build takes over immediately without requiring a manual kill first.
        /// </summary>
        public static void StopExistingHostForReplacement()
        {
            bool signaledExisting = false;

            // 1. Signal Global\RemoteAdminTool_Host_StopSignal so any existing Host (even renamed EXEs)
            //    sends a clean Disconnect frame to RelayServer and exits immediately.
            try
            {
                if (EventWaitHandle.TryOpenExisting(@"Global\RemoteAdminTool_Host_StopSignal", out var stopEvent))
                {
                    using (stopEvent)
                    {
                        stopEvent.Set();
                        signaledExisting = true;
                    }
                }
            }
            catch
            {
            }

            if (signaledExisting)
            {
                // Wait briefly for the previous instance to release the single-instance mutex cleanly.
                var deadline = DateTime.UtcNow.AddMilliseconds(2500);
                while (DateTime.UtcNow < deadline)
                {
                    try
                    {
                        using var probe = new Mutex(initiallyOwned: false, @"Global\RemoteAdminTool_Host_SingleInstance");
                        bool acquired = false;
                        try
                        {
                            acquired = probe.WaitOne(0, false);
                        }
                        catch (AbandonedMutexException)
                        {
                            acquired = true;
                        }

                        if (acquired)
                        {
                            try { probe.ReleaseMutex(); } catch { }
                            break;
                        }
                    }
                    catch
                    {
                        break;
                    }
                    Thread.Sleep(150);
                }
            }

            // 2. Fallback: force-stop any leftover Host process or process running from C:\Program Files\RemoteAdminHost\Host.exe
            try
            {
                var myPid = Environment.ProcessId;
                foreach (var proc in System.Diagnostics.Process.GetProcessesByName("Host"))
                {
                    try
                    {
                        if (proc.Id != myPid)
                        {
                            proc.Kill();
                            proc.WaitForExit(3000);
                        }
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }
            catch
            {
            }

            // 3. Reset the stop signal so the newly starting build does not immediately trip it.
            try
            {
                if (EventWaitHandle.TryOpenExisting(@"Global\RemoteAdminTool_Host_StopSignal", out var resetEvent))
                {
                    using (resetEvent)
                    {
                        resetEvent.Reset();
                    }
                }
            }
            catch
            {
            }
        }

        public static bool InstallAndRelaunchIfOutsideInstallDir(string[] args)
        {
            try
            {
                var currentExe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(currentExe)) return false;

                // 1. If already running from C:\Program Files\RemoteAdminHost\Host.exe, continue running
                if (string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(InstalledExePath), StringComparison.OrdinalIgnoreCase))
                    return false;

                // 2. If running from local dev build directory (\dist\ or \bin\), run in-place for local testing
                if (currentExe.Contains(@"\dist\", StringComparison.OrdinalIgnoreCase) ||
                    currentExe.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase))
                    return false;

                // 3. Copy this standalone EXE to C:\Program Files\RemoteAdminHost\Host.exe
                Directory.CreateDirectory(InstallDir);

                // Retry briefly in case the previous Host.exe is still releasing its file lock on exit.
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        File.Copy(currentExe, InstalledExePath, overwrite: true);
                        break;
                    }
                    catch (IOException) when (attempt < 9)
                    {
                        Thread.Sleep(250);
                    }
                }

                // 4. Launch the installed copy from C:\Program Files\RemoteAdminHost\Host.exe and exit the Downloads instance
                var filteredArgs = args.Where(a => !string.Equals(a, "--installed", StringComparison.OrdinalIgnoreCase)).ToList();
                filteredArgs.Add("--installed");
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName         = InstalledExePath,
                    Arguments        = string.Join(" ", filteredArgs),
                    WorkingDirectory = InstallDir,
                    UseShellExecute  = true
                };
                System.Diagnostics.Process.Start(psi);
                return true; // Caller exits immediately, unlocking the downloaded file in Downloads!
            }
            catch
            {
                // Fallback: if copy fails for any reason, continue running from current path
                return false;
            }
        }

        public static void EnsureStartupRegistration()
        {
            try
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath)) return;

                var quotedPath = $"\"{exePath}\"";

                // 1. Register a Windows Scheduled Task via XML with:
                //    - HighestAvailable (Administrator)
                //    - DisallowStartIfOnBatteries = false (works on laptop battery!)
                //    - StopIfGoingOnBatteries = false
                //    - LogonTrigger + 1-minute TimeTrigger
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(identity);
                if (principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                {
                    var escapedPath = System.Security.SecurityElement.Escape(exePath);
                    var workDir = Path.GetDirectoryName(exePath) ?? InstallDir;
                    var escapedWorkDir = System.Security.SecurityElement.Escape(workDir);
                    var userSid = identity.User?.Value ?? identity.Name;
                    var escapedUserId = System.Security.SecurityElement.Escape(userSid);

                    var taskXml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escapedUserId}</UserId>
      <Delay>PT5S</Delay>
    </LogonTrigger>
    <TimeTrigger>
      <Repetition>
        <Interval>PT1M</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
      <StartBoundary>2025-01-01T00:00:00</StartBoundary>
      <Enabled>true</Enabled>
    </TimeTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{escapedUserId}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escapedPath}</Command>
      <Arguments>--watchdog</Arguments>
      <WorkingDirectory>{escapedWorkDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

                    var tempXmlPath = Path.Combine(Path.GetTempPath(), "RemoteAdminHost_Task.xml");
                    File.WriteAllText(tempXmlPath, taskXml, System.Text.Encoding.Unicode);

                    var xmlExitCode = -1;
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName               = "schtasks.exe",
                            Arguments              = $"/Create /TN \"RemoteAdminHost\" /XML \"{tempXmlPath}\" /F",
                            CreateNoWindow         = true,
                            UseShellExecute        = false,
                            RedirectStandardError  = true,
                            RedirectStandardOutput = true,
                            WindowStyle            = System.Diagnostics.ProcessWindowStyle.Hidden
                        };
                        using var proc = System.Diagnostics.Process.Start(psi);
                        if (proc is not null)
                        {
                            proc.WaitForExit(5000);
                            xmlExitCode = proc.ExitCode;
                            if (xmlExitCode != 0)
                            {
                                var err = proc.StandardError.ReadToEnd();
                                Log.Warning("Scheduled task XML registration failed (exit {Code}): {Error}", xmlExitCode, err);
                            }
                        }
                    }
                    finally
                    {
                        try { File.Delete(tempXmlPath); } catch { }
                    }

                    // Fallback to direct schtasks CLI syntax if XML creation failed on this OS configuration
                    if (xmlExitCode != 0)
                    {
                        var fallbackPsi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName        = "schtasks.exe",
                            Arguments       = $"/Create /TN \"RemoteAdminHost\" /TR \"\\\"{exePath}\\\" --watchdog\" /SC ONLOGON /RL HIGHEST /F",
                            CreateNoWindow  = true,
                            UseShellExecute = false,
                            WindowStyle     = System.Diagnostics.ProcessWindowStyle.Hidden
                        };
                        using var fbProc = System.Diagnostics.Process.Start(fallbackPsi);
                        fbProc?.WaitForExit(5000);
                    }

                    // Start lightweight 5-second watchdog monitor (single-instance via OS mutex).
                    // If Host.exe is ended in Task Manager while RemoteAdminHost task exists,
                    // it runs 'schtasks /Run /TN RemoteAdminHost' to recover within ~5 seconds.
                    // If RemoteAdminHost task is deleted (via Stop Host button or KillHost.bat), the monitor exits immediately.
                    StartWatchdogMonitor();
                }

                // 2. Also keep HKCU Run fallback (with --watchdog so it never interrupts an active session)
                var runCommand = $"\"{exePath}\" --watchdog";
                using var runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                if (runKey is null) return;

                var existing = runKey.GetValue("RemoteAdminHost") as string;
                if (!string.Equals(existing, runCommand, StringComparison.OrdinalIgnoreCase))
                {
                    runKey.SetValue("RemoteAdminHost", runCommand, Microsoft.Win32.RegistryValueKind.String);
                    Log.Information("Registered Host for auto-start on boot: {Path}", runCommand);
                }
            }
            catch (Exception ex)
            {
                Log.Warning("Could not register auto-start on boot: {Message}", ex.Message);
            }
        }

        private static void StartWatchdogMonitor()
        {
            try
            {
                const string watchdogScript = @"
$m = New-Object System.Threading.Mutex($false, 'Global\RemoteAdminTool_Watchdog_Monitor')
$hasHandle = $false
try {
    try { $hasHandle = $m.WaitOne(0, $false) } catch [System.Threading.AbandonedMutexException] { $hasHandle = $true }
    if (-not $hasHandle) { exit }
    while ($true) {
        Start-Sleep -Seconds 5
        if (-not (Test-Path 'C:\Windows\System32\Tasks\RemoteAdminHost')) { break }
        if (-not (Get-Process -Name 'Host' -ErrorAction SilentlyContinue)) {
            schtasks.exe /Run /TN 'RemoteAdminHost' >$null 2>&1
        }
    }
} finally {
    if ($hasHandle) { try { $m.ReleaseMutex() } catch {} }
}";
                var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(watchdogScript));
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName        = "powershell.exe",
                    Arguments       = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
                    CreateNoWindow  = true,
                    UseShellExecute = true,
                    WindowStyle     = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch
            {
            }
        }

        public static void RemoveStartupRegistration()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName        = "schtasks.exe",
                    Arguments       = "/Delete /TN \"RemoteAdminHost\" /F",
                    CreateNoWindow  = true,
                    UseShellExecute = false,
                    WindowStyle     = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                proc?.WaitForExit(5000);
            }
            catch
            {
            }

            try
            {
                using var runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                runKey?.DeleteValue("RemoteAdminHost", throwOnMissingValue: false);
            }
            catch
            {
            }
        }
    }

    internal static class HostCredentials
    {
        private const string RegistrySubKey = @"Software\RemoteAdminTool\Host";

        public static async Task<(string LicenseKeyHash, string HostToken)> ResolveAsync()
        {
            var currentExeHash = await ComputeCurrentExeSha256Async();

            // 1. Check Registry if this EXE is an AutoUpdater binary (matches UpdatedExeHash OR legacy PreserveOnUpdate flag).
            //    This preserves the machine's original Sub-Admin tenant across ALL future reboots until a different
            //    Sub-Admin Host.exe (with a different SHA-256) is manually installed.
            var (regKey, regToken, preserveOnUpdate, updatedExeHash) = ReadFromRegistry();
            bool matchesAutoUpdatedExe = !string.IsNullOrEmpty(updatedExeHash)
                && !string.IsNullOrEmpty(currentExeHash)
                && string.Equals(updatedExeHash, currentExeHash, StringComparison.OrdinalIgnoreCase);

            if ((matchesAutoUpdatedExe || preserveOnUpdate) && !string.IsNullOrEmpty(regKey) && !string.IsNullOrEmpty(regToken))
            {
                // Persist currentExeHash so every subsequent reboot continues preserving this tenant
                SaveToRegistry(regKey, regToken, preserveOnUpdate: false, updatedExeHash: !string.IsNullOrEmpty(currentExeHash) ? currentExeHash : updatedExeHash);
                return (regKey, regToken);
            }

            // 2. Compiled-in constants inside standalone Host.exe (built by BuildHostForSubAdmin.bat or DevBuildHost.bat)
            if (!string.IsNullOrEmpty(HostConstants.DefaultLicenseKeyHash) &&
                !string.IsNullOrEmpty(HostConstants.DefaultHostToken))
            {
                // Fresh manual install of a new Sub-Admin build clears any old UpdatedExeHash
                SaveToRegistry(HostConstants.DefaultLicenseKeyHash, HostConstants.DefaultHostToken, preserveOnUpdate: false, updatedExeHash: "");
                return (HostConstants.DefaultLicenseKeyHash, HostConstants.DefaultHostToken);
            }

            // 3. Fallback to Registry if running a generic build without baked-in constants
            if (!string.IsNullOrEmpty(regKey) && !string.IsNullOrEmpty(regToken))
            {
                return (regKey, regToken);
            }

            return (string.Empty, string.Empty);
        }

        public static void MarkPreserveOnUpdate(string updatedExeSha256 = "")
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistrySubKey, writable: true);
                key?.SetValue("PreserveOnUpdate", "1", Microsoft.Win32.RegistryValueKind.String);
                if (!string.IsNullOrWhiteSpace(updatedExeSha256))
                    key?.SetValue("UpdatedExeHash", updatedExeSha256.Trim().ToLowerInvariant(), Microsoft.Win32.RegistryValueKind.String);
            }
            catch
            {
            }
        }

        private static async Task<string> ComputeCurrentExeSha256Async()
        {
            try
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                    return string.Empty;
                await using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var hash = await System.Security.Cryptography.SHA256.HashDataAsync(fs);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void SaveToRegistry(string licenseKeyHash, string hostToken, bool preserveOnUpdate = false, string updatedExeHash = "")
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistrySubKey, writable: true);
                if (key is null) return;
                key.SetValue("LicenseKeyHash", licenseKeyHash, Microsoft.Win32.RegistryValueKind.String);
                key.SetValue("HostToken", hostToken, Microsoft.Win32.RegistryValueKind.String);
                key.SetValue("PreserveOnUpdate", preserveOnUpdate ? "1" : "0", Microsoft.Win32.RegistryValueKind.String);
                key.SetValue("UpdatedExeHash", updatedExeHash, Microsoft.Win32.RegistryValueKind.String);
            }
            catch
            {
            }
        }

        private static (string LicenseKeyHash, string HostToken, bool PreserveOnUpdate, string UpdatedExeHash) ReadFromRegistry()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistrySubKey, writable: false);
                if (key is null) return (string.Empty, string.Empty, false, string.Empty);
                var lic      = (key.GetValue("LicenseKeyHash") as string)?.Trim() ?? string.Empty;
                var tok      = (key.GetValue("HostToken") as string)?.Trim()      ?? string.Empty;
                var preserve = (key.GetValue("PreserveOnUpdate") as string) == "1";
                var updHash  = (key.GetValue("UpdatedExeHash") as string)?.Trim().ToLowerInvariant() ?? string.Empty;
                return (lic, tok, preserve, updHash);
            }
            catch
            {
                return (string.Empty, string.Empty, false, string.Empty);
            }
        }
    }
}
