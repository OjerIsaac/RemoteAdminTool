// Host/AuxWorkspace/HostAuxWorkspaceService.cs
using System;
using AuxWorkspaceCore;
using System.Linq;
using AuxWorkspace;

namespace Host;

/// <summary>
/// Host-side plugin service. Owns one AuxWorkspaceEngine and translates
/// between the wire protocol (AuxWsMsg) and engine calls. The host app
/// provides a send callback; frames emitted by the engine are pushed to the
/// viewer through it. Thread-safe: engine events fire on threadpool threads,
/// so the send callback the host supplies must tolerate concurrent calls.
/// </summary>
public sealed class HostAuxWorkspaceService : IDisposable
{
 private readonly Action<byte, byte[]> _send;
 private readonly object _gate = new();
 private AuxWorkspaceEngine? _engine;

 public HostAuxWorkspaceService(Action<byte, byte[]> send)
 {
  _send = send ?? throw new ArgumentNullException(nameof(send));
 }

 /// <summary>Entry point for every plugin-range frame arriving from the viewer.</summary>
 public void HandleFromViewer(byte type, byte[] frame)
 {
  byte[] payload = AuxWsCodec.DecodePayload(frame);

  switch (type)
  {
  case AuxWsMsg.Start:
 {
  var req = payload.Length > 0
  ? AuxWsCodec.Decode<AuxWsStartRequest>(payload)
   : new AuxWsStartRequest(null);
  Start(req.LaunchCommand);
  break;
 }

  case AuxWsMsg.Stop:
 Stop();
  break;

  case AuxWsMsg.Launch:
  {
  var req = AuxWsCodec.Decode<AuxWsLaunchRequest>(payload);
 try
 {
   int pid;
   lock (_gate) pid = _engine!.Launch(req.CommandLine);
   SendLog($"launched pid {pid}: {req.CommandLine}");
 }
   catch (Exception ex)
 {
  SendLog("launch failed: " + ex.Message);
  }
  break;
  }

  case AuxWsMsg.Snapshot:
  {
  var req = AuxWsCodec.Decode<AuxWsSnapshotRequest>(payload);
  RunSnapshot((BrowserKind)req.Browser, req.Fresh);
  break;
  }

  case AuxWsMsg.Select:
 {
  var req = AuxWsCodec.Decode<AuxWsSelectRequest>(payload);
  lock (_gate) _engine?.SelectWindow((IntPtr)req.Hwnd);
  break;
  }

  case AuxWsMsg.Input:
  {
  var req = AuxWsCodec.Decode<AuxWsInputRequest>(payload);
   ApplyInput(req);
  break;
   }
  }
 }

 // ------------------------------------------------------------ control

 private void Start(string? launchCommand)
  {
 lock (_gate)
  {
  if (_engine is { IsRunning: true })
  {
  SendLog("aux workspace already running");
  return;
  }

  var engine = new AuxWorkspaceEngine();
 engine.FrameReady += OnFrame;
  engine.WindowListChanged += OnWindows;
   engine.Log += s => SendLog(s);

  try
 {
  engine.Start(launchCommand);
  }
  catch (Exception ex)
 {
  SendLog("start failed: " + ex.Message);
  engine.Dispose();
  return;
  }

  _engine = engine;
  SendLog("aux workspace started on host");
 }
  }

 private void Stop()
 {
  lock (_gate)
  {
  _engine?.Stop();
  _engine = null;
  SendLog("aux workspace stopped");
 }
 }

 private void RunSnapshot(BrowserKind browser, bool fresh)
 {
 try
  {
  if (ProfileSnapshot.IsRunning(browser))
 {
  SendLog($"closing {browser} to unlock profile databases...");
 ProfileSnapshot.CloseBrowser(browser);
  }

  (int files, long bytes, int failed) =
  ProfileSnapshot.Create(browser, fresh: fresh);

  if (files == 0 && failed == 0)
 {
   SendLog($"[{browser}] existing snapshot reused");
  }
  else
 {
 SendLog($"[{browser}] snapshot: {files} files, " +
    $"{bytes / (1024.0 * 1024.0):F1} MB, {failed} failed");
  }
  SendLog($"[{browser}] ready - use Launch with the snapshot command");
 }
  catch (Exception ex)
  {
  SendLog("snapshot failed: " + ex.Message);
 }
 }

 // -------------------------------------------------------------- input

 private void ApplyInput(AuxWsInputRequest r)
 {
 AuxWorkspaceEngine? engine;
  lock (_gate) engine = _engine;
  if (engine == null || !engine.IsRunning)
 return;

  IntPtr hwnd = (IntPtr)r.Hwnd;

 switch (r.Kind)
  {
  case "move":
  engine.ApplyMouse(hwnd, "move", r.X, r.Y);
  break;
 case "down":
  engine.ApplyMouse(hwnd, "down", r.X, r.Y);
  break;
 case "up":
  engine.ApplyMouse(hwnd, "up", r.X, r.Y);
  break;
  case "rdown":
  engine.ApplyMouse(hwnd, "rdown", r.X, r.Y);
  break;
  case "rup":
  engine.ApplyMouse(hwnd, "rup", r.X, r.Y);
  break;
  case "wheel":
  engine.ApplyMouse(hwnd, "wheel", r.X, r.Y, r.Delta);
 break;
  case "key":
  engine.ApplyKey(hwnd, r.Vk, r.Up);
  break;
  case "char" when r.Text is { Length: > 0 }:
 engine.ApplyChar(hwnd, r.Text[0]);
 break;
  }
 }

 // -------------------------------------------------------- engine events

 private void OnFrame(AuxWorkspaceFrame frame)
 {
  var msg = new AuxWsFrameMessage(
  frame.Hwnd.ToInt64(), frame.Width, frame.Height, frame.Jpeg);
  _send(AuxWsMsg.Frame, AuxWsCodec.Encode(AuxWsMsg.Frame, msg));
 }

 private void OnWindows(System.Collections.Generic.IReadOnlyList<WindowInfo> windows)
  {
  var msg = windows
  .Select(w => new AuxWsWindowInfo(w.Hwnd.ToInt64(), w.Title, w.Width, w.Height))
  .ToArray();
 _send(AuxWsMsg.WindowList, AuxWsCodec.Encode(AuxWsMsg.WindowList, msg));
 }

 private void SendLog(string text) =>
  _send(AuxWsMsg.Log, AuxWsCodec.Encode(AuxWsMsg.Log, new AuxWsLogMessage(text)));

 public void Dispose() => Stop();
}