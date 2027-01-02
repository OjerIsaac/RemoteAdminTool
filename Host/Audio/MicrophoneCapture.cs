using System.Reflection;
using System.Runtime.InteropServices;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.Audio;

/// <summary>
/// Zero-dependency Windows microphone enumeration and capture using winmm.dll (waveIn*).
/// Captures 16 kHz / 16-bit / Mono PCM in 50ms chunks via CALLBACK_EVENT + pinned buffers.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal static class MicrophoneDevices
{
    public static List<MicrophoneDeviceInfo> Enumerate()
    {
        var list = new List<MicrophoneDeviceInfo>();
        uint count = WinMmIn.waveInGetNumDevs();
        int capsSize = Marshal.SizeOf<WinMmIn.WAVEINCAPSW>();

        for (uint i = 0; i < count; i++)
        {
            if (WinMmIn.waveInGetDevCapsW((IntPtr)i, out var caps, (uint)capsSize) == 0)
            {
                var name = string.IsNullOrWhiteSpace(caps.szPname) ? $"Microphone #{i + 1}" : caps.szPname.Trim();
                int ch = caps.wChannels is >= 1 and <= 2 ? caps.wChannels : 1;
                list.Add(new MicrophoneDeviceInfo((int)i, name, ch));
            }
        }
        return list;
    }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed class MicrophoneCapture : IDisposable
{
    private const int BufferCount = 4;
    private const int ChunkMs = 50;

    private readonly object _sync = new();
    private IntPtr _hWaveIn = IntPtr.Zero;
    private AutoResetEvent? _bufferEvent;
    private CancellationTokenSource? _cts;
    private Thread? _captureThread;
    private PinnedWaveBuffer[]? _buffers;
    private int _sampleRate = 16000;
    private bool _disposed;

    public event Action<byte[]>? ChunkReady;
    public event Action<string>? CaptureFailed;

    public int SampleRate => _sampleRate;

    public void Start(int deviceIndex, int sampleRate = 16000)
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MicrophoneCapture));
            StopCore();

            _sampleRate = sampleRate is >= 8000 and <= 48000 ? sampleRate : 16000;
            uint devId = deviceIndex < 0 ? WinMmIn.WAVE_MAPPER : (uint)deviceIndex;

            var fmt = new WinMmIn.WAVEFORMATEX
            {
                wFormatTag = WinMmIn.WAVE_FORMAT_PCM,
                nChannels = 1,
                nSamplesPerSec = (uint)_sampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = (uint)(_sampleRate * 2),
                cbSize = 0
            };

            _bufferEvent = new AutoResetEvent(false);
            IntPtr eventHandle = _bufferEvent.SafeWaitHandle.DangerousGetHandle();

            int openErr = WinMmIn.waveInOpen(out _hWaveIn, devId, ref fmt, eventHandle, IntPtr.Zero, WinMmIn.CALLBACK_EVENT);
            if (openErr != 0 || _hWaveIn == IntPtr.Zero)
            {
                StopCore();
                throw new InvalidOperationException($"Could not open microphone device #{deviceIndex} (winmm error {openErr}).");
            }

            int bytesPerChunk = (_sampleRate * 2 * ChunkMs) / 1000;
            if ((bytesPerChunk & 1) != 0) bytesPerChunk++;
            int hdrSize = Marshal.SizeOf<WinMmIn.WAVEHDR>();

            _buffers = new PinnedWaveBuffer[BufferCount];
            try
            {
                for (int i = 0; i < BufferCount; i++)
                {
                    var b = new PinnedWaveBuffer(bytesPerChunk);
                    _buffers[i] = b;

                    int prepErr = WinMmIn.waveInPrepareHeader(_hWaveIn, b.HeaderPtr, (uint)hdrSize);
                    if (prepErr != 0)
                        throw new InvalidOperationException($"waveInPrepareHeader failed (error {prepErr}).");
                    b.Prepared = true;

                    int addErr = WinMmIn.waveInAddBuffer(_hWaveIn, b.HeaderPtr, (uint)hdrSize);
                    if (addErr != 0)
                        throw new InvalidOperationException($"waveInAddBuffer failed (error {addErr}).");
                }

                int startErr = WinMmIn.waveInStart(_hWaveIn);
                if (startErr != 0)
                    throw new InvalidOperationException($"waveInStart failed (error {startErr}).");
            }
            catch
            {
                StopCore();
                throw;
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var hIn = _hWaveIn;
            var ev = _bufferEvent;
            var bufs = _buffers;

            _captureThread = new Thread(() => CaptureLoop(hIn, ev, bufs, (uint)hdrSize, ct))
            {
                IsBackground = true,
                Name = "HostMicrophoneCapture"
            };
            _captureThread.Start();
        }
    }

    private void CaptureLoop(IntPtr hWaveIn, AutoResetEvent ev, PinnedWaveBuffer[] bufs, uint hdrSize, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ev.WaitOne(100);
                if (ct.IsCancellationRequested) break;

                for (int i = 0; i < bufs.Length; i++)
                {
                    if (ct.IsCancellationRequested) break;

                    var b = bufs[i];
                    var hdr = Marshal.PtrToStructure<WinMmIn.WAVEHDR>(b.HeaderPtr);
                    if ((hdr.dwFlags & WinMmIn.WHDR_DONE) == 0)
                        continue;

                    int recorded = (int)Math.Min(hdr.dwBytesRecorded, (uint)b.Data.Length);
                    if (recorded > 0)
                    {
                        var copy = new byte[recorded];
                        Buffer.BlockCopy(b.Data, 0, copy, 0, recorded);
                        ChunkReady?.Invoke(copy);
                    }

                    // Clear DONE flag and re-queue buffer for continuous capture
                    hdr.dwFlags &= ~WinMmIn.WHDR_DONE;
                    hdr.dwBytesRecorded = 0;
                    Marshal.StructureToPtr(hdr, b.HeaderPtr, false);

                    int addErr = WinMmIn.waveInAddBuffer(hWaveIn, b.HeaderPtr, hdrSize);
                    if (addErr != 0 && !ct.IsCancellationRequested)
                    {
                        CaptureFailed?.Invoke($"Microphone stream interrupted (winmm error {addErr}).");
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                CaptureFailed?.Invoke(ex.Message);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            StopCore();
        }
    }

    private void StopCore()
    {
        try { _cts?.Cancel(); } catch { }
        try { _bufferEvent?.Set(); } catch { }

        var thread = _captureThread;
        _captureThread = null;
        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            try { thread.Join(1000); } catch { }
        }

        if (_hWaveIn != IntPtr.Zero)
        {
            try { WinMmIn.waveInStop(_hWaveIn); } catch { }
            try { WinMmIn.waveInReset(_hWaveIn); } catch { }

            if (_buffers is not null)
            {
                uint hdrSize = (uint)Marshal.SizeOf<WinMmIn.WAVEHDR>();
                foreach (var b in _buffers)
                {
                    if (b is not null && b.Prepared)
                    {
                        try { WinMmIn.waveInUnprepareHeader(_hWaveIn, b.HeaderPtr, hdrSize); } catch { }
                        b.Prepared = false;
                    }
                }
            }

            try { WinMmIn.waveInClose(_hWaveIn); } catch { }
            _hWaveIn = IntPtr.Zero;
        }

        if (_buffers is not null)
        {
            foreach (var b in _buffers)
                b?.Dispose();
            _buffers = null;
        }

        try { _bufferEvent?.Dispose(); } catch { }
        _bufferEvent = null;

        try { _cts?.Dispose(); } catch { }
        _cts = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            StopCore();
        }
    }

    private sealed class PinnedWaveBuffer : IDisposable
    {
        public readonly byte[] Data;
        public readonly IntPtr HeaderPtr;
        public bool Prepared;
        private GCHandle _dataPin;

        public PinnedWaveBuffer(int size)
        {
            Data = new byte[size];
            _dataPin = GCHandle.Alloc(Data, GCHandleType.Pinned);
            HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinMmIn.WAVEHDR>());
            var hdr = new WinMmIn.WAVEHDR
            {
                lpData = _dataPin.AddrOfPinnedObject(),
                dwBufferLength = (uint)size,
                dwBytesRecorded = 0,
                dwUser = IntPtr.Zero,
                dwFlags = 0,
                dwLoops = 0,
                lpNext = IntPtr.Zero,
                reserved = IntPtr.Zero
            };
            Marshal.StructureToPtr(hdr, HeaderPtr, false);
        }

        public void Dispose()
        {
            if (HeaderPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(HeaderPtr);
            if (_dataPin.IsAllocated)
                _dataPin.Free();
        }
    }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal static class WinMmIn
{
    public const uint WAVE_MAPPER = unchecked((uint)-1);
    public const ushort WAVE_FORMAT_PCM = 1;
    public const uint CALLBACK_EVENT = 0x00050000;
    public const uint WHDR_DONE = 0x00000001;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    public struct WAVEINCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    public static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    public static extern int waveInGetDevCapsW(IntPtr uDeviceID, out WAVEINCAPSW pwic, uint cbwic);

    [DllImport("winmm.dll")]
    public static extern int waveInOpen(out IntPtr phwi, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    public static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    public static extern int waveInStop(IntPtr hwi);

    [DllImport("winmm.dll")]
    public static extern int waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    public static extern int waveInClose(IntPtr hwi);
}
