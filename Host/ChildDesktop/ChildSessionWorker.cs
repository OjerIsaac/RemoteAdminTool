using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.ChildDesktop;

/// <summary>
/// Handles the two internal worker modes for Consented Side-by-Side Child Desktop:
/// 1. --launch-in-session &lt;sessionId&gt; &lt;pipeName&gt; &lt;parentPid&gt;
///    Runs briefly as SYSTEM (via fleeting 1-shot Task Scheduler job), calls Microsoft's
///    WTSQueryUserToken(sessionId) + CreateProcessAsUser to spawn --child-agent inside Child Session N,
///    and immediately exits.
/// 2. --child-agent &lt;pipeName&gt; &lt;parentPid&gt;
///    Runs inside Child Session N under the logged-in user's interactive token. Captures ONLY
///    Child Session N's desktop (~15 FPS JPEG) and injects Viewer mouse/keyboard via SendInput
///    ONLY inside Child Session N (100% isolated from Session 1's mouse cursor &amp; keyboard focus).
///    Auto-exits immediately if the Named Pipe closes or parentPid exits.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal static class ChildSessionWorker
{
    /// <summary>
    /// Runs under SYSTEM to launch Host.exe --child-agent inside the target Windows Child Session.
    /// Returns 0 on success or Win32 error code on failure.
    /// </summary>
    public static int LaunchWorkerInSession(uint targetSessionId, string pipeName, int parentPid)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return 2;

        IntPtr userToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;

        try
        {
            if (!ChildSessionInterop.WTSQueryUserToken(targetSessionId, out userToken))
                return Marshal.GetLastWin32Error();

            if (!ChildSessionInterop.DuplicateTokenEx(
                    userToken,
                    ChildSessionInterop.TOKEN_ALL_ACCESS,
                    IntPtr.Zero,
                    ChildSessionInterop.SecurityIdentification,
                    ChildSessionInterop.TokenPrimary,
                    out primaryToken))
            {
                return Marshal.GetLastWin32Error();
            }

            ChildSessionInterop.CreateEnvironmentBlock(out envBlock, primaryToken, false);

            var si = new ChildSessionInterop.STARTUPINFOW
            {
                cb = Marshal.SizeOf<ChildSessionInterop.STARTUPINFOW>(),
                lpDesktop = @"winsta0\default"
            };

            string cmdLine = $"\"{exePath}\" --child-agent \"{pipeName}\" {parentPid}";
            uint flags = ChildSessionInterop.CREATE_NO_WINDOW;
            if (envBlock != IntPtr.Zero)
                flags |= ChildSessionInterop.CREATE_UNICODE_ENVIRONMENT;

            if (!ChildSessionInterop.CreateProcessAsUserW(
                    primaryToken,
                    exePath,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    flags,
                    envBlock,
                    Path.GetDirectoryName(exePath),
                    ref si,
                    out var pi))
            {
                return Marshal.GetLastWin32Error();
            }

            ChildSessionInterop.CloseHandle(pi.hThread);
            ChildSessionInterop.CloseHandle(pi.hProcess);
            return 0;
        }
        finally
        {
            if (envBlock != IntPtr.Zero) ChildSessionInterop.DestroyEnvironmentBlock(envBlock);
            if (primaryToken != IntPtr.Zero) ChildSessionInterop.CloseHandle(primaryToken);
            if (userToken != IntPtr.Zero) ChildSessionInterop.CloseHandle(userToken);
        }
    }

    /// <summary>
    /// Runs INSIDE Child Session N: streams JPEG frames of Child Session N over the local Named Pipe
    /// and executes incoming mouse/keyboard events inside Child Session N only.
    /// </summary>
    public static async Task RunChildAgentAsync(string pipeName, int parentPid)
    {
        try
        {
            ChildSessionInterop.SetProcessDpiAwarenessContext(ChildSessionInterop.DpiAwarenessContextPerMonitorAwareV2);
        }
        catch { }

        using var cts = new CancellationTokenSource();

        // Watch parent Host.exe PID so this worker can NEVER outlive the primary Host
        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        using var p = Process.GetProcessById(parentPid);
                        if (p.HasExited)
                        {
                            cts.Cancel();
                            return;
                        }
                    }
                    catch
                    {
                        cts.Cancel();
                        return;
                    }
                    await Task.Delay(1000, cts.Token);
                }
            }
            catch { }
        });

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(10000, cts.Token);
        }
        catch
        {
            return;
        }

        var writeLock = new SemaphoreSlim(1, 1);
        var capture = new ScreenCapture();
        var input = new InputInjector();

        var sendTask = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested && pipe.IsConnected)
                {
                    try
                    {
                        var (w, h) = capture.GetScreenSize();
                        if (w > 0 && h > 0)
                        {
                            var jpeg = capture.CaptureFrameAsJpeg(quality: 65);
                            if (jpeg.Length > 0)
                            {
                                var buf = new byte[8 + jpeg.Length];
                                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), w);
                                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), h);
                                jpeg.CopyTo(buf.AsSpan(8));

                                await writeLock.WaitAsync(cts.Token);
                                try
                                {
                                    await MessageFraming.WriteFrameAsync(pipe, MessageType.FrameData, buf, cts.Token);
                                }
                                finally
                                {
                                    writeLock.Release();
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* transient desktop switch during logon */ }

                    await Task.Delay(66, cts.Token); // ~15 FPS
                }
            }
            catch { }
            finally
            {
                cts.Cancel();
            }
        });

        var recvTask = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested && pipe.IsConnected)
                {
                    var (type, payload) = await MessageFraming.ReadFrameAsync(pipe, cts.Token);
                    if (type == MessageType.Disconnect || type == MessageType.ChildDesktopStop)
                    {
                        cts.Cancel();
                        return;
                    }
                    if (type == MessageType.ChildDesktopInput)
                    {
                        var ev = JsonSerializer.Deserialize<ChildDesktopInputMessage>(payload);
                        ApplyInput(input, ev);
                    }
                }
            }
            catch { }
            finally
            {
                cts.Cancel();
            }
        });

        await Task.WhenAny(sendTask, recvTask);
        cts.Cancel();
        try { await Task.WhenAll(sendTask, recvTask); } catch { }
        writeLock.Dispose();
    }

    private static void ApplyInput(InputInjector injector, ChildDesktopInputMessage ev)
    {
        try
        {
            switch (ev.Kind)
            {
                case ChildDesktopInputKind.MouseMove:
                    injector.MoveMouse(ev.X, ev.Y);
                    break;

                case ChildDesktopInputKind.MouseDown:
                    injector.ClickMouse(MapButton(ev.Button), MouseButtonAction.Down, ev.X, ev.Y);
                    break;

                case ChildDesktopInputKind.MouseUp:
                    injector.ClickMouse(MapButton(ev.Button), MouseButtonAction.Up, ev.X, ev.Y);
                    break;

                case ChildDesktopInputKind.MouseWheel:
                    injector.MoveMouse(ev.X, ev.Y);
                    injector.ScrollMouse(ev.DeltaY);
                    break;

                case ChildDesktopInputKind.KeyDown:
                    if (ev.VirtualKeyCode > 0)
                        injector.SendKey(ev.VirtualKeyCode, KeyAction.Down);
                    break;

                case ChildDesktopInputKind.KeyUp:
                    if (ev.VirtualKeyCode > 0)
                        injector.SendKey(ev.VirtualKeyCode, KeyAction.Up);
                    break;
            }
        }
        catch { }
    }

    private static MouseButtonKind MapButton(byte b) => b switch
    {
        1 => MouseButtonKind.Right,
        2 => MouseButtonKind.Middle,
        _ => MouseButtonKind.Left
    };
}
