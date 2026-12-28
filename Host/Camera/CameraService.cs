using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.Camera;

/// <summary>
/// Owns the single active camera session on the Host.
/// Encodes frames to JPEG off the DirectShow streaming thread and pushes them to the Viewer
/// through the callback supplied by <see cref="HostAgent"/>.
/// </summary>
internal sealed class CameraService : IDisposable
{
    private const int MaxFrameWidth = 1280;
    private const long JpegQuality = 70L;

    private readonly object _sync = new();
    private readonly object _frameSync = new();

    private CameraCapture? _capture;
    private CancellationTokenSource? _previewCts;
    private Task? _previewTask;
    private Bitmap? _latestFrame;
    private bool _hasFrame;
    private string? _activeDeviceId;
    private int _targetFps = 10;
    private bool _disposed;

    /// <summary>Raised for every encoded preview frame. Payload is already wire-packed.</summary>
    public event Action<byte[]>? FrameEncoded;

    /// <summary>Raised when the stream dies on its own (device unplugged, driver crash).</summary>
    public event Action<string>? StreamFailed;

    public string? ActiveDeviceId
    {
        get { lock (_sync) return _activeDeviceId; }
    }

    public bool IsStreaming
    {
        get { lock (_sync) return _capture is not null; }
    }

    /// <summary>Starts (or restarts) live preview on a device.</summary>
    public void StartPreview(string deviceId, string fourCc, int width, int height, int fps)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            StopPreviewCore();

            _targetFps = fps is > 0 and <= 60 ? fps : 10;

            var capture = new CameraCapture();
            capture.FrameReady += OnFrameReady;
            try
            {
                capture.Start(deviceId, fourCc, width, height, fps);
            }
            catch
            {
                capture.FrameReady -= OnFrameReady;
                capture.Dispose();
                throw;
            }

            _capture = capture;
            _activeDeviceId = deviceId;

            _previewCts = new CancellationTokenSource();
            var token = _previewCts.Token;
            _previewTask = Task.Run(() => PreviewLoopAsync(token), token);
        }
    }

    /// <summary>Stops live preview and releases the device.</summary>
    public void StopPreview()
    {
        lock (_sync)
        {
            StopPreviewCore();
        }
    }

    private void StopPreviewCore()
    {
        try { _previewCts?.Cancel(); } catch { }

        var capture = _capture;
        _capture = null;
        _activeDeviceId = null;

        if (capture is not null)
        {
            capture.FrameReady -= OnFrameReady;
            try { capture.Stop(); } catch { }
            try { capture.Dispose(); } catch { }
        }

        try { _previewCts?.Dispose(); } catch { }
        _previewCts = null;
        _previewTask = null;

        lock (_frameSync)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
            _hasFrame = false;
        }
    }

    /// <summary>
    /// Grabs one still. Uses the running stream when possible, otherwise opens the device
    /// briefly, waits for a frame, and releases it again.
    /// </summary>
    public async Task<byte[]> SnapshotAsync(string deviceId, CancellationToken ct)
    {
        ThrowIfDisposed();

        // A live authorized preview already owns the device. Wait for its next frame rather
        // than opening a second DirectShow graph against the same physical camera.
        if (string.Equals(ActiveDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var live = TakeLatestFrame();
                if (live is not null)
                {
                    using (live) return EncodeJpeg(live).Jpeg;
                }
                await Task.Delay(75, timeout.Token).ConfigureAwait(false);
            }
        }

        // Slow path: open a temporary graph for a single frame (used only by trusted internal callers).
        using var capture = new CameraCapture();
        var tcs = new TaskCompletionSource<Bitmap>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnFrame(Bitmap bmp)
        {
            if (tcs.TrySetResult(bmp)) { }
            else bmp.Dispose();
        }

        capture.FrameReady += OnFrame;
        try
        {
            var devices = CameraDevices.Enumerate();
            var deviceIndex = devices.FindIndex(
                d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));

            if (deviceIndex < 0)
                throw new InvalidOperationException($"Camera '{deviceId}' is not available.");

            var device = devices[deviceIndex];

            var format = device.Formats is { Length: > 0 }
                ? device.Formats.FirstOrDefault(f => f.Width <= MaxFrameWidth)
                : default;

            if (format.Width <= 0)
            {
                format = device.Formats is { Length: > 0 }
                    ? device.Formats[0]
                    : CameraDevices.DefaultFormats()[1];
            }

            capture.Start(device.Id, format.SubType, format.Width, format.Height, format.Fps);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));

            using var registration = timeout.Token.Register(() => tcs.TrySetCanceled(timeout.Token));
            var frame = await tcs.Task.ConfigureAwait(false);

            using (frame)
                return EncodeJpeg(frame).Jpeg;
        }
        finally
        {
            capture.FrameReady -= OnFrame;
        }
    }

    private void OnFrameReady(Bitmap frame)
    {
        lock (_frameSync)
        {
            _latestFrame?.Dispose();
            _latestFrame = frame;
            _hasFrame = true;
            Monitor.Pulse(_frameSync);
        }
    }

    private Bitmap? TakeLatestFrame()
    {
        lock (_frameSync)
        {
            if (!_hasFrame || _latestFrame is null) return null;
            return (Bitmap)_latestFrame.Clone();
        }
    }

    /// <summary>Paces outgoing frames to the requested FPS and encodes them.</summary>
    private async Task PreviewLoopAsync(CancellationToken ct)
    {
        int interval = Math.Max(33, 1000 / Math.Max(1, _targetFps));

        while (!ct.IsCancellationRequested)
        {
            Bitmap? frame = null;
            try
            {
                lock (_frameSync)
                {
                    if (!_hasFrame)
                        Monitor.Wait(_frameSync, 500);
                    if (_hasFrame && _latestFrame is not null)
                    {
                        frame = (Bitmap)_latestFrame.Clone();
                        _hasFrame = false;
                    }
                }

                if (frame is null)
                    continue;

                byte[] payload;
                using (frame)
                    payload = EncodeFrame(frame);

                FrameEncoded?.Invoke(payload);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                StreamFailed?.Invoke(ex.Message);
                return;
            }

            try { await Task.Delay(interval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Scales down oversized frames and encodes them as wire-packed preview frames.</summary>
    private static byte[] EncodeFrame(Bitmap source)
    {
        var (width, height, jpeg) = EncodeJpeg(source);
        return CameraFrameCodec.Pack(width, height, jpeg);
    }

    /// <summary>Scales down oversized frames and encodes them as raw JPEG bytes.</summary>
    private static (int Width, int Height, byte[] Jpeg) EncodeJpeg(Bitmap source)
    {
        Bitmap? scaled = null;
        try
        {
            var target = source;
            if (source.Width > MaxFrameWidth)
            {
                int height = (int)(source.Height * (MaxFrameWidth / (double)source.Width));
                scaled = new Bitmap(MaxFrameWidth, Math.Max(1, height));
                using var g = Graphics.FromImage(scaled);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(source, 0, 0, scaled.Width, scaled.Height);
                target = scaled;
            }

            using var ms = new MemoryStream();
            var encoder = GetJpegEncoder();
            if (encoder is null)
            {
                target.Save(ms, ImageFormat.Jpeg);
            }
            else
            {
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
                target.Save(ms, encoder, parameters);
            }

            return (target.Width, target.Height, ms.ToArray());
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    private static ImageCodecInfo? GetJpegEncoder()
    {
        return ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(e => e.FormatID == ImageFormat.Jpeg.Guid);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CameraService));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            StopPreviewCore();
        }
    }
}
