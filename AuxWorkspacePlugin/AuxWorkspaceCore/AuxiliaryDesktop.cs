// AuxWorkspaceCore/AuxiliaryDesktop.cs
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AuxWorkspaceCore;

/// <summary>
/// Owns a secondary win32 desktop object (win32k tagDESKTOP under WinSta0)
/// and every process launched into it. Applications on this desktop run in
/// a fully isolated interactive session that is independent of the
/// currently displayed desktop - nothing is composited to a monitor unless
/// explicitly requested via <see cref="Peek"/> for debugging.
/// </summary>
public sealed class AuxiliaryDesktop : IDisposable
{
 public const string DefaultName = "AuxWorkspace";

 private IntPtr _hdesk;
 private readonly List<int> _childPids = new();

 public string Name { get; }
 public IntPtr Handle => _hdesk;
 public IReadOnlyList<int> ChildProcessIds => _childPids;

 public AuxiliaryDesktop(string name = DefaultName)
 {
 Name = name;
 _hdesk = NativeMethods.CreateDesktopW(
 name, IntPtr.Zero, IntPtr.Zero, 0,
 NativeMethods.DESKTOP_ALL, IntPtr.Zero);

 if (_hdesk == IntPtr.Zero)
 throw new Win32Exception("CreateDesktopW failed");
 }

 /// <summary>
 /// Launch a process INTO this desktop. The only trick that matters:
 /// STARTUPINFO.lpDesktop. The child's threads bind to this desktop on
 /// their first GUI call. No elevation, no driver, no session tricks.
 /// </summary>
 public int Launch(string commandLine)
 {
 if (_hdesk == IntPtr.Zero)
 throw new ObjectDisposedException(nameof(AuxiliaryDesktop));

 var si = new NativeMethods.STARTUPINFOW
 {
 cb = (uint)Marshal.SizeOf<NativeMethods.STARTUPINFOW>(),
 lpDesktop = Name
 };

 if (!NativeMethods.CreateProcessW(
 null, commandLine, IntPtr.Zero, IntPtr.Zero,
 false, 0, IntPtr.Zero, null, ref si, out var pi))
 {
 throw new Win32Exception($"CreateProcessW failed for: {commandLine}");
 }

 _ = NativeMethods.CloseHandle(pi.hThread);
 _ = NativeMethods.CloseHandle(pi.hProcess);
 _childPids.Add(pi.dwProcessId);
 return pi.dwProcessId;
 }

 /// <summary>
 /// Terminate everything we launched. Must happen BEFORE disposing the
 /// desktop handle, otherwise orphaned processes keep the desktop object
 /// alive and leak it until they exit.
 /// </summary>
 public void KillChildren()
 {
 foreach (int pid in _childPids)
 {
 try
 {
 using Process p = Process.GetProcessById(pid);
 if (!p.HasExited)
 p.Kill(entireProcessTree: true);
 }
 catch
 {
 // process already exited or access denied - nothing to do
 }
 }
 _childPids.Clear();
 }

 /// <summary>
 /// Debug helper: display this workspace on the physical monitor. While
 /// active it receives the physical mouse/keyboard - call again with
 /// <c>false</c> to return to the default desktop.
 /// </summary>
 public void Peek(bool on)
 {
 if (on)
 {
 _ = NativeMethods.SwitchDesktop(_hdesk);
 }
 else
 {
 IntPtr hDefault = NativeMethods.OpenInputDesktop(0, false, NativeMethods.DESKTOP_ALL);
 if (hDefault != IntPtr.Zero)
 {
 _ = NativeMethods.SwitchDesktop(hDefault);
 _ = NativeMethods.CloseHandle(hDefault);
 }
 }
 }

 public void Dispose()
 {
 if (_hdesk != IntPtr.Zero)
 {
 _ = NativeMethods.CloseDesktop(_hdesk);
 _hdesk = IntPtr.Zero;
 }
 }
}