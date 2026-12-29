using System.Threading.Channels;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.RemoteDesktop;

/// <summary>
/// Manages active Remote Desktop (VNC) screen streaming on the Host:
///   - Adaptive FPS (4..targetFps) and adaptive JPEG quality (35..75)
///   - Dirty-region encoding with periodic full keyframes and instant keyframe on resize/monitor switch
///   - Bounded 1-slot DropOldest channel so slow connections never accumulate unbounded frame queues
///   - Checks <see cref="RemoteDesktopAuthorizationManager.CanStreamFrames"/> on every frame
/// </summary>
public sealed class RemoteDesktopService : IDisposable
{
    private readonly object _sync = new();
    private readonly RemoteDesktopAuthorizationManager _auth;
    private readonly RemoteDesktopCaptureEngine _captureEngine = new();

    private CancellationTokenSource? _streamCts;
    private Task? _captureTask;
    private Task? _sendTask;
    private string? _activeSessionId;
    private int _monitorIndex;
    private int _targetFps = 15;
    private long _targetQuality = 60;
    private bool _forceNextKeyFrame = true;
    private bool _disposed;

    public RemoteDesktopService(RemoteDesktopAuthorizationManager auth)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
    }

    public (int OffsetX, int OffsetY, int Width, int Height) GetActiveBounds(int monitorIndex, IntPtr sharedWindowHandle) =>
        _captureEngine.GetActiveBounds(monitorIndex, sharedWindowHandle);

    public (int OffsetX, int OffsetY, int Width, int Height) GetMonitorBounds(int monitorIndex) =>
        _captureEngine.GetMonitorBounds(monitorIndex);

    /// <summary>
    /// Starts (or reconfigures) streaming for an already-authorized Remote Desktop session.
    /// </summary>
    public void StartStreaming(
        string sessionId,
        int monitorIndex,
        int targetFps,
        int quality,
        IntPtr sharedWindowHandle,
        Func<byte[], CancellationToken, Task> sendFrameAsync,
        Action<int, int, int, int>? onBoundsUpdated,
        Action<string> onSessionTerminated)
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RemoteDesktopService));

            StopStreamingCore();

            if (!Guid.TryParse(sessionId, out var sessionGuid) || sessionGuid == Guid.Empty)
                throw new ArgumentException("Invalid Remote Desktop SessionId.", nameof(sessionId));

            _activeSessionId = sessionId;
            _monitorIndex = Math.Max(0, monitorIndex);
            _targetFps = Math.Clamp(targetFps, RemoteDesktopProtocol.MinTargetFps, RemoteDesktopProtocol.MaxTargetFps);
            _targetQuality = Math.Clamp(quality, RemoteDesktopProtocol.MinJpegQuality, RemoteDesktopProtocol.MaxJpegQuality);
            _forceNextKeyFrame = true;
            _captureEngine.SetSharedWindow(sharedWindowHandle);
            _captureEngine.SelectMonitor(_monitorIndex);

            _streamCts = new CancellationTokenSource();
            var ct = _streamCts.Token;

            // Bounded single-slot DropOldest channel: prevents unbounded frame queue buildup on slow links.
            var frameChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            });

            _captureTask = Task.Run(() => CaptureLoopAsync(sessionGuid, sessionId, frameChannel.Writer, onBoundsUpdated, onSessionTerminated, ct), ct);
            _sendTask = Task.Run(() => SendLoopAsync(frameChannel.Reader, sendFrameAsync, ct), ct);
        }
    }

    /// <summary>Updates monitor, FPS, or quality dynamically during an active session.</summary>
    public void UpdateConfiguration(int monitorIndex, int targetFps, int quality)
    {
        lock (_sync)
        {
            if (_monitorIndex != monitorIndex)
            {
                _monitorIndex = Math.Max(0, monitorIndex);
                _captureEngine.SelectMonitor(_monitorIndex);
                _forceNextKeyFrame = true;
            }
            _targetFps = Math.Clamp(targetFps, RemoteDesktopProtocol.MinTargetFps, RemoteDesktopProtocol.MaxTargetFps);
            _targetQuality = Math.Clamp(quality, RemoteDesktopProtocol.MinJpegQuality, RemoteDesktopProtocol.MaxJpegQuality);
        }
    }

    public void StopStreaming()
    {
        lock (_sync)
        {
            StopStreamingCore();
        }
    }

    private void StopStreamingCore()
    {
        try { _streamCts?.Cancel(); } catch { }
        try { _streamCts?.Dispose(); } catch { }
        _streamCts = null;
        _captureTask = null;
        _sendTask = null;
        _activeSessionId = null;
    }

    private async Task CaptureLoopAsync(
        Guid sessionGuid,
        string sessionId,
        ChannelWriter<byte[]> writer,
        Action<int, int, int, int>? onBoundsUpdated,
        Action<string> onSessionTerminated,
        CancellationToken ct)
    {
        int seq = 0;
        int framesSinceKeyFrame = 0;
        int lastWidth = 0;
        int lastHeight = 0;
        long adaptiveQuality = Volatile.Read(ref _targetQuality);
        int adaptiveFps = Volatile.Read(ref _targetFps);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!_auth.CanStreamFrames(sessionId, out var denyReason))
                {
                    onSessionTerminated(denyReason ?? "Remote Desktop authorization expired.");
                    break;
                }

                var loopStart = DateTime.UtcNow;
                bool forceKey;
                lock (_sync)
                {
                    forceKey = _forceNextKeyFrame || framesSinceKeyFrame >= 60;
                    _forceNextKeyFrame = false;
                }

                var region = _captureEngine.CaptureRegion(adaptiveQuality, forceKey);
                if (region.SharedWindowClosed)
                {
                    onSessionTerminated("The shared window was closed on the Host.");
                    break;
                }

                if (region.HasFrame && region.JpegBytes.Length > 0)
                {
                    onBoundsUpdated?.Invoke(region.ScreenOffsetX, region.ScreenOffsetY, region.DesktopWidth, region.DesktopHeight);

                    // If resolution changed mid-session, force a full keyframe immediately.
                    if ((lastWidth != 0 && (region.DesktopWidth != lastWidth || region.DesktopHeight != lastHeight)) &&
                        !region.IsKeyFrame)
                    {
                        region = _captureEngine.CaptureRegion(adaptiveQuality, forceKeyFrame: true);
                    }

                    if (region.HasFrame && region.JpegBytes.Length > 0)
                    {
                        lastWidth = region.DesktopWidth;
                        lastHeight = region.DesktopHeight;
                        framesSinceKeyFrame = region.IsKeyFrame ? 0 : framesSinceKeyFrame + 1;

                        var packed = RemoteDesktopFrameCodec.Pack(
                            sessionGuid,
                            region.IsKeyFrame,
                            region.IsDirtyRegion,
                            ++seq,
                            region.DesktopWidth,
                            region.DesktopHeight,
                            region.RectX,
                            region.RectY,
                            region.RectWidth,
                            region.RectHeight,
                            region.JpegBytes);

                        // DropOldest ensures this never blocks or grows memory.
                        writer.TryWrite(packed);
                    }
                }

                int maxFps = Volatile.Read(ref _targetFps);
                long maxQ = Volatile.Read(ref _targetQuality);
                var elapsedMs = (DateTime.UtcNow - loopStart).TotalMilliseconds;
                double targetIntervalMs = 1000.0 / Math.Max(4, adaptiveFps);

                if (elapsedMs > targetIntervalMs * 0.7)
                {
                    adaptiveQuality = Math.Max(35, adaptiveQuality - 5);
                    adaptiveFps = Math.Max(4, adaptiveFps - 1);
                }
                else if (elapsedMs < targetIntervalMs * 0.25)
                {
                    adaptiveQuality = Math.Min(maxQ, adaptiveQuality + 2);
                    adaptiveFps = Math.Min(maxFps, adaptiveFps + 1);
                }

                var delayMs = (int)Math.Max(10, (1000.0 / Math.Max(4, adaptiveFps)) - elapsedMs);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[RemoteDesktopService] Capture loop stopped: {ex.Message}");
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private static async Task SendLoopAsync(
        ChannelReader<byte[]> reader,
        Func<byte[], CancellationToken, Task> sendFrameAsync,
        CancellationToken ct)
    {
        try
        {
            await foreach (var framePayload in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await sendFrameAsync(framePayload, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[RemoteDesktopService] Frame send loop stopped: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            StopStreamingCore();
        }
        _captureEngine.Dispose();
    }
}
