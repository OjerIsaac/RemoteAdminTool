// AuxWorkspaceCore/AuxWorkspaceEngine.cs
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AuxWorkspaceCore;

public sealed record WindowInfo(IntPtr Hwnd, string Title, int Width, int Height);

public sealed record AuxWorkspaceFrame(IntPtr Hwnd, int Width, int Height, byte[] Jpeg);

/// <summary>
/// Orchestrates the auxiliary workspace loop: secondary desktop -> window
/// enumeration -> PrintWindow capture -> JPEG frames -> PostMessage input
/// injection. Transport-agnostic: raises events, the host (test bench,
/// named pipe, RMM) decides how to move the bytes.
/// </summary>
public sealed class AuxWorkspaceEngine : IDisposable
{
 private readonly object _gate = new();
 private AuxiliaryDesktop? _desktop;
 private CancellationTokenSource? _cts;
 private Task? _captureLoop;
 private IntPtr _selected;

 private int _intervalMs = 200; // 5 FPS default - PrintWindow of a browser is 10-30 ms

 public event Action<AuxWorkspaceFrame>? FrameReady;
 public event Action<IReadOnlyList<WindowInfo>>? WindowListChanged;
 public event Action<string>? Log;

 public bool IsRunning
 {
 get { lock (_gate) return _desktop != null; }
 }

 public IntPtr SelectedWindow => _selected;

 public int IntervalMs
 {
 get => _intervalMs;
 set => _intervalMs = Math.Clamp(value, 50, 2000);
 }

 /// <summary>Create the auxiliary desktop, optionally launch a first app, start streaming.</summary>
 public void Start(string? launchCommand = null)
 {
 lock (_gate)
 {
 if (_desktop != null)
 throw new InvalidOperationException("engine already running");

 _desktop = new AuxiliaryDesktop();
 Log?.Invoke($"workspace '{_desktop.Name}' created");

 if (!string.IsNullOrWhiteSpace(launchCommand))
 {
 int pid = _desktop.Launch(launchCommand);
 Log?.Invoke($"launched pid {pid}: {launchCommand}");
 }

 _cts = new CancellationTokenSource();
 _captureLoop = Task.Run(() => CaptureLoop(_cts.Token));
 }
 }

 /// <summary>Launch an additional app into the auxiliary desktop while running.</summary>
 public int Launch(string commandLine)
 {
 lock (_gate)
 {
 if (_desktop == null)
 throw new InvalidOperationException("engine not started");
 return _desktop.Launch(commandLine);
 }
 }

 /// <summary>Debug: display the auxiliary desktop on the physical monitor.</summary>
 public void Peek(bool on)
 {
 lock (_gate) _desktop?.Peek(on);
 }

 public void SelectWindow(IntPtr hwnd) => _selected = hwnd;

 // ------------------------------------------------------------ capture

 private void CaptureLoop(CancellationToken ct)
 {
 int listTick = 0;

 while (!ct.IsCancellationRequested)
 {
 try
 {
 AuxiliaryDesktop? desktop = _desktop;
 if (desktop == null || desktop.Handle == IntPtr.Zero)
 break;

 List<WindowInfo> windows = EnumerateWindows(desktop.Handle);

 // Auto-select: keep current if alive, else biggest window.
 if (_selected == IntPtr.Zero || !windows.Any(w => w.Hwnd == _selected))
 {
 _selected = windows
 .OrderByDescending(w => (long)w.Width * w.Height)
 .Select(w => w.Hwnd)
 .FirstOrDefault();
 }

 // Refresh the window list ~1x per second (every 5th tick at 200 ms).
 if (++listTick % 5 == 0 && windows.Count > 0)
 WindowListChanged?.Invoke(windows);

 if (_selected != IntPtr.Zero && TryCapture(_selected, out AuxWorkspaceFrame? frame))
 FrameReady?.Invoke(frame);
 }
 catch (Exception ex)
 {
 Log?.Invoke("capture error: " + ex.Message);
 }

 try { Task.Delay(_intervalMs, ct).Wait(ct); }
 catch (OperationCanceledException) { break; }
 }
 }

 private static List<WindowInfo> EnumerateWindows(IntPtr hdesk)
 {
 var list = new List<WindowInfo>();

 NativeMethods.EnumDesktopWindows(hdesk, (hwnd, lp) =>
 {
 try
 {
 if (!NativeMethods.IsWindowVisible(hwnd))
 return true;

 int style = NativeMethods.GetWindowLongW(hwnd, NativeMethods.GWL_STYLE);
 if ((style & NativeMethods.WS_CAPTION) != NativeMethods.WS_CAPTION)
 return true;

 var sb = new StringBuilder(256);
 _ = NativeMethods.GetWindowTextW(hwnd, sb, 256);
 if (sb.Length == 0)
 return true;

 if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rc))
 return true;

 int w = rc.Right - rc.Left;
 int h = rc.Bottom - rc.Top;
 if (w <= 0 || h <= 0)
 return true;

 list.Add(new WindowInfo(hwnd, sb.ToString(), w, h));
 }
 catch
 {
 // a window dying mid-enumeration must not kill the loop
 }
 return true;
 }, IntPtr.Zero);

 return list;
 }

 private bool TryCapture(IntPtr hwnd, out AuxWorkspaceFrame frame)
 {
 frame = null!;

 if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rc))
 return false;

 int w = rc.Right - rc.Left;
 int h = rc.Bottom - rc.Top;
 if (w <= 0 || h <= 0 || w > 8192 || h > 8192)
 return false;

 // Nudge the window to repaint - first frames on a freshly created
 // desktop can otherwise be black until the app paints on its own.
 _ = NativeMethods.RedrawWindow(
 hwnd, IntPtr.Zero, IntPtr.Zero,
 NativeMethods.RDW_INVALIDATE | NativeMethods.RDW_UPDATENOW |
 NativeMethods.RDW_ALLCHILDREN | NativeMethods.RDW_FRAME);

 using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
 using (Graphics g = Graphics.FromImage(bmp))
 {
 IntPtr hdc = g.GetHdc();
 bool ok = NativeMethods.PrintWindow(hwnd, hdc, NativeMethods.PW_RENDERFULLCONTENT);
 g.ReleaseHdc(hdc);
 if (!ok)
 return false;
 }

 using var ms = new MemoryStream();
 using var encParams = new EncoderParameters(1);
 encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 60L);

 ImageCodecInfo jpegCodec = ImageCodecInfo.GetImageEncoders()
 .First(c => c.FormatID == ImageFormat.Jpeg.Guid);

 bmp.Save(ms, jpegCodec, encParams);

 frame = new AuxWorkspaceFrame(hwnd, w, h, ms.ToArray());
 return true;
 }

 // -------------------------------------------------------------- input

 // PostMessage-based input: works from ANY thread, needs no
 // SetThreadDesktop juggling, and never touches the user's physical
 // input queue. Coordinates arrive image-relative (window-relative);
 // convert to client-relative for the message lParam.

 public void ApplyMouse(IntPtr hwnd, string action, int x, int y, int wheelDelta = 0)
 {
 if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rc))
 return;

 var pt = new NativeMethods.POINT { X = rc.Left + x, Y = rc.Top + y };
 _ = NativeMethods.ScreenToClient(hwnd, ref pt);

 IntPtr lp = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));

 (uint msg, IntPtr wp) = action switch
 {
 "move" => (NativeMethods.WM_MOUSEMOVE, IntPtr.Zero),
 "down" => (NativeMethods.WM_LBUTTONDOWN, (IntPtr)0x0001),
 "up" => (NativeMethods.WM_LBUTTONUP, IntPtr.Zero),
 "rdown" => (NativeMethods.WM_RBUTTONDOWN, (IntPtr)0x0002),
 "rup" => (NativeMethods.WM_RBUTTONUP, IntPtr.Zero),
 "wheel" => (NativeMethods.WM_MOUSEWHEEL, (IntPtr)((wheelDelta & 0xFFFF) << 16)),
 _ => (0u, IntPtr.Zero)
 };

 if (msg != 0)
 _ = NativeMethods.PostMessageW(hwnd, msg, wp, lp);
 }

 public void ApplyChar(IntPtr hwnd, char c)
 => _ = NativeMethods.PostMessageW(hwnd, NativeMethods.WM_CHAR, (IntPtr)c, IntPtr.Zero);

 public void ApplyKey(IntPtr hwnd, int vk, bool up)
 => _ = NativeMethods.PostMessageW(
 hwnd,
 up ? NativeMethods.WM_KEYUP : NativeMethods.WM_KEYDOWN,
 (IntPtr)vk,
 up ? unchecked((IntPtr)0xC0000001) : (IntPtr)0x00000001);

 // -------------------------------------------------------------- stop

 public void Stop()
 {
 lock (_gate)
 {
 if (_desktop == null)
 return;

 _cts?.Cancel();
 try { _captureLoop?.Wait(3000); }
 catch { /* aggregate or cancelled */ }

 _desktop.KillChildren();
 _desktop.Dispose();
 _desktop = null;
 _selected = IntPtr.Zero;
 Log?.Invoke("aux workspace stopped, desktop released");
 }
 }

 public void Dispose() => Stop();
}