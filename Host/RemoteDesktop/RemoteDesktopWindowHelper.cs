using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteAdminTool.Host.RemoteDesktop;

/// <summary>
/// Represents an open, visible top-level application window on the Host desktop
/// that the local user may choose to share individually.
/// </summary>
public readonly record struct ShareableWindowInfo(
    IntPtr Handle,
    string Title,
    Rectangle Bounds
)
{
    public override string ToString() => Handle == IntPtr.Zero
        ? "🖥️ Full Screen (Entire Desktop)"
        : $"🪟 {Title}";
}

/// <summary>
/// Win32 helpers for enumerating shareable application windows and querying their live screen bounds.
/// </summary>
public static class RemoteDesktopWindowHelper
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private const int DWMWA_CLOAKED = 14;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    public static bool IsWindowOpen(IntPtr hWnd) => hWnd != IntPtr.Zero && IsWindow(hWnd);

    public static bool IsWindowMinimized(IntPtr hWnd) => hWnd != IntPtr.Zero && IsIconic(hWnd);

    public static bool TryGetWindowBounds(IntPtr hWnd, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) return false;
        if (!GetWindowRect(hWnd, out var r)) return false;
        int w = r.Right - r.Left;
        int h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return false;
        bounds = new Rectangle(r.Left, r.Top, w, h);
        return true;
    }

    public static bool TryPrintWindow(IntPtr hWnd, IntPtr hdc) =>
        PrintWindow(hWnd, hdc, PW_RENDERFULLCONTENT);

    public static List<ShareableWindowInfo> EnumerateShareableWindows()
    {
        var results = new List<ShareableWindowInfo>();
        uint currentPid = (uint)Process.GetCurrentProcess().Id;

        EnumWindows((hWnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == currentPid) return true; // Never list Host's own consent/session windows

                long exStyle = GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64();
                if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

                if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                int len = GetWindowTextLength(hWnd);
                if (len <= 0) return true;

                var sb = new StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                var title = sb.ToString().Trim();
                if (string.IsNullOrWhiteSpace(title)) return true;
                if (title is "Program Manager" or "Windows Input Experience") return true;

                if (!TryGetWindowBounds(hWnd, out var rect)) return true;
                if (rect.Width < 120 || rect.Height < 80) return true;

                results.Add(new ShareableWindowInfo(hWnd, title, rect));
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        return results.OrderBy(w => w.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
