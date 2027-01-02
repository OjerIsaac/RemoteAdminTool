using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Channels;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.ChildDesktop;

/// <summary>
/// Orchestrates a Consented Side-by-Side Windows Child Desktop session on the Host:
/// 1. Validates Windows Pro/Enterprise/Server capability &amp; calls WTSEnableChildSessions(true).
/// 2. Opens the visible side-by-side ChildSessionForm (MsRdpClient10/11/12 with ConnectToChildSession=true).
/// 3. Detects the active Child Windows SessionId via WTSGetChildSessionId().
/// 4. Spawns Host.exe --child-agent inside Child Session N over an ACL-protected local Named Pipe.
/// 5. Bridges live JPEG frames and independent mouse/keyboard input between Viewer and Child Session N,
///    enforcing Host Pause Input, Stop &amp; Close revocation, and 4-hour consent expiration.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public sealed class HostChildDesktopService : IDisposable
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromHours(4);
    private const string LauncherTaskName = "RemoteAdminChildLauncher";

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _pipeWriteLock = new(1, 1);

    private Guid _activeSessionId = Guid.Empty;
    private string _activeOperatorId = "";
    private string _activeOperatorDisplayName = "";
    private int _childWindowsSessionId;
    private int _width = 1024;
    private int _height = 720;
    private volatile bool _isActive;
    private volatile bool _inputEnabled = true;

    private ChildSessionForm? _form;
    private NamedPipeServerStream? _pipeServer;
    private CancellationTokenSource? _sessionCts;
    private Channel<byte[]>? _frameChannel;

    private Func<byte[], CancellationToken, Task>? _sendFrameAsync;
    private Func<ChildDesktopStatusMessage, CancellationToken, Task>? _sendStatusAsync;
    private Action<string, bool>? _onEnded;

    public bool IsActive => _isActive;
    public bool InputEnabled => _inputEnabled;
    public string ActiveSessionIdString => _activeSessionId == Guid.Empty ? "" : _activeSessionId.ToString("D");

    public event EventHandler<(bool IsActive, string? OperatorDisplayName, int ChildWindowsSessionId, bool InputEnabled)>? StateChanged;

    /// <summary>
    /// Phase 1: Validates capability, opens the visible side-by-side Child Session window,
    /// waits for Child Session N to start, and connects the in-session capture/input worker via Named Pipe.
    /// Does NOT emit video frames yet so HostAgent can send ChildDesktopApproval first.
    /// </summary>
    public async Task<(bool Success, string? Error, int ChildWindowsSessionId, int Width, int Height)> StartAsync(
        Guid sessionId,
        string operatorId,
        string operatorDisplayName,
        int requestedWidth,
        int requestedHeight,
        Func<byte[], CancellationToken, Task> sendFrameAsync,
        Func<ChildDesktopStatusMessage, CancellationToken, Task> sendStatusAsync,
        Action<string, bool> onEnded,
        CancellationToken ct)
    {
        await StopAsync(notifyEnded: false);

        var (supported, clsid, capErr) = ChildSessionInterop.CheckAndEnableCapability();
        if (!supported || string.IsNullOrWhiteSpace(clsid))
            return (false, capErr ?? "Windows Child Sessions are not supported on this Host.", 0, 0, 0);

        var (svcOk, svcErr) = await ChildSessionInterop.EnsureTermServiceRunningAsync(ct);
        if (!svcOk)
            return (false, svcErr ?? "Remote Desktop Services (TermService) could not be started.", 0, 0, 0);

        var (w, h) = ChildDesktopProtocol.ClampSize(requestedWidth, requestedHeight);
        uint primarySessionId = ChildSessionInterop.GetCurrentSessionId();
        string pipeName = $"RemoteAdminChild_{sessionId:N}";

        string? activeXError = null;
        bool formClosedEarly = false;
        bool loginCompleted = false;

        // 1. Open the visible side-by-side ChildSessionForm on a dedicated ApartmentState.STA thread
        //    (COM ActiveX MsRdpClient strictly requires STA, whereas Host's async Main runs on MTA)
        var formReadyTcs = new TaskCompletionSource<ChildSessionForm>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staThread = new Thread(() =>
        {
            try
            {
                System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
            }
            catch { }

            try
            {
                var f = new ChildSessionForm(clsid, operatorDisplayName, w, h);
                f.ConnectionError += (_, err) => activeXError = err;
                f.LoginCompleted += (_, _) => loginCompleted = true;
                f.StopRequested += (_, _) =>
                {
                    formClosedEarly = true;
                    if (_isActive && _activeSessionId == sessionId)
                        _ = Task.Run(() => StopAsync("Stopped by local user on Host.", revokedByHost: true, notifyEnded: true));
                };
                f.ToggleInputRequested += (_, _) => ToggleInputEnabled();
                f.Shown += (_, _) => formReadyTcs.TrySetResult(f);

                System.Windows.Forms.Application.Run(f);
            }
            catch (Exception ex)
            {
                formReadyTcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "ChildSessionStaUi"
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();

        ChildSessionForm? form = null;
        try
        {
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openCts.CancelAfter(TimeSpan.FromSeconds(10));
            form = await formReadyTcs.Task.WaitAsync(openCts.Token);
        }
        catch (Exception ex)
        {
            return (false, $"Failed to open Child Desktop window on Host: {ex.Message}", 0, 0, 0);
        }

        // 2. Wait for Windows to create the Child Session (up to 15 seconds)
        uint childWinSessionId = 0;
        DateTime? firstSeenSessionUtc = null;
        var sessionDeadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < sessionDeadline && !ct.IsCancellationRequested)
        {
            if (formClosedEarly)
            {
                CloseFormSafely(form);
                return (false, "Child Desktop window was closed by the local Host user.", 0, 0, 0);
            }
            if (!string.IsNullOrWhiteSpace(activeXError))
            {
                CloseFormSafely(form);
                return (false, activeXError, 0, 0, 0);
            }

            if (ChildSessionInterop.WTSGetChildSessionId(out uint sid) && sid > 0 && sid != primarySessionId)
            {
                firstSeenSessionUtc ??= DateTime.UtcNow;
                if (loginCompleted || (DateTime.UtcNow - firstSeenSessionUtc.Value).TotalSeconds >= 2.0)
                {
                    childWinSessionId = sid;
                    break;
                }
            }

            await Task.Delay(250, ct);
        }

        if (childWinSessionId == 0)
        {
            string diag = GetFormDiagnosticsSafely(form);
            CloseFormSafely(form);
            return (false,
                $"Windows Child Session did not start within 15 seconds. Ensure this Windows account has a password set and Group Policy allows Child Sessions. [Diag: {diag}]",
                0, 0, 0);
        }

        // 3. Create ACL-protected local Named Pipe server for Child Session worker
        NamedPipeServerStream? pipeServer = null;
        try
        {
            pipeServer = CreateSecurePipeServer(pipeName);

            // Launch fleeting SYSTEM Task Scheduler helper to spawn --child-agent inside childWinSessionId
            var (launched, launchErr) = LaunchChildWorkerViaTaskScheduler(childWinSessionId, pipeName, Environment.ProcessId);
            if (!launched)
            {
                pipeServer.Dispose();
                CloseFormSafely(form);
                return (false, launchErr ?? "Could not start Child Session worker inside Child Session.", 0, 0, 0);
            }

            // Wait up to 12 seconds for --child-agent inside Child Session N to connect
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(12));
            await pipeServer.WaitForConnectionAsync(connectCts.Token);
        }
        catch (OperationCanceledException)
        {
            pipeServer?.Dispose();
            CloseFormSafely(form);
            TryLogoffChildSession(childWinSessionId);
            return (false, "Child Session started, but the in-session capture worker did not connect in time.", 0, 0, 0);
        }
        catch (Exception ex)
        {
            pipeServer?.Dispose();
            CloseFormSafely(form);
            TryLogoffChildSession(childWinSessionId);
            return (false, $"Child Session pipe setup failed: {ex.Message}", 0, 0, 0);
        }

        var sessionCts = new CancellationTokenSource();
        var frameChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        lock (_stateLock)
        {
            _activeSessionId = sessionId;
            _activeOperatorId = operatorId;
            _activeOperatorDisplayName = operatorDisplayName;
            _childWindowsSessionId = (int)childWinSessionId;
            _width = w;
            _height = h;
            _inputEnabled = true;
            _form = form;
            _pipeServer = pipeServer;
            _sessionCts = sessionCts;
            _frameChannel = frameChannel;
            _sendFrameAsync = sendFrameAsync;
            _sendStatusAsync = sendStatusAsync;
            _onEnded = onEnded;
            _isActive = true;
        }

        UpdateFormHeaderSafely(form, operatorDisplayName, (int)childWinSessionId, true);
        RaiseStateChanged();

        return (true, null, (int)childWinSessionId, w, h);
    }

    /// <summary>
    /// Phase 2: Called right AFTER HostAgent sends ChildDesktopApproval so RelayServer and Viewer
    /// accept the very first frame. Starts the Named Pipe reader, frame sender, and 4-hour expiry timer.
    /// </summary>
    public void StartStreaming()
    {
        var cts = _sessionCts;
        var pipe = _pipeServer;
        var channel = _frameChannel;
        var sendFrame = _sendFrameAsync;
        var sessionId = _activeSessionId;

        if (!_isActive || cts is null || pipe is null || channel is null || sendFrame is null || sessionId == Guid.Empty)
            return;

        _ = Task.Run(() => PipeReceiveLoopAsync(sessionId, pipe, channel.Writer, cts.Token));
        _ = Task.Run(() => FrameSenderLoopAsync(channel.Reader, sendFrame, cts.Token));
        _ = Task.Run(() => MonitorSessionExpiryAsync(sessionId, cts.Token));
    }

    public void ToggleInputEnabled()
    {
        if (!_isActive) return;
        _inputEnabled = !_inputEnabled;
        UpdateFormHeaderSafely(_form, _activeOperatorDisplayName, _childWindowsSessionId, _inputEnabled);
        RaiseStateChanged();
        _ = SendCurrentStatusAsync(_inputEnabled
            ? "Host user resumed remote Child Desktop input."
            : "Host user paused remote Child Desktop input (View Only).");
    }

    public async Task ApplyInputAsync(ChildDesktopInputMessage input, CancellationToken ct)
    {
        if (!_isActive || !_inputEnabled) return;
        if (!Guid.TryParse(input.SessionId, out var sid) || sid != _activeSessionId) return;

        var pipe = _pipeServer;
        if (pipe is null || !pipe.IsConnected) return;

        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(input);
            await _pipeWriteLock.WaitAsync(ct);
            try
            {
                if (pipe.IsConnected)
                    await MessageFraming.WriteFrameAsync(pipe, MessageType.ChildDesktopInput, payload, ct);
            }
            finally
            {
                _pipeWriteLock.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[ChildDesktop] Input forward error: {ex.Message}");
        }
    }

    public async Task StopAsync(string reason = "Stopped.", bool revokedByHost = false, bool notifyEnded = true)
    {
        ChildSessionForm? form;
        NamedPipeServerStream? pipe;
        CancellationTokenSource? cts;
        Channel<byte[]>? channel;
        Action<string, bool>? onEnded;
        int childWinSid;
        bool wasActive;

        lock (_stateLock)
        {
            wasActive = _isActive;
            _isActive = false;
            _activeSessionId = Guid.Empty;
            _activeOperatorId = "";
            _activeOperatorDisplayName = "";
            childWinSid = _childWindowsSessionId;
            _childWindowsSessionId = 0;

            form = _form;
            pipe = _pipeServer;
            cts = _sessionCts;
            channel = _frameChannel;
            onEnded = _onEnded;

            _form = null;
            _pipeServer = null;
            _sessionCts = null;
            _frameChannel = null;
            _sendFrameAsync = null;
            _sendStatusAsync = null;
            _onEnded = null;
        }

        try { cts?.Cancel(); } catch { }
        try { channel?.Writer.TryComplete(); } catch { }

        if (pipe is not null)
        {
            try
            {
                if (pipe.IsConnected)
                {
                    using var stopCts = new CancellationTokenSource(300);
                    await MessageFraming.WriteFrameAsync(pipe, MessageType.Disconnect, Array.Empty<byte>(), stopCts.Token);
                }
            }
            catch { }
            try { pipe.Dispose(); } catch { }
        }

        CloseFormSafely(form);

        if (childWinSid > 0)
            TryLogoffChildSession((uint)childWinSid);

        try { cts?.Dispose(); } catch { }

        if (wasActive)
        {
            RaiseStateChanged();
            if (notifyEnded)
            {
                try { onEnded?.Invoke(reason, revokedByHost); } catch { }
            }
        }
    }

    private async Task PipeReceiveLoopAsync(
        Guid sessionId,
        NamedPipeServerStream pipe,
        ChannelWriter<byte[]> writer,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var (type, payload) = await MessageFraming.ReadFrameAsync(pipe, ct);
                if (type == MessageType.FrameData && payload.Length > 8)
                {
                    int w = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
                    int h = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4));
                    if (w > 0 && h > 0)
                    {
                        _width = w;
                        _height = h;
                        var packed = ChildDesktopFrameCodec.Pack(sessionId, w, h, payload.AsSpan(8));
                        writer.TryWrite(packed);
                    }
                }
                else if (type == MessageType.Disconnect)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[ChildDesktop] Pipe read ended: {ex.Message}");
        }
        finally
        {
            if (_isActive && _activeSessionId == sessionId)
            {
                await StopAsync("Child Desktop session ended on Host.", revokedByHost: true, notifyEnded: true);
            }
        }
    }

    private static async Task FrameSenderLoopAsync(
        ChannelReader<byte[]> reader,
        Func<byte[], CancellationToken, Task> sendFrameAsync,
        CancellationToken ct)
    {
        try
        {
            await foreach (var packed in reader.ReadAllAsync(ct))
            {
                await sendFrameAsync(packed, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[ChildDesktop] Frame sender ended: {ex.Message}");
        }
    }

    private async Task MonitorSessionExpiryAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            await Task.Delay(DefaultSessionLifetime, ct);
            if (_isActive && _activeSessionId == sessionId)
            {
                await StopAsync(
                    $"Child Desktop consent expired after {(int)DefaultSessionLifetime.TotalHours} hours.",
                    revokedByHost: true,
                    notifyEnded: true);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SendCurrentStatusAsync(string? note)
    {
        var send = _sendStatusAsync;
        if (!_isActive || send is null) return;

        var status = new ChildDesktopStatusMessage(
            ChildDesktopProtocol.ProtocolVersion,
            ActiveSessionIdString,
            IsActive: _isActive,
            InputEnabled: _inputEnabled,
            ChildWindowsSessionId: _childWindowsSessionId,
            Width: _width,
            Height: _height,
            Message: note);
        try { await send(status, CancellationToken.None); } catch { }
    }

    private void RaiseStateChanged() =>
        StateChanged?.Invoke(this, (_isActive, _activeOperatorDisplayName, _childWindowsSessionId, _inputEnabled));

    private static NamedPipeServerStream CreateSecurePipeServer(string pipeName)
    {
        var ps = new PipeSecurity();
        var currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
            ps.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            64 * 1024,
            64 * 1024,
            ps);
    }

    private static (bool Success, string? Error) LaunchChildWorkerViaTaskScheduler(uint childSessionId, string pipeName, int parentPid)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "Host executable path could not be resolved.");

        try
        {
            string taskRun = $"\\\"{exePath}\\\" --launch-in-session {childSessionId} {pipeName} {parentPid}";
            int createCode = RunSchtasks($"/Create /TN \"{LauncherTaskName}\" /TR \"{taskRun}\" /SC ONCE /ST 00:00 /RU SYSTEM /RL HIGHEST /F");
            if (createCode != 0)
                return (false, $"Failed to schedule Child Session worker launcher (schtasks exit {createCode}). Ensure Host runs as Administrator.");

            int runCode = RunSchtasks($"/Run /TN \"{LauncherTaskName}\"");
            if (runCode != 0)
                return (false, $"Failed to run Child Session worker launcher (schtasks exit {runCode}).");

            return (true, null);
        }
        finally
        {
            // Always clean up the fleeting one-shot launcher task immediately
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                try { RunSchtasks($"/Delete /TN \"{LauncherTaskName}\" /F"); } catch { }
            });
        }
    }

    private static int RunSchtasks(string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (proc is null) return -1;
        proc.WaitForExit(5000);
        return proc.ExitCode;
    }

    private static string GetFormDiagnosticsSafely(ChildSessionForm? form)
    {
        if (form is null || form.IsDisposed) return "form-disposed";
        try
        {
            if (form.IsHandleCreated && form.InvokeRequired)
                return (string)form.Invoke(new Func<string>(() => form.GetConnectionDiagnostics()));
            return form.GetConnectionDiagnostics();
        }
        catch (Exception ex)
        {
            return $"diag-invoke-err:{ex.Message}";
        }
    }

    private static void CloseFormSafely(ChildSessionForm? form)
    {
        if (form is null || form.IsDisposed) return;
        try
        {
            if (form.IsHandleCreated && form.InvokeRequired)
                form.BeginInvoke(new Action(() => form.CloseProgrammatically()));
            else
                form.CloseProgrammatically();
        }
        catch { }
    }

    private static void UpdateFormHeaderSafely(ChildSessionForm? form, string opName, int childSid, bool inputEnabled)
    {
        if (form is null || form.IsDisposed) return;
        try
        {
            if (form.IsHandleCreated && form.InvokeRequired)
                form.BeginInvoke(new Action(() => form.UpdateHeader(opName, childSid, inputEnabled)));
            else
                form.UpdateHeader(opName, childSid, inputEnabled);
        }
        catch { }
    }

    private static void TryLogoffChildSession(uint sessionId)
    {
        try
        {
            if (sessionId > 0)
                ChildSessionInterop.WTSLogoffSession(IntPtr.Zero, (int)sessionId, false);
        }
        catch { }
    }

    public void Dispose()
    {
        try { StopAsync(notifyEnded: false).GetAwaiter().GetResult(); } catch { }
        _pipeWriteLock.Dispose();
    }
}
