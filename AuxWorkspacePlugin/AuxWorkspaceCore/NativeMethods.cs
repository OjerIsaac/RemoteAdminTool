// AuxWorkspaceCore/NativeMethods.cs
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace AuxWorkspaceCore;

internal static class NativeMethods
{
 // PrintWindow flag: captures DWM/DirectComposition content (Chromium,
 // Electron). Without it browsers come out blank or stale.
 public const uint PW_RENDERFULLCONTENT = 0x00000002;

 public const uint WM_MOUSEMOVE = 0x0200;
 public const uint WM_LBUTTONDOWN = 0x0201;
 public const uint WM_LBUTTONUP = 0x0202;
 public const uint WM_RBUTTONDOWN = 0x0204;
 public const uint WM_RBUTTONUP = 0x0205;
 public const uint WM_MOUSEWHEEL = 0x020A;
 public const uint WM_KEYDOWN = 0x0100;
 public const uint WM_KEYUP = 0x0101;
 public const uint WM_CHAR = 0x0102;

 public const uint RDW_INVALIDATE = 0x0001;
 public const uint RDW_UPDATENOW = 0x0100;
 public const uint RDW_ALLCHILDREN = 0x0080;
 public const uint RDW_FRAME = 0x0400;

 public const int GWL_STYLE = -16;
 public const int WS_CAPTION = 0x00C00000;

 // STANDARD_RIGHTS_REQUIRED | all DESKTOP_* rights
 public const uint DESKTOP_ALL = 0xF07FF;

 [StructLayout(LayoutKind.Sequential)]
 public struct RECT
 {
 public int Left;
 public int Top;
 public int Right;
 public int Bottom;
 }

 [StructLayout(LayoutKind.Sequential)]
 public struct POINT
 {
 public int X;
 public int Y;
 }

 [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
 public struct STARTUPINFOW
 {
 public uint cb;
 public string? lpReserved;
 public string? lpDesktop;
 public string? lpTitle;
 public uint dwX;
 public uint dwY;
 public uint dwXSize;
 public uint dwYSize;
 public uint dwXCountChars;
 public uint dwYCountChars;
 public uint dwFillAttribute;
 public uint dwFlags;
 public ushort wShowWindow;
 public ushort cbReserved2;
 public IntPtr lpReserved2;
 public IntPtr hStdInput;
 public IntPtr hStdOutput;
 public IntPtr hStdError;
 }

 [StructLayout(LayoutKind.Sequential)]
 public struct PROCESS_INFORMATION
 {
 public IntPtr hProcess;
 public IntPtr hThread;
 public int dwProcessId;
 public int dwThreadId;
 }

 public delegate bool EnumDesktopWindowsProc(IntPtr hwnd, IntPtr lParam);

 [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
 public static extern IntPtr CreateDesktopW(
 string lpszDesktop, IntPtr lpszDevice, IntPtr pDevmode,
 int dwFlags, uint dwDesiredAccess, IntPtr lpSecurityAttributes);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern bool CloseDesktop(IntPtr hDesktop);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern bool SwitchDesktop(IntPtr hDesktop);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern bool EnumDesktopWindows(
 IntPtr hDesktop, EnumDesktopWindowsProc lpfn, IntPtr lParam);

 [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
 public static extern int GetWindowTextW(IntPtr hwnd, StringBuilder sb, int maxCount);

 [DllImport("user32.dll")]
 public static extern bool IsWindowVisible(IntPtr hwnd);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern int GetWindowLongW(IntPtr hwnd, int nIndex);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern bool GetWindowRect(IntPtr hwnd, out RECT rc);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern bool ScreenToClient(IntPtr hwnd, ref POINT pt);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

 [DllImport("user32.dll", SetLastError = true)]
 public static extern bool RedrawWindow(
 IntPtr hwnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

 [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
 public static extern bool CreateProcessW(
 string? lpApplicationName,
 string lpCommandLine,
 IntPtr lpProcessAttributes,
 IntPtr lpThreadAttributes,
 bool bInheritHandles,
 uint dwCreationFlags,
 IntPtr lpEnvironment,
 string? lpCurrentDirectory,
 ref STARTUPINFOW lpStartupInfo,
 out PROCESS_INFORMATION lpProcessInformation);

 [DllImport("kernel32.dll", SetLastError = true)]
 public static extern bool CloseHandle(IntPtr h);
}