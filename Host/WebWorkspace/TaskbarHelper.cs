using System.Reflection;
using System.Runtime.InteropServices;

namespace RemoteAdminTool.Host.WebWorkspace;

[ComImport]
[Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal interface ITaskbarList
{
    void HrInit();
    void AddTab(IntPtr hwnd);
    void DeleteTab(IntPtr hwnd);
    void ActivateTab(IntPtr hwnd);
    void SetActiveAlt(IntPtr hwnd);
}

/// <summary>
/// Removes the redundant bottom Windows taskbar button for the visible side-by-side
/// Web Workspace browser window using the official Windows Shell ITaskbarList API.
/// The browser window itself stays 100% visible on the Host desktop with its X close button.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal static class TaskbarHelper
{
    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11d0-958A-006097C9A090");

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    private const uint GW_OWNER = 4;

    /// <summary>
    /// Removes all visible top-level windows belonging to the specified browser process ID
    /// from the Windows taskbar while keeping the windows visibly displayed on screen.
    /// Returns true if at least one window was found and processed.
    /// </summary>
    public static bool RemoveProcessWindowsFromTaskbar(int processId)
    {
        if (processId <= 0) return false;

        var handles = FindVisibleTopLevelWindows(processId);
        if (handles.Count == 0) return false;

        return TrayApplicationContext.InvokeOnUiThread(() =>
        {
            object? comObj = null;
            try
            {
                var taskbarType = Type.GetTypeFromCLSID(ClsidTaskbarList);
                if (taskbarType is null) return false;

                comObj = Activator.CreateInstance(taskbarType);
                if (comObj is not ITaskbarList taskbar) return false;

                taskbar.HrInit();
                foreach (var hwnd in handles)
                {
                    try { taskbar.DeleteTab(hwnd); } catch { }
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (comObj is not null)
                {
                    try { Marshal.ReleaseComObject(comObj); } catch { }
                }
            }
        });
    }

    private static List<IntPtr> FindVisibleTopLevelWindows(int processId)
    {
        var result = new List<IntPtr>();
        uint targetPid = (uint)processId;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == targetPid)
                result.Add(hwnd);

            return true;
        }, IntPtr.Zero);

        return result;
    }
}
