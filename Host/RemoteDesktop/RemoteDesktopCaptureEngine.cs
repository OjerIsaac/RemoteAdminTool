using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;
using Resource = SharpDX.DXGI.Resource;
using ResultCode = SharpDX.DXGI.ResultCode;

namespace RemoteAdminTool.Host.RemoteDesktop;

/// <summary>
/// Captured frame payload produced by <see cref="RemoteDesktopCaptureEngine"/>.
/// Either a full keyframe or a dirty-region sub-rectangle JPEG.
/// </summary>
public readonly record struct CapturedDesktopRegion(
    bool HasFrame,
    bool IsKeyFrame,
    bool IsDirtyRegion,
    int DesktopWidth,
    int DesktopHeight,
    int RectX,
    int RectY,
    int RectWidth,
    int RectHeight,
    byte[] JpegBytes,
    int ScreenOffsetX = 0,
    int ScreenOffsetY = 0,
    bool SharedWindowClosed = false
);

/// <summary>
/// DXGI Desktop Duplication capture engine with native dirty-region rectangle extraction
/// and graceful GDI fallback for interactive desktops where DXGI is unavailable.
///
/// Security boundary: uses standard Windows desktop capture APIs only; protected/secure
/// desktops (UAC, lock screen, DRM) return DXGI_ERROR_ACCESS_LOST and are never bypassed.
/// </summary>
public sealed class RemoteDesktopCaptureEngine : IDisposable
{
    private static readonly ImageCodecInfo JpegEncoder =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private readonly object _sync = new();
    private Device? _device;
    private OutputDuplication? _duplication;
    private Texture2D? _stagingTexture;
    private Bitmap? _fullBitmap;
    private readonly MemoryStream _encodeStream = new(256 * 1024);

    private int _selectedMonitor;
    private IntPtr _sharedWindowHandle;
    private int _offsetX;
    private int _offsetY;
    private int _width;
    private int _height;
    private bool _dxgiInitialized;
    private bool _disposed;

    public void SetSharedWindow(IntPtr windowHandle)
    {
        lock (_sync)
        {
            if (_sharedWindowHandle != windowHandle)
            {
                _sharedWindowHandle = windowHandle;
                if (windowHandle != IntPtr.Zero)
                    CleanupDxgiLocked();
            }
        }
    }

    public (int OffsetX, int OffsetY, int Width, int Height) GetActiveBounds(int monitorIndex, IntPtr sharedWindowHandle)
    {
        if (sharedWindowHandle != IntPtr.Zero &&
            RemoteDesktopWindowHelper.TryGetWindowBounds(sharedWindowHandle, out var rect))
        {
            return (rect.X, rect.Y, rect.Width, rect.Height);
        }
        return GetMonitorBounds(monitorIndex);
    }

    public (int OffsetX, int OffsetY, int Width, int Height) GetMonitorBounds(int monitorIndex)
    {
        var screens = Screen.AllScreens;
        if (screens.Length == 0)
            return (0, 0, 1920, 1080);

        int idx = Math.Clamp(monitorIndex, 0, screens.Length - 1);
        var b = screens[idx].Bounds;
        return (b.X, b.Y, b.Width, b.Height);
    }

    public void SelectMonitor(int monitorIndex)
    {
        lock (_sync)
        {
            if (_selectedMonitor != monitorIndex)
            {
                _selectedMonitor = Math.Max(0, monitorIndex);
                CleanupDxgiLocked();
            }
        }
    }

    /// <summary>
    /// Captures either a full keyframe or the bounding dirty-region rectangle of changed pixels.
    /// Returns <see cref="CapturedDesktopRegion.HasFrame"/> = false when nothing changed.
    /// </summary>
    public CapturedDesktopRegion CaptureRegion(long quality, bool forceKeyFrame)
    {
        lock (_sync)
        {
            if (_disposed)
                return default;

            // 0. Single-window sharing mode (explicitly selected by the Host user)
            if (_sharedWindowHandle != IntPtr.Zero)
            {
                return CaptureSharedWindowLocked(quality);
            }

            // 1. Primary path: DXGI Desktop Duplication with GPU dirty rectangles
            try
            {
                EnsureDxgiLocked();
                if (_duplication is not null && _stagingTexture is not null && _device is not null)
                {
                    var result = _duplication.TryAcquireNextFrame(50, out var frameInfo, out Resource? screenResource);
                    if (result.Code == ResultCode.WaitTimeout.Code)
                    {
                        screenResource?.Dispose();
                        if (!forceKeyFrame)
                            return default;
                        // Keyframe requested while desktop is static: capture once via GDI fallback
                        return CaptureGdiLocked(quality);
                    }

                    result.CheckError();

                    Rectangle dirtyBounds = Rectangle.Empty;
                    bool hasDirtyRects = false;
                    try
                    {
                        if (!forceKeyFrame && frameInfo.TotalMetadataBufferSize > 0)
                        {
                            hasDirtyRects = TryGetDirtyBoundingBox(_duplication, frameInfo.TotalMetadataBufferSize, out dirtyBounds);
                        }

                        using (screenResource)
                        {
                            using var screenTexture = screenResource!.QueryInterface<Texture2D>();
                            _device.ImmediateContext.CopyResource(screenTexture, _stagingTexture);
                        }
                    }
                    finally
                    {
                        try { _duplication.ReleaseFrame(); } catch { }
                    }

                    return EncodeStagingTextureLocked(quality, forceKeyFrame, hasDirtyRects, dirtyBounds);
                }
            }
            catch
            {
                // Cleanly release DXGI (e.g. AccessLost / resolution change / hybrid GPU) and fall back to GDI.
                CleanupDxgiLocked();
            }

            // 2. Fallback path: interactive GDI capture
            return CaptureGdiLocked(quality);
        }
    }

    private bool TryGetDirtyBoundingBox(OutputDuplication duplication, int metadataBytes, out Rectangle unionRect)
    {
        unionRect = Rectangle.Empty;
        try
        {
            int rectSize = Marshal.SizeOf<RawRectangle>();
            int maxRects = Math.Max(1, metadataBytes / Math.Max(1, rectSize));
            var dirtyRects = new RawRectangle[maxRects];
            duplication.GetFrameDirtyRects(dirtyRects.Length * rectSize, dirtyRects, out int requiredBytes);

            int count = Math.Min(dirtyRects.Length, requiredBytes / rectSize);
            if (count <= 0) return false;

            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            for (int i = 0; i < count; i++)
            {
                var r = dirtyRects[i];
                if (r.Right <= r.Left || r.Bottom <= r.Top) continue;
                minX = Math.Min(minX, r.Left);
                minY = Math.Min(minY, r.Top);
                maxX = Math.Max(maxX, r.Right);
                maxY = Math.Max(maxY, r.Bottom);
            }

            if (minX >= maxX || minY >= maxY) return false;

            minX = Math.Clamp(minX, 0, _width - 1);
            minY = Math.Clamp(minY, 0, _height - 1);
            maxX = Math.Clamp(maxX, minX + 1, _width);
            maxY = Math.Clamp(maxY, minY + 1, _height);

            unionRect = new Rectangle(minX, minY, maxX - minX, maxY - minY);
            return unionRect.Width > 0 && unionRect.Height > 0;
        }
        catch
        {
            return false;
        }
    }

    private CapturedDesktopRegion EncodeStagingTextureLocked(long quality, bool forceKeyFrame, bool hasDirtyRects, Rectangle dirtyRect)
    {
        var dataBox = _device!.ImmediateContext.MapSubresource(_stagingTexture!, 0, MapMode.Read, MapFlags.None);
        try
        {
            if (_fullBitmap is null || _fullBitmap.Width != _width || _fullBitmap.Height != _height)
            {
                _fullBitmap?.Dispose();
                _fullBitmap = new Bitmap(_width, _height, PixelFormat.Format32bppArgb);
                forceKeyFrame = true;
            }

            // Decide whether to encode a dirty sub-region (< 55% of desktop pixels) or a full keyframe.
            long totalPixels = (long)_width * _height;
            long dirtyPixels = (long)dirtyRect.Width * dirtyRect.Height;
            bool useDirtyRegion = !forceKeyFrame && hasDirtyRects && dirtyPixels > 0 && (dirtyPixels * 100 < totalPixels * 55);

            if (useDirtyRegion)
            {
                using var subBmp = new Bitmap(dirtyRect.Width, dirtyRect.Height, PixelFormat.Format32bppArgb);
                var subData = subBmp.LockBits(new Rectangle(0, 0, dirtyRect.Width, dirtyRect.Height),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int rowBytes = dirtyRect.Width * 4;
                    for (int row = 0; row < dirtyRect.Height; row++)
                    {
                        IntPtr src = dataBox.DataPointer + (dirtyRect.Y + row) * dataBox.RowPitch + dirtyRect.X * 4;
                        IntPtr dst = subData.Scan0 + row * subData.Stride;
                        Utilities.CopyMemory(dst, src, rowBytes);
                    }
                }
                finally
                {
                    subBmp.UnlockBits(subData);
                }

                var jpeg = EncodeJpegLocked(subBmp, quality);
                return new CapturedDesktopRegion(
                    HasFrame: true,
                    IsKeyFrame: false,
                    IsDirtyRegion: true,
                    DesktopWidth: _width,
                    DesktopHeight: _height,
                    RectX: dirtyRect.X,
                    RectY: dirtyRect.Y,
                    RectWidth: dirtyRect.Width,
                    RectHeight: dirtyRect.Height,
                    JpegBytes: jpeg,
                    ScreenOffsetX: _offsetX,
                    ScreenOffsetY: _offsetY);
            }
            else
            {
                var fullData = _fullBitmap.LockBits(new Rectangle(0, 0, _width, _height),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int rowBytes = _width * 4;
                    for (int y = 0; y < _height; y++)
                    {
                        Utilities.CopyMemory(
                            fullData.Scan0 + y * fullData.Stride,
                            dataBox.DataPointer + y * dataBox.RowPitch,
                            rowBytes);
                    }
                }
                finally
                {
                    _fullBitmap.UnlockBits(fullData);
                }

                var jpeg = EncodeJpegLocked(_fullBitmap, quality);
                return new CapturedDesktopRegion(
                    HasFrame: true,
                    IsKeyFrame: true,
                    IsDirtyRegion: false,
                    DesktopWidth: _width,
                    DesktopHeight: _height,
                    RectX: 0,
                    RectY: 0,
                    RectWidth: _width,
                    RectHeight: _height,
                    JpegBytes: jpeg,
                    ScreenOffsetX: _offsetX,
                    ScreenOffsetY: _offsetY);
            }
        }
        finally
        {
            _device.ImmediateContext.UnmapSubresource(_stagingTexture!, 0);
        }
    }

    private CapturedDesktopRegion CaptureSharedWindowLocked(long quality)
    {
        if (!RemoteDesktopWindowHelper.IsWindowOpen(_sharedWindowHandle))
        {
            return new CapturedDesktopRegion(
                HasFrame: false, IsKeyFrame: false, IsDirtyRegion: false,
                DesktopWidth: 0, DesktopHeight: 0, RectX: 0, RectY: 0, RectWidth: 0, RectHeight: 0,
                JpegBytes: Array.Empty<byte>(), SharedWindowClosed: true);
        }

        if (RemoteDesktopWindowHelper.IsWindowMinimized(_sharedWindowHandle))
            return default; // Hold last frame cleanly while the user minimized the shared window

        if (!RemoteDesktopWindowHelper.TryGetWindowBounds(_sharedWindowHandle, out var bounds))
            return default;

        int w = Math.Clamp(bounds.Width, 1, RemoteAdminTool.Shared.RemoteDesktopProtocol.MaxDesktopDimension);
        int h = Math.Clamp(bounds.Height, 1, RemoteAdminTool.Shared.RemoteDesktopProtocol.MaxDesktopDimension);
        _offsetX = bounds.X;
        _offsetY = bounds.Y;
        _width = w;
        _height = h;

        try
        {
            if (_fullBitmap is null || _fullBitmap.Width != w || _fullBitmap.Height != h)
            {
                _fullBitmap?.Dispose();
                _fullBitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            }

            bool printed = false;
            using (var g = Graphics.FromImage(_fullBitmap))
            {
                var hdc = g.GetHdc();
                try
                {
                    printed = RemoteDesktopWindowHelper.TryPrintWindow(_sharedWindowHandle, hdc);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }

                if (!printed)
                {
                    g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                }
            }

            var jpeg = EncodeJpegLocked(_fullBitmap, quality);
            return new CapturedDesktopRegion(
                HasFrame: true,
                IsKeyFrame: true,
                IsDirtyRegion: false,
                DesktopWidth: w,
                DesktopHeight: h,
                RectX: 0,
                RectY: 0,
                RectWidth: w,
                RectHeight: h,
                JpegBytes: jpeg,
                ScreenOffsetX: bounds.X,
                ScreenOffsetY: bounds.Y);
        }
        catch
        {
            return default;
        }
    }

    private CapturedDesktopRegion CaptureGdiLocked(long quality)
    {
        try
        {
            var (ox, oy, w, h) = GetMonitorBounds(_selectedMonitor);
            _offsetX = ox;
            _offsetY = oy;
            _width = w;
            _height = h;

            if (_fullBitmap is null || _fullBitmap.Width != w || _fullBitmap.Height != h)
            {
                _fullBitmap?.Dispose();
                _fullBitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            }

            using (var g = Graphics.FromImage(_fullBitmap))
            {
                g.CopyFromScreen(ox, oy, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            }

            var jpeg = EncodeJpegLocked(_fullBitmap, quality);
            return new CapturedDesktopRegion(
                HasFrame: true,
                IsKeyFrame: true,
                IsDirtyRegion: false,
                DesktopWidth: w,
                DesktopHeight: h,
                RectX: 0,
                RectY: 0,
                RectWidth: w,
                RectHeight: h,
                JpegBytes: jpeg,
                ScreenOffsetX: ox,
                ScreenOffsetY: oy);
        }
        catch
        {
            return default;
        }
    }

    private byte[] EncodeJpegLocked(Bitmap bmp, long quality)
    {
        _encodeStream.Position = 0;
        _encodeStream.SetLength(0);
        using var encoderParams = new EncoderParameters(1);
        using var qualityParam = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 20L, 95L));
        encoderParams.Param[0] = qualityParam;
        bmp.Save(_encodeStream, JpegEncoder, encoderParams);
        return _encodeStream.ToArray();
    }

    private void EnsureDxgiLocked()
    {
        if (_dxgiInitialized) return;

        using var factory = new Factory1();
        var adapter = factory.GetAdapter1(0);
        try
        {
            var outputs = adapter.Outputs;
            if (outputs.Length == 0) return;

            int outputIdx = Math.Clamp(_selectedMonitor, 0, outputs.Length - 1);
            var output = outputs[outputIdx];
            try
            {
                var bounds = output.Description.DesktopBounds;
                _offsetX = bounds.Left;
                _offsetY = bounds.Top;
                _width = bounds.Right - bounds.Left;
                _height = bounds.Bottom - bounds.Top;

                _device = new Device(adapter, DeviceCreationFlags.BgraSupport);
                var textureDesc = new Texture2DDescription
                {
                    Width = _width,
                    Height = _height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    CpuAccessFlags = CpuAccessFlags.Read,
                    BindFlags = BindFlags.None,
                    OptionFlags = ResourceOptionFlags.None
                };

                _stagingTexture = new Texture2D(_device, textureDesc);
                using var output1 = output.QueryInterface<Output1>();
                _duplication = output1.DuplicateOutput(_device);
                _dxgiInitialized = true;
            }
            finally
            {
                foreach (var o in outputs) o.Dispose();
            }
        }
        finally
        {
            adapter.Dispose();
        }
    }

    private void CleanupDxgiLocked()
    {
        try { _duplication?.Dispose(); } catch { }
        _duplication = null;
        try { _stagingTexture?.Dispose(); } catch { }
        _stagingTexture = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
        _dxgiInitialized = false;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            CleanupDxgiLocked();
            _fullBitmap?.Dispose();
            _fullBitmap = null;
            _encodeStream.Dispose();
        }
    }
}
