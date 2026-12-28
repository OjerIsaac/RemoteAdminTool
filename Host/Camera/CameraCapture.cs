using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.Camera;

// ---- DirectShow capture graph ----
// Builds: [Camera] -> [SampleGrabber] -> [NullRenderer]
// The grabber's callback runs on a DirectShow streaming thread; it converts the delivered
// sample to a Bitmap and hands it to the caller. Everything is released in Dispose().

[ComImport, Guid("93E5A4E0-2D50-11D2-ABFA-00A0C9C6E38D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICaptureGraphBuilder2
{
    [PreserveSig] int SetFiltergraph(IGraphBuilder pfg);
    [PreserveSig] int GetFiltergraph(out IGraphBuilder ppfg);
    [PreserveSig] int SetOutputFileName(ref Guid pType, [MarshalAs(UnmanagedType.LPWStr)] string lpstrFile, out IntPtr ppf, out IntPtr ppSink);
    [PreserveSig] int FindInterface(IntPtr pCategory, IntPtr pType, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] object pUnkOuter, [MarshalAs(UnmanagedType.IUnknown)] out object ppint);
    [PreserveSig] int RenderStream(IntPtr pCategory, IntPtr pType, [MarshalAs(UnmanagedType.IUnknown)] object pSource, IBaseFilter? pfCompressor, IBaseFilter? pfRenderer);
    [PreserveSig] int ControlStream(IntPtr pCategory, IntPtr pType, [MarshalAs(UnmanagedType.IUnknown)] object pFilter, short[] pstart, short[] pstop, short wStartCookie, short wStopCookie);
    [PreserveSig] int AllocCapFile([MarshalAs(UnmanagedType.LPWStr)] string lpstrFile, long dwlSize);
    [PreserveSig] int CopyCaptureFile([MarshalAs(UnmanagedType.LPWStr)] string lpwstrOld, [MarshalAs(UnmanagedType.LPWStr)] string lpwstrNew, int fAllowEscAbort, IntPtr pCallback);
    [PreserveSig] int FindPin([MarshalAs(UnmanagedType.IUnknown)] object pSource, int pindir, IntPtr pCategory, IntPtr pType, [MarshalAs(UnmanagedType.Bool)] bool fUnconnected, int num, out IntPtr ppPin);
}

[ComImport, Guid("C1F400A0-3F08-11D3-9F0B-006008039E37"), ClassInterface(ClassInterfaceType.None)]
internal class SampleGrabber { }

[ComImport, Guid("C1F400A4-3F08-11D3-9F0B-006008039E37"), ClassInterface(ClassInterfaceType.None)]
internal class NullRenderer { }

[ComImport, Guid("BF87B6E1-8C27-11D0-B3F0-00AA003761C5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICaptureGraphBuilder
{
    [PreserveSig] int SetFiltergraph(IntPtr pfg);
    [PreserveSig] int GetFiltergraph(out IntPtr ppfg);
    [PreserveSig] int SetOutputFileName(ref Guid pType, [MarshalAs(UnmanagedType.LPWStr)] string lpstrFile, out IntPtr ppf, out IntPtr ppSink);
    [PreserveSig] int FindInterface(IntPtr pCategory, IntPtr pType, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] object pUnkOuter, [MarshalAs(UnmanagedType.IUnknown)] out object ppint);
    [PreserveSig] int RenderStream(IntPtr pCategory, IntPtr pType, [MarshalAs(UnmanagedType.IUnknown)] object pSource, [MarshalAs(UnmanagedType.IUnknown)] object pfCompressor, [MarshalAs(UnmanagedType.IUnknown)] object pfRenderer);
    [PreserveSig] int ControlStream(IntPtr pCategory, IntPtr pType, [MarshalAs(UnmanagedType.IUnknown)] object pFilter, short[] pstart, short[] pstop, short wStartCookie, short wStopCookie);
    [PreserveSig] int AllocCapFile([MarshalAs(UnmanagedType.LPWStr)] string lpstrFile, long dwlSize);
    [PreserveSig] int CopyCaptureFile([MarshalAs(UnmanagedType.LPWStr)] string lpwstrOld, [MarshalAs(UnmanagedType.LPWStr)] string lpwstrNew, int fAllowEscAbort, IntPtr pCallback);
}

[ComImport, Guid("56A868A9-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGraphBuilder
{
    // IFilterGraph
    [PreserveSig] int AddFilter(IBaseFilter pFilter, [MarshalAs(UnmanagedType.LPWStr)] string pName);
    [PreserveSig] int RemoveFilter(IBaseFilter pFilter);
    [PreserveSig] int EnumFilters(out IntPtr ppEnum);
    [PreserveSig] int FindFilterByName([MarshalAs(UnmanagedType.LPWStr)] string pName, out IBaseFilter ppFilter);
    [PreserveSig] int ConnectDirect(IPin ppinOut, IPin ppinIn, IntPtr pmt);
    [PreserveSig] int Reconnect(IPin ppin);
    [PreserveSig] int Disconnect(IPin ppin);
    [PreserveSig] int SetDefaultSyncSource();
    // IGraphBuilder
    [PreserveSig] int Connect(IPin ppinOut, IPin ppinIn);
    [PreserveSig] int Render(IPin ppinOut);
    [PreserveSig] int RenderFile([MarshalAs(UnmanagedType.LPWStr)] string lpcwstrFile, [MarshalAs(UnmanagedType.LPWStr)] string lpcwstrPlayList);
    [PreserveSig] int AddSourceFilter([MarshalAs(UnmanagedType.LPWStr)] string lpcwstrFileName, [MarshalAs(UnmanagedType.LPWStr)] string lpcwstrFilterName, out IBaseFilter ppFilter);
    [PreserveSig] int SetLogFile(IntPtr hFile);
    [PreserveSig] int Abort();
    [PreserveSig] int ShouldOperationContinue();
}

[ComImport, Guid("36B73882-C2C8-11CF-8B46-00805F6CEF60"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFilterGraph2
{
    [PreserveSig] int AddFilter(IBaseFilter pFilter, [MarshalAs(UnmanagedType.LPWStr)] string pName);
    [PreserveSig] int RemoveFilter(IBaseFilter pFilter);
    [PreserveSig] int EnumFilters(out IntPtr ppEnum);
    [PreserveSig] int FindFilterByName([MarshalAs(UnmanagedType.LPWStr)] string pName, out IBaseFilter ppFilter);
    [PreserveSig] int ConnectDirect(IPin ppinOut, IPin ppinIn, IntPtr pmt);
    [PreserveSig] int Reconnect(IPin ppin);
    [PreserveSig] int Disconnect(IPin ppin);
    [PreserveSig] int SetDefaultSyncSource();
    [PreserveSig] int Connect(IPin ppinOut, IPin ppinIn);
    [PreserveSig] int Render(IPin ppinOut);
    [PreserveSig] int RenderFile([MarshalAs(UnmanagedType.LPWStr)] string lpcwstrFile, [MarshalAs(UnmanagedType.LPWStr)] string lpcwstrPlayList);
    [PreserveSig] int AddSourceFilter([MarshalAs(UnmanagedType.LPWStr)] string lpcwstrFileName, [MarshalAs(UnmanagedType.LPWStr)] string lpcwstrFilterName, out IBaseFilter ppFilter);
    [PreserveSig] int SetLogFile(IntPtr hFile);
    [PreserveSig] int Abort();
    [PreserveSig] int ShouldOperationContinue();
    [PreserveSig] int AddSourceFilterForMoniker(IMoniker pMoniker, IntPtr pCtx, [MarshalAs(UnmanagedType.LPWStr)] string lpcwstrFilterName, out IBaseFilter ppFilter);
    [PreserveSig] int ReconnectEx(IPin ppin, IntPtr pmt);
    [PreserveSig] int RenderEx(IPin pPinOut, int dwFlags, IntPtr pvContext);
}

[ComImport, Guid("6B652FFF-11FE-4FCE-92AD-0266B5D7C78F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISampleGrabber
{
    [PreserveSig] int SetOneShot([MarshalAs(UnmanagedType.Bool)] bool oneShot);
    [PreserveSig] int SetMediaType(IntPtr pType);
    [PreserveSig] int GetConnectedMediaType(IntPtr pType);
    [PreserveSig] int SetBufferSamples([MarshalAs(UnmanagedType.Bool)] bool bufferThem);
    [PreserveSig] int GetCurrentBuffer(ref int pBufferSize, IntPtr pBuffer);
    [PreserveSig] int GetCurrentSample(out IntPtr ppSample);
    [PreserveSig] int SetCallback(ISampleGrabberCB? pCallback, int whichMethodToCallback);
}

[ComImport, Guid("0579154A-2B53-4994-B0D0-E773148EFF85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISampleGrabberCB
{
    [PreserveSig] int SampleCB(double sampleTime, IntPtr pSample);
    [PreserveSig] int BufferCB(double sampleTime, IntPtr pBuffer, int bufferLen);
}

[ComImport, Guid("56A868B1-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IMediaControl
{
    [PreserveSig] int Run();
    [PreserveSig] int Pause();
    [PreserveSig] int Stop();
    [PreserveSig] int GetState(int msTimeout, out int pfs);
    [PreserveSig] int RenderFile([MarshalAs(UnmanagedType.BStr)] string strFilename);
    [PreserveSig] int AddSourceFilter([MarshalAs(UnmanagedType.BStr)] string strFilename, [MarshalAs(UnmanagedType.IUnknown)] out object ppUnk);
    [PreserveSig] int get_FilterCollection([MarshalAs(UnmanagedType.IUnknown)] out object ppUnk);
    [PreserveSig] int get_RegFilterCollection([MarshalAs(UnmanagedType.IUnknown)] out object ppUnk);
    [PreserveSig] int StopWhenReady();
}

/// <summary>
/// One live DirectShow capture graph bound to a single camera device.
/// Delivers converted Bitmaps through <see cref="FrameReady"/> on a streaming thread.
/// </summary>
internal sealed class CameraCapture : IDisposable
{
    private readonly object _sync = new();
    private readonly SampleGrabberCallback _callback;

    private IGraphBuilder? _graph;
    private ICaptureGraphBuilder2? _builder;
    private IBaseFilter? _source;
    private IBaseFilter? _grabberFilter;
    private IBaseFilter? _nullRenderer;
    private ISampleGrabber? _grabber;
    private IMediaControl? _control;

    private int _width;
    private int _height;
    private int _stride;
    private bool _isMjpg;
    private bool _isYuy2;
    private bool _isTopDown;
    private bool _running;
    private bool _disposed;

    public event Action<Bitmap>? FrameReady;

    public int Width => _width;
    public int Height => _height;

    public CameraCapture()
    {
        _callback = new SampleGrabberCallback(this);
    }

    /// <summary>Builds the graph and starts streaming. Throws on failure.</summary>
    public void Start(string devicePath, string fourCc, int width, int height, int fps)
    {
        lock (_sync)
        {
            if (_running) return;

            var source = CameraDevices.CreateFilter(devicePath)
                ?? throw new InvalidOperationException($"Camera '{devicePath}' is not available.");

            _source = source;

            var builderType = Type.GetTypeFromCLSID(new Guid("BF87B6E1-8C27-11D0-B3F0-00AA003761C5"))
                ?? throw new InvalidOperationException("DirectShow capture graph builder is missing.");

            _builder = (ICaptureGraphBuilder2)Activator.CreateInstance(builderType)!;

            var graphType = Type.GetTypeFromCLSID(new Guid("E436EBB3-524F-11CE-9F53-0020AF0BA770"))
                ?? throw new InvalidOperationException("DirectShow filter graph is missing.");

            _graph = (IGraphBuilder)Activator.CreateInstance(graphType)!;
            Check(_builder.SetFiltergraph(_graph), "SetFiltergraph");

            var grabberType = Type.GetTypeFromCLSID(new Guid("C1F400A0-3F08-11D3-9F0B-006008039E37"))
                ?? throw new InvalidOperationException("DirectShow SampleGrabber filter is missing.");
            _grabberFilter = (IBaseFilter)Activator.CreateInstance(grabberType)!;
            _grabber = (ISampleGrabber)_grabberFilter;

            var requestedSubType = FourCcToSubType(fourCc);
            SetGrabberMediaType(requestedSubType);

            _grabber.SetBufferSamples(false);
            _grabber.SetOneShot(false);
            _grabber.SetCallback(_callback, 1); // 1 = BufferCB

            var nullRendererType = Type.GetTypeFromCLSID(CameraDevices.NullRendererClsid)
                ?? throw new InvalidOperationException("DirectShow NullRenderer filter is missing.");
            _nullRenderer = (IBaseFilter)Activator.CreateInstance(nullRendererType)!;

            Check(_graph.AddFilter(_source, "Camera"), "AddFilter(camera)");
            Check(_graph.AddFilter(_grabberFilter, "Grabber"), "AddFilter(grabber)");
            Check(_graph.AddFilter(_nullRenderer, "Null"), "AddFilter(null)");

            var captureCategoryPtr = AllocGuid(CameraDevices.PinCategoryCaptureGuid);
            var mediaTypeVideoPtr  = AllocGuid(CameraDevices.MediaTypeVideoGuid);
            try
            {
                int renderHr = _builder.RenderStream(captureCategoryPtr, mediaTypeVideoPtr, _source, _grabberFilter, _nullRenderer);
                var rgb24SubType = FourCcToSubType("RGB");
                if (renderHr < 0 && requestedSubType != rgb24SubType)
                {
                    // Fallback for NV12 / I420 / non-MJPG laptop webcams: let DirectShow's
                    // built-in Color Space Converter negotiate RGB24 automatically.
                    SetGrabberMediaType(rgb24SubType);
                    renderHr = _builder.RenderStream(captureCategoryPtr, mediaTypeVideoPtr, _source, _grabberFilter, _nullRenderer);
                }
                Check(renderHr, "RenderStream");
            }
            finally
            {
                Marshal.FreeCoTaskMem(captureCategoryPtr);
                Marshal.FreeCoTaskMem(mediaTypeVideoPtr);
            }

            ReadConnectedFormat();

            _control = (IMediaControl)_graph;
            Check(_control.Run(), "Run");

            _running = true;
        }
    }

    private void SetGrabberMediaType(Guid subType)
    {
        if (_grabber is null) return;
        var mediaType = new AMMediaType
        {
            MajorType = CameraDevices.MediaTypeVideoGuid,
            SubType = subType,
            FormatType = CameraDevices.FormatTypeVideoInfoGuid
        };

        var mediaTypePtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<AMMediaType>());
        try
        {
            Marshal.StructureToPtr(mediaType, mediaTypePtr, false);
            Check(_grabber.SetMediaType(mediaTypePtr), "SetMediaType");
        }
        finally
        {
            Marshal.FreeCoTaskMem(mediaTypePtr);
        }
    }

    /// <summary>Reads the negotiated format so the callback can convert the buffer correctly.</summary>
    private void ReadConnectedFormat()
    {
        if (_grabber is null) return;

        var mediaTypePtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<AMMediaType>());
        var mediaType = default(AMMediaType);
        bool gotMediaType = false;
        try
        {
            Marshal.StructureToPtr(default(AMMediaType), mediaTypePtr, false);
            Check(_grabber.GetConnectedMediaType(mediaTypePtr), "GetConnectedMediaType");
            mediaType = Marshal.PtrToStructure<AMMediaType>(mediaTypePtr);
            gotMediaType = true;

            if (mediaType.FormatType != CameraDevices.FormatTypeVideoInfoGuid || mediaType.FormatPtr == IntPtr.Zero)
                throw new InvalidOperationException("Camera did not negotiate a video format.");

            var header = Marshal.PtrToStructure<VideoInfoHeader>(mediaType.FormatPtr);
            _width  = header.BmiHeader.Width;
            _height = Math.Abs(header.BmiHeader.Height);
            _stride = _width * 3;
            _isMjpg = header.BmiHeader.Compression == FourCcToInt("MJPG");
            _isYuy2 = header.BmiHeader.Compression == FourCcToInt("YUY2");
            _isTopDown = header.BmiHeader.Height < 0;

            if (_width <= 0 || _height <= 0)
                throw new InvalidOperationException("Camera reported an invalid frame size.");
            if (_isYuy2 && (_width & 1) != 0)
                throw new NotSupportedException("YUY2 capture requires an even frame width.");
            if (!_isMjpg && !_isYuy2 && header.BmiHeader.BitCount != 24)
                throw new NotSupportedException($"Camera pixel format is not supported (compression={header.BmiHeader.Compression}, bpp={header.BmiHeader.BitCount}). Select MJPG, YUY2 or 24-bit RGB.");
        }
        finally
        {
            if (gotMediaType)
            {
                if (mediaType.FormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mediaType.FormatPtr);
                if (mediaType.UnkPtr != IntPtr.Zero) Marshal.Release(mediaType.UnkPtr);
            }
            Marshal.FreeCoTaskMem(mediaTypePtr);
        }
    }

    /// <summary>Called from the DirectShow streaming thread for every delivered sample.</summary>
    internal void OnBuffer(IntPtr buffer, int length)
    {
        if (_disposed || buffer == IntPtr.Zero || length <= 0) return;

        try
        {
            Bitmap? frame = null;

            if (_isMjpg)
            {
                using var ms = new MemoryStream(length);
                var chunk = new byte[length];
                Marshal.Copy(buffer, chunk, 0, length);
                ms.Write(chunk, 0, length);
                ms.Position = 0;
                using var decoded = Image.FromStream(ms, false, false);
                frame = new Bitmap(decoded);
            }
            else if (_isYuy2)
            {
                // YUY2 is packed 4:2:2: Y0 U Y1 V. Convert each pair to RGB24.
                int required = checked(_width * _height * 2);
                if (length < required) return;
                var source = new byte[required];
                Marshal.Copy(buffer, source, 0, required);
                frame = new Bitmap(_width, _height, PixelFormat.Format24bppRgb);
                var data = frame.LockBits(new Rectangle(0, 0, _width, _height),
                    ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int dstStride = Math.Abs(data.Stride);
                    var row = new byte[dstStride];
                    for (int y = 0; y < _height; y++)
                    {
                        Array.Clear(row);
                        int srcY = _isTopDown ? y : (_height - 1 - y);
                        int srcOffset = srcY * _width * 2;
                        for (int x = 0; x < _width; x += 2)
                        {
                            int si = srcOffset + x * 2;
                            int y0 = source[si] - 16, u = source[si + 1] - 128;
                            int y1 = source[si + 2] - 16, v = source[si + 3] - 128;
                            WriteYuy2Pixel(row, x * 3, y0, u, v);
                            if (x + 1 < _width) WriteYuy2Pixel(row, (x + 1) * 3, y1, u, v);
                        }
                        IntPtr dst = IntPtr.Add(data.Scan0, y * data.Stride);
                        Marshal.Copy(row, 0, dst, dstStride);
                    }
                }
                finally { frame.UnlockBits(data); }
            }
            else
            {
                // Uncompressed 24-bit RGB/BGR samples.
                int rowBytes = _width * 3;
                int srcStride = (rowBytes + 3) & ~3;
                int required = checked(srcStride * _height);
                if (length < required) return;
                var source = new byte[required];
                Marshal.Copy(buffer, source, 0, required);
                frame = new Bitmap(_width, _height, PixelFormat.Format24bppRgb);
                var data = frame.LockBits(new Rectangle(0, 0, _width, _height),
                    ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int dstStride = Math.Abs(data.Stride);
                    var row = new byte[dstStride];
                    for (int y = 0; y < _height; y++)
                    {
                        int srcY = _isTopDown ? y : (_height - 1 - y);
                        Array.Clear(row);
                        Buffer.BlockCopy(source, srcY * srcStride, row, 0, Math.Min(rowBytes, dstStride));
                        Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), dstStride);
                    }
                }
                finally { frame.UnlockBits(data); }
            }

            if (frame is not null)
                FrameReady?.Invoke(frame);
        }
        catch
        {
            // A single bad sample must not kill the stream.
        }
    }

    private static void WriteYuy2Pixel(byte[] row, int offset, int y, int u, int v)
    {
        int c = Math.Max(0, y);
        int r = (298 * c + 409 * v + 128) >> 8;
        int g = (298 * c - 100 * u - 208 * v + 128) >> 8;
        int b = (298 * c + 516 * u + 128) >> 8;
        row[offset] = (byte)Math.Clamp(b, 0, 255);
        row[offset + 1] = (byte)Math.Clamp(g, 0, 255);
        row[offset + 2] = (byte)Math.Clamp(r, 0, 255);
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (!_running) return;
            _running = false;

            try { _control?.Stop(); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;

            try { _grabber?.SetCallback(null, 1); } catch { }
            try { _control?.Stop(); } catch { }

            try
            {
                if (_graph is not null)
                {
                    if (_grabberFilter is not null) _graph.RemoveFilter(_grabberFilter);
                    if (_nullRenderer is not null) _graph.RemoveFilter(_nullRenderer);
                    if (_source is not null) _graph.RemoveFilter(_source);
                }
            }
            catch { }

            Release(ref _control);
            Release(ref _grabber);
            Release(ref _nullRenderer);
            Release(ref _grabberFilter);
            Release(ref _source);
            Release(ref _builder);
            Release(ref _graph);
        }
    }

    private static void Release<T>(ref T? comObject) where T : class
    {
        if (comObject is null) return;
        try
        {
            if (Marshal.IsComObject(comObject)) Marshal.ReleaseComObject(comObject);
        }
        catch { }
        comObject = null;
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
            throw new InvalidOperationException($"{what} failed (HRESULT 0x{hr:X8}).");
    }

    private static IntPtr AllocGuid(Guid guid)
    {
        var ptr = Marshal.AllocCoTaskMem(16);
        Marshal.StructureToPtr(guid, ptr, false);
        return ptr;
    }

    private static int FourCcToInt(string fourCc)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(fourCc.PadRight(4).Substring(0, 4));
        return BitConverter.ToInt32(bytes, 0);
    }

    private static Guid FourCcToSubType(string fourCc) => fourCc switch
    {
        "MJPG" => new Guid("47504A4D-0000-0010-8000-00AA00389B71"),
        "YUY2" => new Guid("32595559-0000-0010-8000-00AA00389B71"),
        "RGB"  => new Guid("E436EB7D-524F-11CE-9F53-0020AF0BA770"),
        _      => new Guid("47504A4D-0000-0010-8000-00AA00389B71")
    };

    /// <summary>Bridges the COM callback into the managed graph object.</summary>
    private sealed class SampleGrabberCallback : ISampleGrabberCB
    {
        private readonly CameraCapture _owner;
        public SampleGrabberCallback(CameraCapture owner) => _owner = owner;

        public int SampleCB(double sampleTime, IntPtr pSample) => 0;

        public int BufferCB(double sampleTime, IntPtr pBuffer, int bufferLen)
        {
            _owner.OnBuffer(pBuffer, bufferLen);
            return 0;
        }
    }
}
