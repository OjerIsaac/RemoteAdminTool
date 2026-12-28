using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;

namespace RemoteAdminTool.Shared;

// ---- Camera wire helpers ----
// Camera frames travel as their own MessageType (CameraFrame / CameraSnapshotResponse) so the
// relay never has to look inside them. Payload layout for both is:
//     [4-byte width][4-byte height][JPEG bytes]
// The JPEG is produced by the Host with the system encoder and decoded by the Viewer with
// WPF's BitmapFrame, so neither side needs a third-party imaging package.

public static class CameraFrameCodec
{
    /// <summary>Packs a JPEG frame into the wire payload layout.</summary>
    public static byte[] Pack(int width, int height, byte[] jpeg)
    {
        var payload = new byte[8 + jpeg.Length];
        BitConverter.TryWriteBytes(payload.AsSpan(0, 4), width);
        BitConverter.TryWriteBytes(payload.AsSpan(4, 4), height);
        jpeg.CopyTo(payload, 8);
        return payload;
    }

    /// <summary>Unpacks a wire payload into dimensions + JPEG bytes.</summary>
    public static (int Width, int Height, byte[] Jpeg) Unpack(byte[] payload)
    {
        if (payload.Length < 9)
            throw new InvalidDataException("Camera frame payload is truncated.");

        int width  = BitConverter.ToInt32(payload, 0);
        int height = BitConverter.ToInt32(payload, 4);
        var jpeg   = new byte[payload.Length - 8];
        Buffer.BlockCopy(payload, 8, jpeg, 0, jpeg.Length);
        return (width, height, jpeg);
    }
}

/// <summary>
/// DirectShow device enumeration. Uses the system device enumerator directly so the Host
/// needs no extra NuGet package and no native binary to ship.
/// </summary>
[SupportedOSPlatform("windows")]
public static class CameraDevices
{
    private const int CLSID_SystemDeviceEnum = 0x62BE5D10;
    private const int CLSID_VideoInputDeviceCategory = unchecked((int)0x860BB310);
    private const int CLSID_NullRenderer = unchecked((int)0xC1F400A4);

    private static readonly Guid ClsidSystemDeviceEnum = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    private static readonly Guid ClsidVideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
    private static readonly Guid ClsidNullRenderer = new("C1F400A4-3F08-11D3-9F0B-006008039E37");
    private static readonly Guid IidIBaseFilter = new("56A86895-0AD4-11CE-B03A-0020AF0BA770");
    private static readonly Guid IidIPin = new("56A86891-0AD4-11CE-B03A-0020AF0BA770");
    private static readonly Guid IidIEnumPins = new("56A86892-0AD4-11CE-B03A-0020AF0BA770");
    private static readonly Guid IidIEnumMoniker = new("00000102-0000-0000-C000-000000000046");
    private static readonly Guid IidIPropertyBag = new("55272A00-42CB-11CE-8135-00AA004BB851");

    private static readonly Guid PinCategoryCapture = new("FB6C4281-0353-11D1-905F-0000C0CC16BA");
    private static readonly Guid PropSetIdPin = new("9B00F101-56F7-11D1-B3F1-00AA0047BA4F");
    private const int AmpPropertyPinCategory = 0;
    private static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid FormatTypeVideoInfo = new("05589F80-C356-11CE-BF01-00AA0055595A");

    /// <summary>
    /// Lists every attached camera. The diagnostic overload preserves the underlying
    /// DirectShow/COM failure so the Host can report why discovery returned no devices.
    /// </summary>
    public static List<CameraDeviceData> Enumerate() => Enumerate(out _);

    public static List<CameraDeviceData> Enumerate(out string? diagnostic)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            List<CameraDeviceData>? staResult = null;
            string? staDiag = null;
            var t = new Thread(() => staResult = EnumerateCore(out staDiag))
            {
                IsBackground = true,
                Name = "DirectShowCameraEnum"
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(TimeSpan.FromSeconds(10));
            diagnostic = staDiag ?? (staResult is null ? "Camera discovery timed out." : null);
            return staResult ?? new List<CameraDeviceData>();
        }

        return EnumerateCore(out diagnostic);
    }

    private static List<CameraDeviceData> EnumerateCore(out string? diagnostic)
    {
        var results = new List<CameraDeviceData>();
        var deviceErrors = new List<string>();
        object? devEnumObj = null;
        IEnumMoniker? enumMoniker = null;
        diagnostic = null;

        try
        {
            var devEnumType = Type.GetTypeFromCLSID(ClsidSystemDeviceEnum, throwOnError: false);
            if (devEnumType is null)
            {
                diagnostic = "DirectShow System Device Enumerator is not registered on this Windows installation.";
                return results;
            }

            devEnumObj = Activator.CreateInstance(devEnumType);
            if (devEnumObj is not ICreateDevEnum createDevEnum)
            {
                diagnostic = "Windows created the DirectShow enumerator, but its ICreateDevEnum interface was unavailable.";
                return results;
            }

            int hr = createDevEnum.CreateClassEnumerator(ClsidVideoInputDeviceCategory, out enumMoniker, 0);
            if (hr == 1)
            {
                diagnostic = "Windows DirectShow reports no video-input devices. Check that a camera is connected, enabled, and available to desktop apps in Windows Privacy settings.";
                return results;
            }
            if (hr != 0)
                Marshal.ThrowExceptionForHR(hr);
            if (enumMoniker is null)
            {
                diagnostic = "DirectShow returned success but did not provide a camera enumerator.";
                return results;
            }

            var monikers = new IMoniker[1];
            while (enumMoniker.Next(1, monikers, out int fetched) == 0 && fetched == 1)
            {
                var moniker = monikers[0];
                try
                {
                    string? friendlyName = ReadFriendlyName(moniker);
                    if (string.IsNullOrWhiteSpace(friendlyName))
                        throw new InvalidOperationException("DirectShow returned a camera device without a readable FriendlyName property.");

                    string devicePath = ReadDevicePath(moniker) ?? friendlyName!;
                    var formats = ReadFormats(moniker);

                    results.Add(new CameraDeviceData(
                        devicePath,
                        friendlyName!,
                        results.Count == 0,
                        formats.Count > 0 ? formats.ToArray() : DefaultFormats()));
                }
                catch (Exception ex)
                {
                    deviceErrors.Add($"{ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    if (Marshal.IsComObject(moniker))
                        Marshal.ReleaseComObject(moniker);
                }
            }
        }
        catch (Exception ex)
        {
            diagnostic = $"Camera discovery failed: {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            try
            {
                if (enumMoniker is not null && Marshal.IsComObject(enumMoniker))
                    Marshal.ReleaseComObject(enumMoniker);
            }
            catch { /* Preserve the discovery result/diagnostic. */ }

            try
            {
                if (devEnumObj is not null && Marshal.IsComObject(devEnumObj))
                    Marshal.ReleaseComObject(devEnumObj);
            }
            catch { /* Preserve the discovery result/diagnostic. */ }
        }

        if (results.Count == 0 && deviceErrors.Count > 0)
        {
            diagnostic = "Windows found camera device entries, but none could be read: " +
                string.Join(" | ", deviceErrors.Take(3));
        }

        return results;
    }

    /// <summary>Fallback format list for drivers that refuse to expose their media types.</summary>
    public static CameraFormatData[] DefaultFormats() => new[]
    {
        new CameraFormatData(1280, 720, 30, "MJPG"),
        new CameraFormatData(640, 480, 30, "MJPG"),
        new CameraFormatData(640, 480, 30, "YUY2")
    };

    private static string? ReadFriendlyName(IMoniker moniker)
    {
        object? bagObj = null;
        try
        {
            var bagId = IidIPropertyBag;
            moniker.BindToStorage(null!, null!, ref bagId, out bagObj);
            if (bagObj is not IPropertyBag bag) return null;

            // IPropertyBag::Read takes an [In, Out] VARIANT* initialized to VT_EMPTY.
            object? value = null;
            int hr = bag.Read("FriendlyName", ref value, IntPtr.Zero);
            if (hr != 0) Marshal.ThrowExceptionForHR(hr);
            return value as string;
        }
        finally
        {
            if (bagObj is not null && Marshal.IsComObject(bagObj))
                Marshal.ReleaseComObject(bagObj);
        }
    }

    private static string? ReadDevicePath(IMoniker moniker)
    {
        object? bagObj = null;
        try
        {
            var bagId = IidIPropertyBag;
            moniker.BindToStorage(null!, null!, ref bagId, out bagObj);
            if (bagObj is not IPropertyBag bag) return null;

            object? value = null;
            int hr = bag.Read("DevicePath", ref value, IntPtr.Zero);
            if (hr != 0) return null;
            return value as string;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (bagObj is not null && Marshal.IsComObject(bagObj))
                Marshal.ReleaseComObject(bagObj);
        }
    }

    /// <summary>Reads the capture pin's media types so the Viewer can offer real resolutions.</summary>
    private static List<CameraFormatData> ReadFormats(IMoniker moniker)
    {
        var formats = new List<CameraFormatData>();
        object? filterObj = null;
        try
        {
            var filterId = IidIBaseFilter;
            moniker.BindToObject(null!, null!, ref filterId, out filterObj);
            if (filterObj is not IBaseFilter filter) return formats;

            if (filter.EnumPins(out var enumPins) != 0 || enumPins is null) return formats;

            try
            {
                var pins = new IPin[1];
                while (enumPins.Next(1, pins, out int fetched) == 0 && fetched == 1)
                {
                    var pin = pins[0];
                    try
                    {
                        if (pin.QueryPinInfo(out var pinInfo) != 0) continue;
                        try
                        {
                            if (pinInfo.Dir != 1) continue; // PIN_OUTPUT
                        }
                        finally
                        {
                            if (pinInfo.Filter != IntPtr.Zero)
                                Marshal.Release(pinInfo.Filter);
                        }
                        if (!IsCapturePin(pin)) continue;

                        if (pin.EnumMediaTypes(out var enumTypes) != 0 || enumTypes is null) continue;
                        try
                        {
                            var types = new IntPtr[1];
                            while (enumTypes.Next(1, types, out int typeFetched) == 0 && typeFetched == 1)
                            {
                                try
                                {
                                    var format = ParseMediaType(types[0]);
                                    if (format is not null && !formats.Contains(format.Value))
                                        formats.Add(format.Value);
                                }
                                finally
                                {
                                    FreeMediaType(types[0]);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(enumTypes);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(pin);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumPins);
            }
        }
        catch
        {
            // Ignore drivers that throw while enumerating.
        }
        finally
        {
            if (filterObj is not null) Marshal.ReleaseComObject(filterObj);
        }

        return formats;
    }

    /// <summary>
    /// Reads the AMPROPERTY_PIN_CATEGORY property. DirectShow exposes the pin category through
    /// IKsPropertySet, not through an IPin method, so a plain vtable call cannot reach it.
    /// </summary>
    private static bool IsCapturePin(IPin pin)
    {
        if (pin is not IKsPropertySet propSet) return true; // no property set: assume capture

        var propSetId = PropSetIdPin;
        int size = Marshal.SizeOf<Guid>();
        IntPtr buffer = Marshal.AllocCoTaskMem(size);
        try
        {
            if (propSetSetGet(propSet, ref propSetId, AmpPropertyPinCategory, buffer, size, out int returned) != 0)
                return true;
            if (returned < size) return true;

            var category = Marshal.PtrToStructure<Guid>(buffer);
            return category == PinCategoryCapture;
        }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
        }
    }

    private static int propSetSetGet(IKsPropertySet propSet, ref Guid propSetId, int propId, IntPtr buffer, int size, out int returned)
        => propSet.Get(ref propSetId, propId, IntPtr.Zero, 0, buffer, size, out returned);

    private static void FreeMediaType(IntPtr mediaTypePtr)
    {
        if (mediaTypePtr == IntPtr.Zero) return;
        try
        {
            var mt = Marshal.PtrToStructure<AMMediaType>(mediaTypePtr);
            if (mt.FormatPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(mt.FormatPtr);
            if (mt.UnkPtr != IntPtr.Zero)
                Marshal.Release(mt.UnkPtr);
        }
        catch { }
        Marshal.FreeCoTaskMem(mediaTypePtr);
    }

    private static CameraFormatData? ParseMediaType(IntPtr mediaTypePtr)
    {
        if (mediaTypePtr == IntPtr.Zero) return null;

        var mediaType = Marshal.PtrToStructure<AMMediaType>(mediaTypePtr);
        if (mediaType.MajorType != MediaTypeVideo) return null;
        if (mediaType.FormatType != FormatTypeVideoInfo) return null;
        if (mediaType.FormatPtr == IntPtr.Zero) return null;

        var header = Marshal.PtrToStructure<VideoInfoHeader>(mediaType.FormatPtr);
        int width  = header.BmiHeader.Width;
        int height = Math.Abs(header.BmiHeader.Height);
        if (width <= 0 || height <= 0) return null;

        int fps = header.AvgTimePerFrame > 0
            ? (int)Math.Round(10_000_000d / header.AvgTimePerFrame)
            : 30;
        if (fps <= 0 || fps > 240) fps = 30;

        string fourCc = FourCcToString(header.BmiHeader.Compression);
        if (fourCc is not ("MJPG" or "YUY2" or "RGB")) return null;
        if (fourCc == "RGB" && header.BmiHeader.BitCount != 24) return null;

        return new CameraFormatData(width, height, fps, fourCc);
    }

    private static string FourCcToString(int compression)
    {
        if (compression == 0) return "RGB";
        var bytes = BitConverter.GetBytes(compression);
        var text = Encoding.ASCII.GetString(bytes).TrimEnd('\0');
        return text.Length == 0 ? "RGB" : text;
    }

    /// <summary>Creates a DirectShow filter for a device path (used by the Host capture engine).</summary>
    public static IBaseFilter? CreateFilter(string devicePath)
    {
        object? devEnumObj = null;
        IEnumMoniker? enumMoniker = null;
        try
        {
            var devEnumType = Type.GetTypeFromCLSID(ClsidSystemDeviceEnum);
            if (devEnumType is null) return null;

            devEnumObj = Activator.CreateInstance(devEnumType);
            if (devEnumObj is not ICreateDevEnum createDevEnum) return null;

            if (createDevEnum.CreateClassEnumerator(ClsidVideoInputDeviceCategory, out enumMoniker, 0) != 0)
                return null;
            if (enumMoniker is null) return null;

            var monikers = new IMoniker[1];
            while (enumMoniker.Next(1, monikers, out int fetched) == 0 && fetched == 1)
            {
                var moniker = monikers[0];
                try
                {
                    string? name = ReadFriendlyName(moniker);
                    string? path = ReadDevicePath(moniker);
                    if (name != devicePath && path != devicePath) continue;

                    var filterId = IidIBaseFilter;
                    moniker.BindToObject(null!, null!, ref filterId, out object filterObj);
                    return filterObj as IBaseFilter;
                }
                finally
                {
                    Marshal.ReleaseComObject(moniker);
                }
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (enumMoniker is not null) Marshal.ReleaseComObject(enumMoniker);
            if (devEnumObj is not null) Marshal.ReleaseComObject(devEnumObj);
        }

        return null;
    }

    public static Guid NullRendererClsid => ClsidNullRenderer;
    public static Guid IidIBaseFilterGuid => IidIBaseFilter;
    public static Guid IidIPinGuid => IidIPin;
    public static Guid IidIEnumPinsGuid => IidIEnumPins;
    public static Guid PinCategoryCaptureGuid => PinCategoryCapture;
    public static Guid MediaTypeVideoGuid => MediaTypeVideo;
    public static Guid FormatTypeVideoInfoGuid => FormatTypeVideoInfo;
    public static Guid ClsidVideoInputDeviceCategoryGuid => ClsidVideoInputDeviceCategory;
    public static Guid ClsidSystemDeviceEnumGuid => ClsidSystemDeviceEnum;
    public const int ClsidSystemDeviceEnumValue = CLSID_SystemDeviceEnum;
    public const int ClsidVideoInputDeviceCategoryValue = CLSID_VideoInputDeviceCategory;
    public const int ClsidNullRendererValue = CLSID_NullRenderer;
}

// ---- DirectShow interop ----

[ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ICreateDevEnum
{
    [PreserveSig] int CreateClassEnumerator([In, MarshalAs(UnmanagedType.LPStruct)] Guid clsidDeviceClass, out IEnumMoniker ppEnumMoniker, [In] int dwFlags);
}

[ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPropertyBag
{
    [PreserveSig] int Read(
        [In, MarshalAs(UnmanagedType.LPWStr)] string pszPropName,
        [In, Out, MarshalAs(UnmanagedType.Struct)] ref object? pVar,
        IntPtr pErrorLog);

    [PreserveSig] int Write(
        [In, MarshalAs(UnmanagedType.LPWStr)] string pszPropName,
        [In, MarshalAs(UnmanagedType.Struct)] object pVar);
}

[ComImport, Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IBaseFilter
{
    // IPersist
    [PreserveSig] int GetClassID(out Guid pClassID);
    // IMediaFilter
    [PreserveSig] int Stop();
    [PreserveSig] int Pause();
    [PreserveSig] int Run(long tStart);
    [PreserveSig] int GetState(int dwMilliSecsTimeout, out int filtState);
    [PreserveSig] int SetSyncSource(IntPtr pClock);
    [PreserveSig] int GetSyncSource(out IntPtr pClock);
    // IBaseFilter
    [PreserveSig] int EnumPins(out IEnumPins ppEnum);
    [PreserveSig] int FindPin([MarshalAs(UnmanagedType.LPWStr)] string Id, out IPin ppPin);
    [PreserveSig] int QueryFilterInfo(out FilterInfo pInfo);
    [PreserveSig] int JoinFilterGraph(IntPtr pGraph, [MarshalAs(UnmanagedType.LPWStr)] string pName);
    [PreserveSig] int QueryVendorInfo([MarshalAs(UnmanagedType.LPWStr)] out string pVendorInfo);
}

[ComImport, Guid("56A86892-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEnumPins
{
    [PreserveSig] int Next([In] int cPins, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IPin[] ppPins, out int pcFetched);
    [PreserveSig] int Skip([In] int cPins);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out IEnumPins ppEnum);
}

[ComImport, Guid("56A86891-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPin
{
    [PreserveSig] int Connect(IPin pReceivePin, IntPtr pmt);
    [PreserveSig] int ReceiveConnection(IPin pConnector, IntPtr pmt);
    [PreserveSig] int Disconnect();
    [PreserveSig] int ConnectedTo(out IPin ppPin);
    [PreserveSig] int ConnectionMediaType(IntPtr pmt);
    [PreserveSig] int QueryPinInfo(out PinInfo pInfo);
    [PreserveSig] int QueryId([MarshalAs(UnmanagedType.LPWStr)] out string Id);
    [PreserveSig] int QueryAccept(IntPtr pmt);
    [PreserveSig] int EnumMediaTypes(out IEnumMediaTypes ppEnum);
    [PreserveSig] int QueryInternalConnections(IntPtr apPin, ref int nPin);
    [PreserveSig] int EndOfStream();
    [PreserveSig] int BeginFlush();
    [PreserveSig] int EndFlush();
    [PreserveSig] int NewSegment(long tStart, long tStop, double dRate);
}

[ComImport, Guid("89C31040-846B-11CE-97D3-00AA0055595A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEnumMediaTypes
{
    [PreserveSig] int Next([In] int cMediaTypes, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] ppMediaTypes, out int pcFetched);
    [PreserveSig] int Skip([In] int cMediaTypes);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out IEnumMediaTypes ppEnum);
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct FilterInfo
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string AchName;
    public IntPtr PGraph;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct PinInfo
{
    public IntPtr Filter;
    public int Dir;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
}

[ComImport, Guid("31EFAC30-515C-11D0-A9AA-00AA006BC80B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IKsPropertySet
{
    [PreserveSig] int Get([In] ref Guid guidPropSet, [In] int dwPropId, IntPtr pInstanceData, [In] int cbInstanceData, IntPtr pPropData, [In] int cbPropData, out int pcbReturned);
    [PreserveSig] int Set([In] ref Guid guidPropSet, [In] int dwPropId, IntPtr pInstanceData, [In] int cbInstanceData, IntPtr pPropData, [In] int cbPropData);
    [PreserveSig] int QuerySupported([In] ref Guid guidPropSet, [In] int dwPropId, out int pTypeSupport);
}

[StructLayout(LayoutKind.Sequential)]
public struct AMMediaType
{
    public Guid MajorType;
    public Guid SubType;
    [MarshalAs(UnmanagedType.Bool)] public bool FixedSizeSamples;
    [MarshalAs(UnmanagedType.Bool)] public bool TemporalCompression;
    public int SampleSize;
    public Guid FormatType;
    public IntPtr UnkPtr;
    public int FormatSize;
    public IntPtr FormatPtr;
}

[StructLayout(LayoutKind.Sequential)]
public struct BitmapInfoHeader
{
    public int Size;
    public int Width;
    public int Height;
    public short Planes;
    public short BitCount;
    public int Compression;
    public int SizeImage;
    public int XPelsPerMeter;
    public int YPelsPerMeter;
    public int ClrUsed;
    public int ClrImportant;
}

[StructLayout(LayoutKind.Sequential)]
public struct VideoInfoHeader
{
    public int SrcRectRight;
    public int SrcRectBottom;
    public int SrcRectLeft;
    public int SrcRectTop;
    public int TargetRectRight;
    public int TargetRectBottom;
    public int TargetRectLeft;
    public int TargetRectTop;
    public int BitRate;
    public int BitErrorRate;
    public long AvgTimePerFrame;
    public BitmapInfoHeader BmiHeader;
}

/// <summary>
/// Convenience overload for <see cref="IEnumMoniker"/>: the BCL declaration takes the
/// fetched count as an <see cref="IntPtr"/>, which makes every call site allocate by hand.
/// </summary>
internal static class EnumMonikerExtensions
{
    public static int Next(this IEnumMoniker enumerator, int celt, IMoniker[] rgelt, out int fetched)
    {
        IntPtr fetchedPtr = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            int hr = enumerator.Next(celt, rgelt, fetchedPtr);
            fetched = hr == 0 ? Marshal.ReadInt32(fetchedPtr) : 0;
            return hr;
        }
        finally
        {
            Marshal.FreeCoTaskMem(fetchedPtr);
        }
    }
}
