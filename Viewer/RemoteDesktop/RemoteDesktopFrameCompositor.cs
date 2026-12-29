using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Viewer.RemoteDesktop;

/// <summary>
/// Composites full keyframes and dirty-region JPEG updates into a reusable WPF
/// <see cref="WriteableBitmap"/>, handling display resolution changes cleanly and
/// releasing the surface immediately on disconnect or revocation.
/// </summary>
public sealed class RemoteDesktopFrameCompositor
{
    private WriteableBitmap? _canvas;
    private byte[] _scratchPixels = Array.Empty<byte>();
    private int _desktopWidth;
    private int _desktopHeight;

    public WriteableBitmap? Surface => _canvas;
    public int DesktopWidth => _desktopWidth;
    public int DesktopHeight => _desktopHeight;

    /// <summary>
    /// Decodes a validated <see cref="RemoteDesktopFrameData"/> (keyframe or dirty region)
    /// and blits it onto the active <see cref="WriteableBitmap"/>. Must be called on the WPF UI thread.
    /// </summary>
    public WriteableBitmap ApplyFrame(RemoteDesktopFrameData frame)
    {
        bool sizeChanged = _canvas is null ||
                           _desktopWidth != frame.DesktopWidth ||
                           _desktopHeight != frame.DesktopHeight;

        if (sizeChanged)
        {
            _desktopWidth = frame.DesktopWidth;
            _desktopHeight = frame.DesktopHeight;
            _canvas = new WriteableBitmap(
                _desktopWidth,
                _desktopHeight,
                96, 96,
                PixelFormats.Bgra32,
                null);
        }

        using var ms = new MemoryStream(frame.JpegBytes, writable: false);
        var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource decoded = decoder.Frames[0];
        if (decoded.Format != PixelFormats.Bgra32)
        {
            decoded = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
        }

        int copyW = Math.Min(decoded.PixelWidth, _desktopWidth - frame.RectX);
        int copyH = Math.Min(decoded.PixelHeight, _desktopHeight - frame.RectY);
        if (copyW <= 0 || copyH <= 0)
            return _canvas!;

        int stride = copyW * 4;
        int needed = stride * copyH;
        if (_scratchPixels.Length < needed)
            _scratchPixels = new byte[needed];

        decoded.CopyPixels(new Int32Rect(0, 0, copyW, copyH), _scratchPixels, stride, 0);
        _canvas!.WritePixels(
            new Int32Rect(frame.RectX, frame.RectY, copyW, copyH),
            _scratchPixels,
            stride,
            0);

        return _canvas;
    }

    public void Clear()
    {
        _canvas = null;
        _desktopWidth = 0;
        _desktopHeight = 0;
        _scratchPixels = Array.Empty<byte>();
    }
}
