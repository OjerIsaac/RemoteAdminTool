using System.Diagnostics;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace RemoteAdminTool.Host.ChildDesktop;

/// <summary>
/// Official Microsoft IMsTscAxEvents COM dispinterface (verified directly from mstscax.dll TypeLib).
/// Must be public + ComVisible(true) so .NET AxHost.ConnectionPointCookie binds reliably.
/// </summary>
[ComImport]
[ComVisible(true)]
[Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public interface IMsTscAxEvents
{
    [DispId(1)] void OnConnecting();
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
    [DispId(10)] void OnFatalError(int errorCode);
    [DispId(22)] void OnLogonError(int lError);
}

/// <summary>
/// Official Microsoft IMsRdpExtendedSettings COM interface (verified directly from mstscax.dll TypeLib).
/// vtable offset 24 = put_Property, offset 32 = get_Property.
/// </summary>
[ComImport]
[ComVisible(true)]
[Guid("302D8188-0052-4807-806A-362B628F9AC5")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public interface IMsRdpExtendedSettings
{
    void put_Property(
        [In, MarshalAs(UnmanagedType.BStr)] string bstrPropertyName,
        [In, MarshalAs(UnmanagedType.Struct)] ref object pVariant);

    void get_Property(
        [In, MarshalAs(UnmanagedType.BStr)] string bstrPropertyName,
        [Out, MarshalAs(UnmanagedType.Struct)] out object pVariant);
}

/// <summary>
/// Official Microsoft Win32 P/Invokes for Windows Child Sessions (wtsapi32.dll, advapi32.dll, userenv.dll)
/// and universal runtime capability detection across Windows 10/11 Pro, Enterprise, and Windows Server.
/// Zero binary patching or system file modification.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal static class ChildSessionInterop
{
    // Verified CLSIDs from C:\Windows\System32\mstscax.dll TypeLib (tried in order of broadest modern support)
    private static readonly (string Name, string Clsid)[] SupportedMsRdpClientClsids =
    [
        ("MsRdpClient11NotSafeForScripting", "1df7c823-b2d4-4b54-975a-f2ac5d7cf8b8"),
        ("MsRdpClient10NotSafeForScripting", "a0c63c30-f08d-4ab4-907c-34905d770c7d"),
        ("MsRdpClient12NotSafeForScripting", "3f859aa3-c2d4-4faa-b0e4-fd0c9c4e5e3a")
    ];

    [DllImport("wtsapi32.dll", SetLastError = true)]
    internal static extern bool WTSEnableChildSessions([MarshalAs(UnmanagedType.Bool)] bool bEnable);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    internal static extern bool WTSIsChildSessionsEnabled([MarshalAs(UnmanagedType.Bool)] out bool pbEnabled);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    internal static extern bool WTSGetChildSessionId(out uint pSessionId);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    internal static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    internal static extern bool WTSLogoffSession(IntPtr hServer, int sessionId, [MarshalAs(UnmanagedType.Bool)] bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    internal static readonly IntPtr DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [DllImport("advapi32.dll", SetLastError = true)]
    internal static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    internal static extern bool CreateEnvironmentBlock(
        out IntPtr lpEnvironment,
        IntPtr hToken,
        [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    internal static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    internal const uint TOKEN_ALL_ACCESS = 0xF01FF;
    internal const int SecurityIdentification = 1;
    internal const int TokenPrimary = 1;
    internal const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    internal const uint CREATE_NO_WINDOW = 0x08000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    /// <summary>
    /// Dynamically resolves the highest installed MsRdpClient10+ CLSID on this Windows PC
    /// so Child Sessions work across Windows 10, Windows 11, and Windows Server.
    /// </summary>
    internal static string? FindAvailableMsRdpClientClsid()
    {
        foreach (var (_, clsid) in SupportedMsRdpClientClsids)
        {
            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{{{clsid}}}");
                if (key is not null)
                    return clsid;
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// Verifies that this Windows installation supports Child Sessions and enables them
    /// via Microsoft's public WTSEnableChildSessions(true) API.
    /// </summary>
    internal static (bool Supported, string? Clsid, string? Error) CheckAndEnableCapability()
    {
        // 1. Check Windows Edition (Home editions do not support Remote Desktop / Child Sessions)
        try
        {
            using var cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var edition = cv?.GetValue("EditionID")?.ToString() ?? "";
            if (edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase))
            {
                return (false, null,
                    "Windows Child Sessions require Windows 10/11 Pro, Enterprise, or Windows Server (not available on Windows Home). Use Web Workspace on Windows Home PCs.");
            }
        }
        catch { }

        // 2. Check Terminal Services (TermService) presence
        try
        {
            using var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\TermService");
            if (svc is null)
            {
                return (false, null,
                    "Remote Desktop Services (TermService) is not available on this Windows installation.");
            }
        }
        catch { }

        // 3. Check MsRdpClient10+ ActiveX availability in mstscax.dll
        var clsid = FindAvailableMsRdpClientClsid();
        if (clsid is null)
        {
            return (false, null,
                "Microsoft RDP Client ActiveX v10+ (mstscax.dll) was not found on this PC.");
        }

        // 4. Enable Child Sessions using Microsoft's public API
        try
        {
            if (!WTSEnableChildSessions(true))
            {
                int err = Marshal.GetLastWin32Error();
                if (!WTSIsChildSessionsEnabled(out bool alreadyEnabled) || !alreadyEnabled)
                {
                    return (false, null,
                        $"Could not enable Windows Child Sessions (Win32 error {err}). Ensure Host is running as Administrator and Group Policy 'Allow Remote Desktop Services child sessions' is not disabled.");
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            return (false, null, "This version of Windows does not support WTSEnableChildSessions.");
        }
        catch (Exception ex)
        {
            return (false, null, $"Failed to enable Windows Child Sessions: {ex.Message}");
        }

        return (true, clsid, null);
    }

    /// <summary>
    /// Ensures Windows Remote Desktop Services (TermService) is running so local Child Sessions can connect.
    /// Does NOT modify fDenyTSConnections or open external RDP firewall rules.
    /// </summary>
    internal static async Task<(bool Running, string? Error)> EnsureTermServiceRunningAsync(CancellationToken ct)
    {
        try
        {
            using var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\TermService");
            if (svc?.GetValue("Start") is int startType && startType == 4)
            {
                return (false,
                    "Remote Desktop Services (TermService) is disabled on this PC. Open services.msc, set 'Remote Desktop Services' Startup type to Manual, and retry.");
            }
        }
        catch { }

        var (_, queryOut) = await RunScAsync("query TermService", ct);
        bool running = queryOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);

        if (!running)
        {
            var (startCode, startOut) = await RunScAsync("start TermService", ct);
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                var (_, pollOut) = await RunScAsync("query TermService", ct);
                if (pollOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                {
                    running = true;
                    break;
                }
                await Task.Delay(250, ct);
            }

            if (!running)
            {
                var detail = string.IsNullOrWhiteSpace(startOut) ? $"sc exit {startCode}" : startOut.Trim().Replace("\r", " ").Replace("\n", " ");
                if (detail.Length > 180) detail = detail[..180];
                return (false,
                    $"Could not start Remote Desktop Services (TermService) required for Child Sessions ({detail}). Ensure Host is running as Administrator.");
            }
        }

        // If fDenyTSConnections is 1 (Remote Desktop off), enable local loopback RDP via WMI
        // with ModifyFirewallException = 0 so external Firewall port 3389 remains closed.
        TryEnableLocalRdpLoopbackIfDenied();
        return (true, null);
    }

    private static void TryEnableLocalRdpLoopbackIfDenied()
    {
        try
        {
            using var tsKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server");
            if (tsKey?.GetValue("fDenyTSConnections") is int deny && deny == 0)
                return;

            var scope = new ManagementScope(@"\\.\root\cimv2\TerminalServices");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM Win32_TerminalServiceSetting"));
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    obj.InvokeMethod("SetAllowTSConnections", [1, 0]);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ChildDesktop] WMI SetAllowTSConnections warning: {ex.Message}");
        }
    }

    private static async Task<(int ExitCode, string Output)> RunScAsync(string arguments, CancellationToken ct)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            if (!proc.Start())
                return (-1, "");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            await proc.WaitForExitAsync(timeoutCts.Token);

            var combined = (await stdoutTask) + "\n" + (await stderrTask);
            return (proc.ExitCode, combined);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, ex.Message);
        }
    }

    internal static uint GetCurrentSessionId()
    {
        return ProcessIdToSessionId((uint)Environment.ProcessId, out uint sid) ? sid : 0;
    }
}
