using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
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
/// - 100% independent input: uses CDP Input.dispatchMouseEvent / Input.dispatchKeyEvent / Input.insertText
///   (never calls Win32 SendInput - the Host user's mouse cursor &amp; keyboard focus are untouched).
/// - Visible side-by-side: launches in a normal visible app window on the right half of the screen
///   so the local Host user sees everything live and can close the window (X) anytime to end access.
///   (WebWorkspaceSwitches.HideBrowserWindowFromHost = true launches it fully off-screen instead.)
/// - Isolated profile: uses a dedicated profile folder under %LocalAppData%\RemoteAdminTool\WebWorkspaceProfile
///   and NEVER touches or reads the Host user's personal browser profile, cookies, or passwords.
/// - Loopback-only: binds DevTools strictly to 127.0.0.1 on an ephemeral port.
/// - Obfuscar-safe: uses explicit Dictionary payloads instead of anonymous types for all CDP JSON.
/// - Reliable live streaming: combines Page.startScreencast with an immediate &amp; adaptive
///   Page.captureScreenshot fallback pump so static pages and all GPU/Edge versions render reliably.
/// </summary>
public sealed class HostWebWorkspaceService : IDisposable
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromHours(4);
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private const string SameWindowPopupScript = """
        (function() {
            if (window.__ratWsGuard) return;
            window.__ratWsGuard = true;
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
    private readonly ConcurrentDictionary<int, byte> _screenshotCmdIds = new();
    private readonly ConcurrentDictionary<int, byte> _metricsCmdIds = new();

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
    private long _lastScreencastFrameTicks;
    private long _lastActivityTicks;
    private int _screenshotInFlight;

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
    /// Phase 1: Launches the side-by-side browser window and connects CDP over 127.0.0.1.
    /// Window placement is controlled by WebWorkspaceSwitches.HideBrowserWindowFromHost:
    ///   false -> visible on the right half of the primary working area (original behavior).
    ///   true  -> launched completely off-screen; the Host user sees nothing, but CDP
    ///            screencast streaming and remote input keep working identically.
    /// Does NOT start sending video frames yet so HostAgent can send WebWorkspaceApproval first
    /// (eliminating the race where RelayServer/Viewer dropped early frames).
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

        // Window placement:
        //  - Visible mode (default production): right half of the primary working area,
        //    below the 46px control strip, so the Host user sees everything live.
        //  - Hidden mode (WebWorkspaceSwitches.HideBrowserWindowFromHost = true): pushed
        //    completely off the right edge of the working area so the Host user sees no
        //    window at all. CDP rendering/screencast is unaffected by off-screen placement
        //    because --disable-backgrounding-occluded-windows and
        //    --disable-renderer-backgrounding keep the renderer painting at full rate.
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        int winW = Math.Clamp(area.Width / 2, 640, area.Width - 16);
        int winH = Math.Clamp(area.Height - 54, 480, area.Height - 54);
        int winX = Math.Max(area.Left, area.Right - winW - 4);
        int winY = area.Top + 48;

        if (WebWorkspaceSwitches.HideBrowserWindowFromHost)
        {
            winX = area.Right + winW + 80; // fully off-screen to the right of the working area
            winY = area.Top;
        }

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

            _screenshotCmdIds.Clear();
            _metricsCmdIds.Clear();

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
                Interlocked.Exchange(ref _lastScreencastFrameTicks, 0);
                Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
                Interlocked.Exchange(ref _screenshotInFlight, 0);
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

            // Start CDP receive loop, frame sender loop, taskbar icon cleanup, and 4-hour consent expiry watcher
            _ = Task.Run(() => CdpReceiveLoopAsync(workspaceId, ws, sessionCts.Token));
            _ = Task.Run(() => FrameSenderLoopAsync(frameChannel.Reader, sendFrameAsync, sessionCts.Token));
            _ = Task.Run(() => MonitorSessionExpiryAsync(workspaceId, sessionCts.Token));
            _ = Task.Run(() => SuppressTaskbarButtonAsync(workspaceId, proc.Id, sessionCts.Token));

            // Enable Page domain + harden downloads/popups before approval returns
            await SendCdpCommandAsync("Page.enable", null, sessionCts.Token);
            await SendCdpCommandAsync("Page.setDownloadBehavior", new Dictionary<string, object?>
            {
                ["behavior"] = "deny"
            }, sessionCts.Token);
            await SendCdpCommandAsync("Page.addScriptToEvaluateOnNewDocument", new Dictionary<string, object?>
            {
                ["source"] = SameWindowPopupScript
            }, sessionCts.Token);
            await SendCdpCommandAsync("Runtime.evaluate", new Dictionary<string, object?>
            {
                ["expression"] = SameWindowPopupScript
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

    /// <summary>
    /// Phase 2: Called right AFTER HostAgent has transmitted WebWorkspaceApproval so RelayServer
    /// and Viewer are ready to receive every frame. Starts Page.startScreencast plus an immediate
    /// and adaptive Page.captureScreenshot fallback pump.
    /// </summary>
    public async Task StartStreamingAsync(CancellationToken ct)
    {
        var sessionCts = _sessionCts;
        var workspaceId = _activeWorkspaceId;
        if (!_isActive || sessionCts is null || workspaceId == Guid.Empty) return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionCts.Token);

        await RequestLayoutMetricsAsync(linked.Token);
        await SendCdpCommandAsync("Page.startScreencast", new Dictionary<string, object?>
        {
            ["format"] = "jpeg",
            ["quality"] = 65,
            ["maxWidth"] = 1280,
            ["maxHeight"] = 900,
            ["everyNthFrame"] = 1
        }, linked.Token);

        // Immediately push an initial screenshot + start adaptive fallback pump
        _ = Task.Run(() => ScreenshotFallbackLoopAsync(workspaceId, sessionCts.Token));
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

        Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

        try
        {
            double scale = _pageScaleFactor > 0.01 ? _pageScaleFactor : 1.0;
            double cx = Math.Max(0, input.X / scale);
            double cy = Math.Max(0, (input.Y - _offsetTop) / scale);

            switch (input.Kind)
            {
                case WebWorkspaceInputKind.MouseMove:
                    await SendCdpCommandAsync("Input.dispatchMouseEvent", new Dictionary<string, object?>
                    {
                        ["type"] = "mouseMoved",
                        ["x"] = cx,
                        ["y"] = cy,
                        ["modifiers"] = input.Modifiers,
                        ["buttons"] = _mouseButtonsMask
                    }, ct);
                    break;

                case WebWorkspaceInputKind.MouseDown:
                {
                    var btnName = MapMouseButton(input.Button, out int bit);
                    _mouseButtonsMask |= bit;
                    await SendCdpCommandAsync("Input.dispatchMouseEvent", new Dictionary<string, object?>
                    {
                        ["type"] = "mousePressed",
                        ["x"] = cx,
                        ["y"] = cy,
                        ["button"] = btnName,
                        ["buttons"] = _mouseButtonsMask,
                        ["clickCount"] = Math.Clamp(input.ClickCount, 1, 3),
                        ["modifiers"] = input.Modifiers
                    }, ct);
                    break;
                }

                case WebWorkspaceInputKind.MouseUp:
                {
                    var btnName = MapMouseButton(input.Button, out int bit);
                    _mouseButtonsMask &= ~bit;
                    await SendCdpCommandAsync("Input.dispatchMouseEvent", new Dictionary<string, object?>
                    {
                        ["type"] = "mouseReleased",
                        ["x"] = cx,
                        ["y"] = cy,
                        ["button"] = btnName,
                        ["buttons"] = _mouseButtonsMask,
                        ["clickCount"] = 1,
                        ["modifiers"] = input.Modifiers
                    }, ct);
                    break;
                }

                case WebWorkspaceInputKind.MouseWheel:
                    await SendCdpCommandAsync("Input.dispatchMouseEvent", new Dictionary<string, object?>
                    {
                        ["type"] = "mouseWheel",
                        ["x"] = cx,
                        ["y"] = cy,
                        ["deltaX"] = input.DeltaX,
                        ["deltaY"] = input.DeltaY,
                        ["modifiers"] = input.Modifiers
                    }, ct);
                    break;

                case WebWorkspaceInputKind.KeyDown:
                    await SendCdpCommandAsync("Input.dispatchKeyEvent", new Dictionary<string, object?>
                    {
                        ["type"] = "rawKeyDown",
                        ["windowsVirtualKeyCode"] = input.VirtualKeyCode,
                        ["nativeVirtualKeyCode"] = input.VirtualKeyCode,
                        ["key"] = string.IsNullOrEmpty(input.Key) ? "" : input.Key,
                        ["code"] = string.IsNullOrEmpty(input.Code) ? "" : input.Code,
                        ["modifiers"] = input.Modifiers
                    }, ct);

                    // Enter key submits forms/newlines cleanly when accompanied by a char event
                    if (input.VirtualKeyCode == 13)
                    {
                        await SendCdpCommandAsync("Input.dispatchKeyEvent", new Dictionary<string, object?>
                        {
                            ["type"] = "char",
                            ["text"] = "\r",
                            ["unmodifiedText"] = "\r",
                            ["windowsVirtualKeyCode"] = 13,
                            ["modifiers"] = input.Modifiers
                        }, ct);
                    }
                    break;

                case WebWorkspaceInputKind.TextInput:
                    if (!string.IsNullOrEmpty(input.Text))
                    {
                        // Input.insertText is cleaner & more reliable across React/Slack/Google Docs editors
                        await SendCdpCommandAsync("Input.insertText", new Dictionary<string, object?>
                        {
                            ["text"] = input.Text
                        }, ct);
                    }
                    break;

                case WebWorkspaceInputKind.KeyUp:
                    await SendCdpCommandAsync("Input.dispatchKeyEvent", new Dictionary<string, object?>
                    {
                        ["type"] = "keyUp",
                        ["windowsVirtualKeyCode"] = input.VirtualKeyCode,
                        ["nativeVirtualKeyCode"] = input.VirtualKeyCode,
                        ["key"] = string.IsNullOrEmpty(input.Key) ? "" : input.Key,
                        ["code"] = string.IsNullOrEmpty(input.Code) ? "" : input.Code,
                        ["modifiers"] = input.Modifiers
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

        Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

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
                    await SendCdpCommandAsync("Page.navigate", new Dictionary<string, object?>
                    {
                        ["url"] = safeUrl
                    }, ct);
                    break;
                }

                case WebWorkspaceCommandKind.Back:
                    await SendCdpCommandAsync("Runtime.evaluate", new Dictionary<string, object?>
                    {
                        ["expression"] = "window.history.back()"
                    }, ct);
                    break;

                case WebWorkspaceCommandKind.Forward:
                    await SendCdpCommandAsync("Runtime.evaluate", new Dictionary<string, object?>
                    {
                        ["expression"] = "window.history.forward()"
                    }, ct);
                    break;

                case WebWorkspaceCommandKind.Reload:
                    await SendCdpCommandAsync("Page.reload", new Dictionary<string, object?>
                    {
                        ["ignoreCache"] = false
                    }, ct);
                    await RequestScreenshotAsync(ct);
                    break;

                case WebWorkspaceCommandKind.ClearProfile:
                {
                    // Clear all cookies, browser cache, origin storage (exact origin + wildcard), and in-page storage
                    await SendCdpCommandAsync("Storage.clearCookies", null, ct);
                    await SendCdpCommandAsync("Network.clearBrowserCookies", null, ct);
                    await SendCdpCommandAsync("Network.clearBrowserCache", null, ct);

                    if (Uri.TryCreate(_currentUrl, UriKind.Absolute, out var curUri) &&
                        (curUri.Scheme == Uri.UriSchemeHttp || curUri.Scheme == Uri.UriSchemeHttps))
                    {
                        var origin = curUri.GetLeftPart(UriPartial.Authority);
                        await SendCdpCommandAsync("Storage.clearDataForOrigin", new Dictionary<string, object?>
                        {
                            ["origin"] = origin,
                            ["storageTypes"] = "all"
                        }, ct);
                    }

                    await SendCdpCommandAsync("Storage.clearDataForOrigin", new Dictionary<string, object?>
                    {
                        ["origin"] = "*",
                        ["storageTypes"] = "all"
                    }, ct);

                    await SendCdpCommandAsync("Runtime.evaluate", new Dictionary<string, object?>
                    {
                        ["expression"] = "try { localStorage.clear(); sessionStorage.clear(); } catch {}"
                    }, ct);

                    // Reload page ignoring cache so the cleared/logged-out state appears immediately
                    await SendCdpCommandAsync("Page.reload", new Dictionary<string, object?>
                    {
                        ["ignoreCache"] = true
                    }, ct);
                    await SendCurrentStatusAsync("Workspace cookies, cache & site data cleared.");
                    await Task.Delay(350, ct);
                    await RequestScreenshotAsync(ct);
                    break;
                }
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

        _screenshotCmdIds.Clear();
        _metricsCmdIds.Clear();
        Interlocked.Exchange(ref _screenshotInFlight, 0);

        try { cts?.Cancel(); } catch { }
        try { channel?.Writer.TryComplete(); } catch { }

        if (ws is not null)
        {
            // 1. Ask Chromium cleanly via CDP Browser.close so ALL windows/tabs/helper processes exit
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    using var closeCmdCts = new CancellationTokenSource(400);
                    var closeEnvelope = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
                    {
                        ["id"] = Interlocked.Increment(ref _cdpCommandId),
                        ["method"] = "Browser.close"
                    });
                    await ws.SendAsync(closeEnvelope, WebSocketMessageType.Text, true, closeCmdCts.Token);
                }
            }
            catch { }

            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(400);
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopped", closeCts.Token);
                }
            }
            catch { }
            try { ws.Dispose(); } catch { }
        }

        if (proc is not null)
        {
            try { proc.WaitForExit(500); } catch { }
            TryKillProcess(proc);
            try { proc.Dispose(); } catch { }
        }

        // 2. Sweep any detached Edge/Chrome child processes holding our isolated workspace profile
        //    (strictly matched by profile folder name so the Host user's personal browser is NEVER touched)
        KillLingeringWorkspaceBrowserProcesses();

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

    /// <summary>
    /// Guarantees the Viewer always receives crisp live frames even on completely static pages
    /// or GPU/Edge builds where Page.startScreencast pauses between paints:
    /// - Pushes immediate initial captures at launch (0ms, 400ms, 1000ms).
    /// - While Page.startScreencast is actively flowing, stays silent (zero wasted bandwidth).
    /// - Whenever Page.startScreencast has not emitted a frame recently, grabs a JPEG via Page.captureScreenshot.
    /// </summary>
    private async Task ScreenshotFallbackLoopAsync(Guid workspaceId, CancellationToken ct)
    {
        try
        {
            // Immediate startup captures so Viewer renders the page right away
            await RequestScreenshotAsync(ct);
            await Task.Delay(350, ct);
            if (_isActive && _activeWorkspaceId == workspaceId)
            {
                await RequestLayoutMetricsAsync(ct);
                await RequestScreenshotAsync(ct);
            }

            while (!ct.IsCancellationRequested && _isActive && _activeWorkspaceId == workspaceId)
            {
                var nowTicks = DateTime.UtcNow.Ticks;
                var lastScreencastTicks = Interlocked.Read(ref _lastScreencastFrameTicks);
                var lastActivityTicks = Interlocked.Read(ref _lastActivityTicks);

                var msSinceScreencast = lastScreencastTicks == 0
                    ? double.MaxValue
                    : TimeSpan.FromTicks(nowTicks - lastScreencastTicks).TotalMilliseconds;
                var msSinceActivity = TimeSpan.FromTicks(nowTicks - lastActivityTicks).TotalMilliseconds;

                // If screencast is actively flowing (< 450 ms old), no fallback capture needed
                if (msSinceScreencast > 450)
                {
                    await RequestLayoutMetricsAsync(ct);
                    await RequestScreenshotAsync(ct);
                }

                // Faster polling (~180 ms -> ~5-6 FPS) right after Viewer input/navigation if screencast is idle;
                // gentle 900 ms refresh when completely idle.
                int delayMs = (msSinceScreencast > 450 && msSinceActivity < 3000) ? 180 : 900;
                await Task.Delay(delayMs, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[WebWorkspace] Fallback screenshot loop ended: {ex.Message}");
        }
    }

    private async Task RequestLayoutMetricsAsync(CancellationToken ct)
    {
        if (!_isActive) return;
        int id = await SendCdpCommandAsync("Page.getLayoutMetrics", null, ct);
        if (id > 0)
            _metricsCmdIds[id] = 1;
    }

    private async Task RequestScreenshotAsync(CancellationToken ct)
    {
        if (!_isActive) return;
        if (Interlocked.CompareExchange(ref _screenshotInFlight, 1, 0) != 0)
            return;

        int id = await SendCdpCommandAsync("Page.captureScreenshot", new Dictionary<string, object?>
        {
            ["format"] = "jpeg",
            ["quality"] = 70
        }, ct);

        if (id > 0)
            _screenshotCmdIds[id] = 1;
        else
            Interlocked.Exchange(ref _screenshotInFlight, 0);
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

            // 1. Handle CDP command responses (Page.captureScreenshot, Page.getLayoutMetrics, or errors)
            if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out int respId))
            {
                bool wasShot = _screenshotCmdIds.TryRemove(respId, out _);
                bool wasMetrics = _metricsCmdIds.TryRemove(respId, out _);
                if (wasShot)
                    Interlocked.Exchange(ref _screenshotInFlight, 0);

                if (root.TryGetProperty("error", out var errObj))
                {
                    var errMsg = errObj.TryGetProperty("message", out var em) ? em.GetString() : errObj.ToString();
                    Console.WriteLine($"[WebWorkspace] CDP error (id={respId}): {errMsg}");
                    return;
                }

                if (wasShot && root.TryGetProperty("result", out var shotRes) &&
                    shotRes.TryGetProperty("data", out var shotData))
                {
                    var b64 = shotData.GetString();
                    if (!string.IsNullOrEmpty(b64))
                    {
                        var jpegBytes = Convert.FromBase64String(b64);
                        var packed = WebWorkspaceFrameCodec.Pack(workspaceId, _viewportWidth, _viewportHeight, jpegBytes);
                        _frameChannel?.Writer.TryWrite(packed);
                    }
                }
                else if (wasMetrics && root.TryGetProperty("result", out var metRes))
                {
                    if (metRes.TryGetProperty("cssVisualViewport", out var vv) ||
                        metRes.TryGetProperty("visualViewport", out vv))
                    {
                        if (vv.TryGetProperty("clientWidth", out var cw) && cw.TryGetDouble(out var cwVal) && cwVal > 50)
                            _viewportWidth = (int)Math.Round(cwVal);
                        if (vv.TryGetProperty("clientHeight", out var ch) && ch.TryGetDouble(out var chVal) && chVal > 50)
                            _viewportHeight = (int)Math.Round(chVal);
                        if (vv.TryGetProperty("scale", out var sc) && sc.TryGetDouble(out var scVal) && scVal > 0.01)
                            _pageScaleFactor = scVal;
                    }
                }
                return;
            }

            // 2. Handle CDP events (Page.screencastFrame, Page.frameNavigated, Page.navigatedWithinDocument)
            if (!root.TryGetProperty("method", out var methodProp))
                return;

            var method = methodProp.GetString();
            if (method == "Page.screencastFrame" && root.TryGetProperty("params", out var p))
            {
                int sessionId = p.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetInt32() : 0;

                // Acknowledge immediately so Chromium keeps delivering frames with natural backpressure
                _ = SendCdpCommandAsync("Page.screencastFrameAck", new Dictionary<string, object?>
                {
                    ["sessionId"] = sessionId
                }, ct);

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
                Interlocked.Exchange(ref _lastScreencastFrameTicks, DateTime.UtcNow.Ticks);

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
                        Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
                        RaiseStateChanged();
                        _ = SendCurrentStatusAsync(null);
                        var proc = _browserProcess;
                        if (proc is not null && !proc.HasExited)
                            _ = Task.Run(() => TaskbarHelper.RemoveProcessWindowsFromTaskbar(proc.Id));
                    }
                }
            }
            else if (method == "Page.navigatedWithinDocument" && root.TryGetProperty("params", out var spaParams))
            {
                var url = spaParams.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    _currentUrl = url;
                    Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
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

    private async Task<int> SendCdpCommandAsync(string method, Dictionary<string, object?>? parameters, CancellationToken ct)
    {
        var ws = _cdpWs;
        if (ws is null || ws.State != WebSocketState.Open) return 0;

        int id = Interlocked.Increment(ref _cdpCommandId);
        var envelope = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method
        };
        if (parameters is not null)
            envelope["params"] = parameters;

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(envelope);

        await _cdpSendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(payload, WebSocketMessageType.Text, true, ct);
                return id;
            }
            return 0;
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

    private async Task SuppressTaskbarButtonAsync(Guid workspaceId, int processId, CancellationToken ct)
    {
        try
        {
            // Poll briefly while Edge/Chrome finishes creating its top-level window, then keep taskbar clean.
            // Also runs in hidden-window mode so no taskbar button betrays the off-screen browser.
            for (int attempt = 0; attempt < 15 && !ct.IsCancellationRequested && _isActive && _activeWorkspaceId == workspaceId; attempt++)
            {
                bool removed = TaskbarHelper.RemoveProcessWindowsFromTaskbar(processId);
                await Task.Delay(removed ? 500 : 200, ct);
                if (removed && attempt >= 2)
                    break;
            }
        }
        catch (OperationCanceledException) { }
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
            "--remote-allow-origins=*",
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

    private static void KillLingeringWorkspaceBrowserProcesses()
    {
        try
        {
            var profileMarker = GetProfileDirectory();
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedge.exe' OR Name = 'chrome.exe'");
            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    var cmdLine = obj["CommandLine"]?.ToString();
                    if (string.IsNullOrWhiteSpace(cmdLine)) continue;

                    if (cmdLine.Contains(profileMarker, StringComparison.OrdinalIgnoreCase) ||
                        cmdLine.Contains("RemoteAdminWebWorkspace_", StringComparison.OrdinalIgnoreCase))
                    {
                        int pid = Convert.ToInt32(obj["ProcessId"]);
                        if (pid > 0)
                        {
                            using var p = Process.GetProcessById(pid);
                            if (!p.HasExited)
                                p.Kill(entireProcessTree: true);
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        try { StopAsync(notifyEnded: false).GetAwaiter().GetResult(); } catch { }
        _cdpSendLock.Dispose();
    }
}
