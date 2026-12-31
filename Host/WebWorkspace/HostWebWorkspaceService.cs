using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Forms;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.WebWorkspace;

/// <summary>
/// Manages a consented, visible side-by-side Chromium browser window (Microsoft Edge or Chrome)
/// controlled exclusively via loopback-only Chrome DevTools Protocol (CDP).
///
/// Key guarantees:
/// - 100% independent input: uses CDP Input.dispatchMouseEvent / Input.dispatchKeyEvent
///   (never calls Win32 SendInput - the Host user's mouse cursor &amp; keyboard focus are untouched).
/// - Visible side-by-side: launches in a normal visible app window on the right half of the screen
///   so the local Host user sees everything live and can close the window (X) anytime to end access.
/// - Isolated profile: uses a dedicated profile folder under %LocalAppData%\RemoteAdminTool\WebWorkspaceProfile
///   and NEVER touches or reads the Host user's personal browser profile, cookies, or passwords.
/// - Loopback-only: binds DevTools strictly to 127.0.0.1 on an ephemeral port.
/// </summary>
public sealed class HostWebWorkspaceService : IDisposable
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromHours(4);
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private const string SameWindowPopupScript = """
        (function() {
            if (window.__ratWsGuard) return;
            window.__ratWsGuard = true;
            const origOpen = window.open;
            window.open = function(url) {
                try {
                    if (typeof url === 'string' && /^https?:\/\//i.test(url.trim())) {
                        window.location.assign(url.trim());
                        return window;
                    }
                } catch {}
                return null;
            };
            document.addEventListener('click', function(e) {
                try {
                    const a = e.target && e.target.closest ? e.target.closest('a[target="_blank"]') : null;
                    if (a && a.href && /^https?:\/\//i.test(a.href)) {
                        e.preventDefault();
                        window.location.assign(a.href);
                    }
                } catch {}
            }, true);
        })();
        """;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _cdpSendLock = new(1, 1);

    private Guid _activeWorkspaceId = Guid.Empty;
    private string _activeOperatorId = "";
    private string _activeOperatorDisplayName = "";
    private string _currentUrl = WebWorkspaceProtocol.DefaultUrl;
    private string _pageTitle = "Web Workspace";
    private int _viewportWidth = 960;
    private int _viewportHeight = 680;
    private double _pageScaleFactor = 1.0;
    private double _offsetTop;
    private volatile bool _isActive;
    private volatile bool _inputEnabled = true;
    private int _mouseButtonsMask;
    private int _cdpCommandId;

    private Process? _browserProcess;
    private ClientWebSocket? _cdpWs;
    private CancellationTokenSource? _sessionCts;
    private Channel<byte[]>? _frameChannel;

    private Func<byte[], CancellationToken, Task>? _sendFrameAsync;
    private Func<WebWorkspaceStatusMessage, CancellationToken, Task>? _sendStatusAsync;
    private Action<string, bool>? _onEnded; // (reason, revokedByHost)

    public bool IsActive => _isActive;
    public bool InputEnabled => _inputEnabled;
    public string ActiveWorkspaceIdString => _activeWorkspaceId == Guid.Empty ? "" : _activeWorkspaceId.ToString("D");
    public string ActiveOperatorDisplayName => _activeOperatorDisplayName;
    public string CurrentUrl => _currentUrl;

    public event EventHandler<(bool IsActive, string? OperatorDisplayName, string? CurrentUrl, bool InputEnabled)>? StateChanged;

    public static string GetProfileDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RemoteAdminTool",
            "WebWorkspaceProfile");

    public static string? FindSupportedBrowserPath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
        };

        foreach (var path in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;
        }
        return null;
    }

    /// <summary>
    /// Launches the visible side-by-side browser window, attaches CDP over 127.0.0.1,
    /// and starts hardware-accelerated screencast streaming.
    /// </summary>
    public async Task<(bool Success, string? Error, int Width, int Height)> StartAsync(
        Guid workspaceId,
        string operatorId,
        string operatorDisplayName,
        string initialUrl,
        Func<byte[], CancellationToken, Task> sendFrameAsync,
        Func<WebWorkspaceStatusMessage, CancellationToken, Task> sendStatusAsync,
        Action<string, bool> onEnded,
        CancellationToken ct)
    {
        // Stop any previous workspace cleanly first
        await StopAsync(notifyEnded: false);

        var browserPath = FindSupportedBrowserPath();
        if (browserPath is null)
            return (false, "No supported browser (Microsoft Edge or Google Chrome) was found on this Host.", 0, 0);

        var (urlOk, safeUrl, urlErr) = WebWorkspaceProtocol.TryNormalizeSafeUrl(initialUrl);
        if (!urlOk)
            return (false, urlErr ?? "Disallowed initial URL.", 0, 0);

        int debugPort = AllocateFreeLoopbackPort();
        var profileDir = GetProfileDirectory();
        Directory.CreateDirectory(profileDir);

        // Position visibly on the right half of the primary working area (below the 46px control strip)
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int winW = Math.Clamp(area.Width / 2, 640, area.Width - 16);
        int winH = Math.Clamp(area.Height - 54, 480, area.Height - 54);
        int winX = Math.Max(area.Left, area.Right - winW - 4);
        int winY = area.Top + 48;

        Process? proc = null;
        string? wsUrl = null;
        ClientWebSocket? ws = null;
        try
        {
            (proc, wsUrl) = await LaunchAndConnectAsync(browserPath, profileDir, debugPort, winX, winY, winW, winH, safeUrl, ct);

            // Fallback: if an orphaned browser process was still holding WebWorkspaceProfile, retry with a fresh session dir
            if (string.IsNullOrWhiteSpace(wsUrl))
            {
                if (proc is not null) TryKillProcess(proc);
                debugPort = AllocateFreeLoopbackPort();
                var fallbackDir = Path.Combine(Path.GetTempPath(), $"RemoteAdminWebWorkspace_{workspaceId:N}"[..36]);
                Directory.CreateDirectory(fallbackDir);
                (proc, wsUrl) = await LaunchAndConnectAsync(browserPath, fallbackDir, debugPort, winX, winY, winW, winH, safeUrl, ct);
            }

            if (proc is null || string.IsNullOrWhiteSpace(wsUrl))
            {
                if (proc is not null) TryKillProcess(proc);
                return (false, "Browser launched, but DevTools page target did not become ready in time. Please retry.", 0, 0);
            }

            ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            await ws.ConnectAsync(new Uri(wsUrl), ct);

            var sessionCts = new CancellationTokenSource();
            var frameChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

            lock (_stateLock)
            {
                _activeWorkspaceId = workspaceId;
                _activeOperatorId = operatorId;
                _activeOperatorDisplayName = operatorDisplayName;
                _currentUrl = safeUrl;
                _pageTitle = "Web Workspace";
                _viewportWidth = Math.Max(320, winW - 16);
                _viewportHeight = Math.Max(240, winH - 40);
                _pageScaleFactor = 1.0;
                _offsetTop = 0.0;
                _inputEnabled = true;
                _mouseButtonsMask = 0;
                _cdpCommandId = 0;
                _browserProcess = proc;
                _cdpWs = ws;
                _sessionCts = sessionCts;
                _frameChannel = frameChannel;
                _sendFrameAsync = sendFrameAsync;
                _sendStatusAsync = sendStatusAsync;
                _onEnded = onEnded;
                _isActive = true;
            }

            proc.Exited += (_, _) =>
            {
                if (_isActive && _activeWorkspaceId == workspaceId)
                {
                    _ = Task.Run(() => HandleExternalClosureAsync(workspaceId, "Web Workspace window was closed by the local user on Host."));
                }
            };

            // Start CDP receive loop, frame sender loop, and 4-hour consent expiry watcher
            _ = Task.Run(() => CdpReceiveLoopAsync(workspaceId, ws, sessionCts.Token));
            _ = Task.Run(() => FrameSenderLoopAsync(frameChannel.Reader, sendFrameAsync, sessionCts.Token));
            _ = Task.Run(() => MonitorSessionExpiryAsync(workspaceId, sessionCts.Token));

            // Enable Page domain, harden downloads/popups, and start hardware-accelerated screencast
            await SendCdpCommandAsync("Page.enable", null, sessionCts.Token);
            await SendCdpCommandAsync("Page.setDownloadBehavior", new { behavior = "deny" }, sessionCts.Token);
            await SendCdpCommandAsync("Page.addScriptToEvaluateOnNewDocument", new { source = SameWindowPopupScript }, sessionCts.Token);
            await SendCdpCommandAsync("Runtime.evaluate", new { expression = SameWindowPopupScript }, sessionCts.Token);
            await SendCdpCommandAsync("Page.startScreencast", new
            {
                format = "jpeg",
                quality = 65,
                maxWidth = 1280,
                maxHeight = 900,
                everyNthFrame = 1
            }, sessionCts.Token);

            RaiseStateChanged();
            return (true, null, _viewportWidth, _viewportHeight);
        }
        catch (Exception ex)
        {
            ws?.Dispose();
            if (proc is not null) TryKillProcess(proc);
            return (false, $"Failed to start Web Workspace: {ex.Message}", 0, 0);
        }
    }

    public void ToggleInputEnabled()
    {
        if (!_isActive) return;
        _inputEnabled = !_inputEnabled;
        RaiseStateChanged();
        _ = SendCurrentStatusAsync(_inputEnabled
            ? "Host user resumed remote input."
            : "Host user paused remote input (View Only).");
    }

    public async Task ApplyInputAsync(WebWorkspaceInputMessage input, CancellationToken ct)
    {
        if (!_isActive || !_inputEnabled) return;
        if (!Guid.TryParse(input.WorkspaceId, out var wid) || wid != _activeWorkspaceId) return;

        try
        {
            double scale = _pageScaleFactor > 0.01 ? _pageScaleFactor : 1.0;
            double cx = Math.Max(0, input.X / scale);
            double cy = Math.Max(0, (input.Y - _offsetTop) / scale);

            switch (input.Kind)
            {
                case WebWorkspaceInputKind.MouseMove:
                    await SendCdpCommandAsync("Input.dispatchMouseEvent", new
                    {
                        type = "mouseMoved",
                        x = cx,
                        y = cy,
                        modifiers = input.Modifiers,
                        buttons = _mouseButtonsMask
                    }, ct);
                    break;

                case WebWorkspaceInputKind.MouseDown:
                {
                    var btnName = MapMouseButton(input.Button, out int bit);
                    _mouseButtonsMask |= bit;
                    await SendCdpCommandAsync("Input.dispatchMouseEvent", new
                    {
                        type = "mousePressed",
                        x = cx,
                        y = cy,
                        button = btnName,
                        buttons = _mouseButtonsMask,
                        clickCount = Math.Clamp(input.ClickCount, 1, 3),
                        modifiers = input.Modifiers
                    }, ct);
                    break;
                }

                case WebWorkspaceInputKind.MouseUp:
                {
                    var btnName = MapMouseButton(input.Button, out int bit);
                    _mouseButtonsMask &= ~bit;
                    await SendCdpCommandAsync("Input.dispatchMouseEvent", new
                    {
                        type = "mouseReleased",
                        x = cx,
                        y = cy,
                        button = btnName,
                        buttons = _mouseButtonsMask,
                        clickCount = 1,
                        modifiers = input.Modifiers
                    }, ct);
                    break;
                }

                case WebWorkspaceInputKind.MouseWheel:
                    await SendCdpCommandAsync("Input.dispatchMouseEvent", new
                    {
                        type = "mouseWheel",
                        x = cx,
                        y = cy,
                        deltaX = input.DeltaX,
                        deltaY = input.DeltaY,
                        modifiers = input.Modifiers
                    }, ct);
                    break;

                case WebWorkspaceInputKind.KeyDown:
                    await SendCdpCommandAsync("Input.dispatchKeyEvent", new
                    {
                        type = "rawKeyDown",
                        windowsVirtualKeyCode = input.VirtualKeyCode,
                        nativeVirtualKeyCode = input.VirtualKeyCode,
                        key = string.IsNullOrEmpty(input.Key) ? "" : input.Key,
                        code = string.IsNullOrEmpty(input.Code) ? "" : input.Code,
                        modifiers = input.Modifiers
                    }, ct);

                    // Enter key submits forms/newlines cleanly when accompanied by a char event
                    if (input.VirtualKeyCode == 13)
                    {
                        await SendCdpCommandAsync("Input.dispatchKeyEvent", new
                        {
                            type = "char",
                            text = "\r",
                            unmodifiedText = "\r",
                            windowsVirtualKeyCode = 13,
                            modifiers = input.Modifiers
                        }, ct);
                    }
                    break;

                case WebWorkspaceInputKind.TextInput:
                    if (!string.IsNullOrEmpty(input.Text))
                    {
                        // Input.insertText is cleaner & more reliable across React/Slack/Google Docs editors
                        await SendCdpCommandAsync("Input.insertText", new
                        {
                            text = input.Text
                        }, ct);
                    }
                    break;

                case WebWorkspaceInputKind.KeyUp:
                    await SendCdpCommandAsync("Input.dispatchKeyEvent", new
                    {
                        type = "keyUp",
                        windowsVirtualKeyCode = input.VirtualKeyCode,
                        nativeVirtualKeyCode = input.VirtualKeyCode,
                        key = string.IsNullOrEmpty(input.Key) ? "" : input.Key,
                        code = string.IsNullOrEmpty(input.Code) ? "" : input.Code,
                        modifiers = input.Modifiers
                    }, ct);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[WebWorkspace] Input dispatch error: {ex.Message}");
        }
    }

    public async Task ApplyCommandAsync(WebWorkspaceCommandMessage cmd, CancellationToken ct)
    {
        if (!_isActive) return;
        if (!Guid.TryParse(cmd.WorkspaceId, out var wid) || wid != _activeWorkspaceId) return;

        // Navigation / profile commands also respect input pause (Read-Only mode blocks navigation changes)
        if (!_inputEnabled && cmd.Kind != WebWorkspaceCommandKind.Reload)
            return;

        try
        {
            switch (cmd.Kind)
            {
                case WebWorkspaceCommandKind.Navigate:
                {
                    var (ok, safeUrl, err) = WebWorkspaceProtocol.TryNormalizeSafeUrl(cmd.Url);
                    if (!ok)
                    {
                        await SendCurrentStatusAsync(err ?? "Blocked disallowed URL.");
                        return;
                    }
                    _currentUrl = safeUrl;
                    RaiseStateChanged();
                    await SendCdpCommandAsync("Page.navigate", new { url = safeUrl }, ct);
                    break;
                }

                case WebWorkspaceCommandKind.Back:
                    await SendCdpCommandAsync("Runtime.evaluate", new { expression = "window.history.back()" }, ct);
                    break;

                case WebWorkspaceCommandKind.Forward:
                    await SendCdpCommandAsync("Runtime.evaluate", new { expression = "window.history.forward()" }, ct);
                    break;

                case WebWorkspaceCommandKind.Reload:
                    await SendCdpCommandAsync("Page.reload", new { ignoreCache = false }, ct);
                    break;

                case WebWorkspaceCommandKind.ClearProfile:
                    await SendCdpCommandAsync("Network.clearBrowserCookies", null, ct);
                    await SendCdpCommandAsync("Storage.clearDataForOrigin", new
                    {
                        origin = "*",
                        storageTypes = "all"
                    }, ct);
                    await SendCurrentStatusAsync("Workspace cookies & site data cleared.");
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[WebWorkspace] Command {cmd.Kind} error: {ex.Message}");
        }
    }

    public async Task StopAsync(string reason = "Stopped.", bool revokedByHost = false, bool notifyEnded = true)
    {
        Process? proc;
        ClientWebSocket? ws;
        CancellationTokenSource? cts;
        Channel<byte[]>? channel;
        Action<string, bool>? onEnded;
        bool wasActive;

        lock (_stateLock)
        {
            wasActive = _isActive;
            _isActive = false;
            _activeWorkspaceId = Guid.Empty;
            _activeOperatorId = "";
            _activeOperatorDisplayName = "";
            _mouseButtonsMask = 0;

            proc = _browserProcess;
            ws = _cdpWs;
            cts = _sessionCts;
            channel = _frameChannel;
            onEnded = _onEnded;

            _browserProcess = null;
            _cdpWs = null;
            _sessionCts = null;
            _frameChannel = null;
            _sendFrameAsync = null;
            _sendStatusAsync = null;
            _onEnded = null;
        }

        try { cts?.Cancel(); } catch { }
        try { channel?.Writer.TryComplete(); } catch { }

        if (ws is not null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(500);
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopped", closeCts.Token);
                }
            }
            catch { }
            try { ws.Dispose(); } catch { }
        }

        if (proc is not null)
        {
            TryKillProcess(proc);
            try { proc.Dispose(); } catch { }
        }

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

    private async Task HandleExternalClosureAsync(Guid workspaceId, string reason)
    {
        if (!_isActive || _activeWorkspaceId != workspaceId) return;
        await StopAsync(reason, revokedByHost: true, notifyEnded: true);
    }

    private async Task CdpReceiveLoopAsync(Guid workspaceId, ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream(128 * 1024);

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    if (result.Count > 0)
                        ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                    continue;

                ProcessCdpMessage(workspaceId, ms.GetBuffer().AsSpan(0, (int)ms.Length), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[WebWorkspace] CDP receive ended: {ex.Message}");
        }
        finally
        {
            if (_isActive && _activeWorkspaceId == workspaceId)
            {
                await HandleExternalClosureAsync(workspaceId, "Web Workspace window was closed on Host.");
            }
        }
    }

    private void ProcessCdpMessage(Guid workspaceId, ReadOnlySpan<byte> utf8Json, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray());
            var root = doc.RootElement;
            if (!root.TryGetProperty("method", out var methodProp))
                return;

            var method = methodProp.GetString();
            if (method == "Page.screencastFrame" && root.TryGetProperty("params", out var p))
            {
                int sessionId = p.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetInt32() : 0;

                // Acknowledge immediately so Chromium keeps delivering frames with natural backpressure
                _ = SendCdpCommandAsync("Page.screencastFrameAck", new { sessionId }, ct);

                if (!p.TryGetProperty("data", out var dataProp))
                    return;

                var b64 = dataProp.GetString();
                if (string.IsNullOrEmpty(b64))
                    return;

                int vw = _viewportWidth;
                int vh = _viewportHeight;
                if (p.TryGetProperty("metadata", out var meta))
                {
                    if (meta.TryGetProperty("deviceWidth", out var dw) && dw.TryGetDouble(out var dwVal) && dwVal > 0)
                        vw = (int)Math.Round(dwVal);
                    if (meta.TryGetProperty("deviceHeight", out var dh) && dh.TryGetDouble(out var dhVal) && dhVal > 0)
                        vh = (int)Math.Round(dhVal);
                    if (meta.TryGetProperty("pageScaleFactor", out var psf) && psf.TryGetDouble(out var psfVal) && psfVal > 0.01)
                        _pageScaleFactor = psfVal;
                    if (meta.TryGetProperty("offsetTop", out var ot) && ot.TryGetDouble(out var otVal) && otVal >= 0)
                        _offsetTop = otVal;
                }

                _viewportWidth = vw;
                _viewportHeight = vh;

                var jpegBytes = Convert.FromBase64String(b64);
                var packed = WebWorkspaceFrameCodec.Pack(workspaceId, vw, vh, jpegBytes);
                _frameChannel?.Writer.TryWrite(packed);
            }
            else if (method == "Page.frameNavigated" && root.TryGetProperty("params", out var navParams) &&
                     navParams.TryGetProperty("frame", out var frame))
            {
                // Top-level frame has no parentId
                if (!frame.TryGetProperty("parentId", out _))
                {
                    var url = frame.TryGetProperty("url", out var u) ? u.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        _currentUrl = url;
                        RaiseStateChanged();
                        _ = SendCurrentStatusAsync(null);
                    }
                }
            }
            else if (method == "Page.navigatedWithinDocument" && root.TryGetProperty("params", out var spaParams))
            {
                var url = spaParams.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    _currentUrl = url;
                    RaiseStateChanged();
                    _ = SendCurrentStatusAsync(null);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WebWorkspace] CDP message parse warning: {ex.Message}");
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
            Console.WriteLine($"[WebWorkspace] Frame sender ended: {ex.Message}");
        }
    }

    private async Task SendCdpCommandAsync(string method, object? parameters, CancellationToken ct)
    {
        var ws = _cdpWs;
        if (ws is null || ws.State != WebSocketState.Open) return;

        int id = Interlocked.Increment(ref _cdpCommandId);
        byte[] payload = parameters is null
            ? JsonSerializer.SerializeToUtf8Bytes(new { id, method })
            : JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });

        await _cdpSendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(payload, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _cdpSendLock.Release();
        }
    }

    private async Task SendCurrentStatusAsync(string? note)
    {
        var send = _sendStatusAsync;
        if (!_isActive || send is null) return;

        var status = new WebWorkspaceStatusMessage(
            WebWorkspaceProtocol.ProtocolVersion,
            ActiveWorkspaceIdString,
            IsActive: _isActive,
            InputEnabled: _inputEnabled,
            CurrentUrl: _currentUrl,
            PageTitle: _pageTitle,
            ViewportWidth: _viewportWidth,
            ViewportHeight: _viewportHeight,
            Message: note);
        try
        {
            await send(status, CancellationToken.None);
        }
        catch { }
    }

    private void RaiseStateChanged()
    {
        StateChanged?.Invoke(this, (_isActive, _activeOperatorDisplayName, _currentUrl, _inputEnabled));
    }

    private async Task MonitorSessionExpiryAsync(Guid workspaceId, CancellationToken ct)
    {
        try
        {
            await Task.Delay(DefaultSessionLifetime, ct);
            if (_isActive && _activeWorkspaceId == workspaceId)
            {
                await HandleExternalClosureAsync(workspaceId,
                    $"Web Workspace consent expired after {(int)DefaultSessionLifetime.TotalHours} hours.");
            }
        }
        catch (OperationCanceledException) { }
    }

    private static async Task<(Process? Proc, string? WsUrl)> LaunchAndConnectAsync(
        string browserPath, string profileDir, int debugPort,
        int winX, int winY, int winW, int winH, string safeUrl, CancellationToken ct)
    {
        var args = string.Join(" ", new[]
        {
            $"--user-data-dir=\"{profileDir}\"",
            $"--remote-debugging-port={debugPort}",
            "--remote-debugging-address=127.0.0.1",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-sync",
            "--disable-default-apps",
            "--disable-background-mode",
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding",
            "--deny-permission-prompts",
            "--disable-features=msEdgeSidebarV2",
            $"--window-position={winX},{winY}",
            $"--window-size={winW},{winH}",
            $"--app=\"{safeUrl}\""
        });

        var psi = new ProcessStartInfo
        {
            FileName = browserPath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = false
        };

        var proc = Process.Start(psi);
        if (proc is null) return (null, null);

        proc.EnableRaisingEvents = true;
        var wsUrl = await WaitForPageWebSocketUrlAsync(debugPort, proc, ct);
        return (proc, wsUrl);
    }

    private static async Task<string?> WaitForPageWebSocketUrlAsync(int port, Process proc, CancellationToken ct)
    {
        var endpoint = $"http://127.0.0.1:{port}/json/list";
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (proc.HasExited)
                return null;

            try
            {
                using var resp = await _http.GetAsync(endpoint, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            var type = item.TryGetProperty("type", out var t) ? t.GetString() : null;
                            var wsUrl = item.TryGetProperty("webSocketDebuggerUrl", out var w) ? w.GetString() : null;
                            if (string.Equals(type, "page", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(wsUrl))
                            {
                                return wsUrl;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Browser still booting DevTools endpoint
            }

            await Task.Delay(150, ct);
        }

        return null;
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string MapMouseButton(byte button, out int maskBit) => button switch
    {
        1 => (maskBit = 2) == 2 ? "right" : "right",
        2 => (maskBit = 4) == 4 ? "middle" : "middle",
        _ => (maskBit = 1) == 1 ? "left" : "left"
    };

    private static void TryKillProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    public void Dispose()
    {
        try { StopAsync(notifyEnded: false).GetAwaiter().GetResult(); } catch { }
        _cdpSendLock.Dispose();
    }
}
