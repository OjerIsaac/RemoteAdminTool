using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace RemoteAdminTool.Viewer.Audio;

/// <summary>
/// Zero-dependency Windows PCM16 audio playback and WAV recorder using winmm.dll (waveOut*).
/// Supports live volume scaling, mute, real-time RMS level metering, and writing standard RIFF/WAVE files.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed class AudioPlaybackService : IDisposable
{
    private const int SlotCount = 6;
    private const int MaxQueuedChunks = 8;

    private readonly object _sync = new();
    private readonly object _recSync = new();
    private readonly ConcurrentQueue<byte[]> _queue = new();

    private IntPtr _hWaveOut = IntPtr.Zero;
    private AutoResetEvent? _doneEvent;
    private CancellationTokenSource? _cts;
    private Thread? _playbackThread;
    private int _sampleRate = 16000;
    private short _channels = 1;
    private volatile bool _muted;
    private volatile float _volume = 1.0f;
    private bool _disposed;

    // Optional WAV recording state
    private FileStream? _wavStream;
    private string? _wavFilePath;
    private long _wavDataBytes;
    private int _wavSampleRate = 16000;
    private short _wavChannels = 1;

    public bool IsRecording { get { lock (_recSync) return _wavStream is not null; } }
    public string? RecordingFilePath { get { lock (_recSync) return _wavFilePath; } }
    public long RecordedBytes { get { lock (_recSync) return _wavDataBytes; } }

    public bool Muted
    {
        get => _muted;
        set => _muted = value;
    }

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 1f);
    }

    public void EnsureStarted(int sampleRate, short channels)
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_hWaveOut != IntPtr.Zero && _sampleRate == sampleRate && _channels == channels)
                return;

            StopPlaybackCore();

            _sampleRate = sampleRate is >= 8000 and <= 48000 ? sampleRate : 16000;
            _channels = channels is >= 1 and <= 2 ? channels : (short)1;

            var fmt = new WinMmOut.WAVEFORMATEX
            {
                wFormatTag = WinMmOut.WAVE_FORMAT_PCM,
                nChannels = (ushort)_channels,
                nSamplesPerSec = (uint)_sampleRate,
                wBitsPerSample = 16,
                nBlockAlign = (ushort)(_channels * 2),
                nAvgBytesPerSec = (uint)(_sampleRate * _channels * 2),
                cbSize = 0
            };

            _doneEvent = new AutoResetEvent(false);
            int err = WinMmOut.waveOutOpen(out _hWaveOut, WinMmOut.WAVE_MAPPER, ref fmt,
                _doneEvent.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMmOut.CALLBACK_EVENT);
            if (err != 0 || _hWaveOut == IntPtr.Zero)
            {
                StopPlaybackCore();
                return;
            }

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var hOut = _hWaveOut;
            var ev = _doneEvent;
            _playbackThread = new Thread(() => PlaybackLoop(hOut, ev, ct))
            {
                IsBackground = true,
                Name = "ViewerAudioPlayback"
            };
            _playbackThread.Start();
        }
    }

    /// <summary>
    /// Feeds an incoming PCM16 audio chunk into playback + optional WAV recording,
    /// returning the normalized RMS level in [0.0, 1.0] for UI metering.
    /// </summary>
    public double FeedPcm16(int sampleRate, short channels, ReadOnlySpan<byte> pcmBytes)
    {
        if (pcmBytes.Length < 2) return 0;

        EnsureStarted(sampleRate, channels);

        // Compute RMS level & write original un-muted PCM16 to WAV recording if active
        int sampleCount = pcmBytes.Length / 2;
        double sumSq = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            short s = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 2, 2));
            double norm = s / 32768.0;
            sumSq += norm * norm;
        }
        double rms = Math.Sqrt(sumSq / Math.Max(1, sampleCount));

        WriteToWavIfRecording(sampleRate, channels, pcmBytes);

        // Apply mute / volume scaling into playback buffer
        var playBuf = new byte[sampleCount * 2];
        if (!_muted && _volume > 0.001f)
        {
            float vol = _volume;
            if (vol >= 0.999f)
            {
                pcmBytes.Slice(0, playBuf.Length).CopyTo(playBuf);
            }
            else
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    short s = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 2, 2));
                    int scaled = Math.Clamp((int)(s * vol), short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(playBuf.AsSpan(i * 2, 2), (short)scaled);
                }
            }
        }

        // Keep latency bounded under network jitter
        while (_queue.Count >= MaxQueuedChunks && _queue.TryDequeue(out _)) { }
        _queue.Enqueue(playBuf);
        try { _doneEvent?.Set(); } catch { }

        return Math.Clamp(rms * 3.0, 0.0, 1.0);
    }

    public void StartRecording(string filePath, int sampleRate = 16000, short channels = 1)
    {
        lock (_recSync)
        {
            StopRecordingCore();

            _wavSampleRate = sampleRate is >= 8000 and <= 48000 ? sampleRate : 16000;
            _wavChannels = channels is >= 1 and <= 2 ? channels : (short)1;
            _wavDataBytes = 0;
            _wavFilePath = filePath;

            var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
            // Write placeholder 44-byte RIFF/WAVE header (updated with final sizes on StopRecording)
            WriteWavHeader(fs, _wavSampleRate, _wavChannels, 16, 0);
            _wavStream = fs;
        }
    }

    public (string? FilePath, long DataBytes) StopRecording()
    {
        lock (_recSync)
        {
            return StopRecordingCore();
        }
    }

    private void WriteToWavIfRecording(int sampleRate, short channels, ReadOnlySpan<byte> pcmBytes)
    {
        lock (_recSync)
        {
            if (_wavStream is null) return;
            try
            {
                if (_wavDataBytes == 0 && (sampleRate != _wavSampleRate || channels != _wavChannels))
                {
                    _wavSampleRate = sampleRate;
                    _wavChannels = channels;
                }
                _wavStream.Write(pcmBytes);
                _wavDataBytes += pcmBytes.Length;
            }
            catch
            {
                StopRecordingCore();
            }
        }
    }

    private (string? FilePath, long DataBytes) StopRecordingCore()
    {
        var fs = _wavStream;
        var path = _wavFilePath;
        var dataBytes = _wavDataBytes;
        _wavStream = null;
        _wavFilePath = null;
        _wavDataBytes = 0;

        if (fs is not null)
        {
            try
            {
                fs.Seek(0, SeekOrigin.Begin);
                WriteWavHeader(fs, _wavSampleRate, _wavChannels, 16, (uint)Math.Min(dataBytes, uint.MaxValue - 36));
                fs.Flush();
            }
            catch { }
            try { fs.Dispose(); } catch { }
        }

        return (path, dataBytes);
    }

    private static void WriteWavHeader(Stream s, int sampleRate, short channels, short bitsPerSample, uint dataSize)
    {
        Span<byte> hdr = stackalloc byte[44];
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 36 + dataSize);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[20..22], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[22..24], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[28..32], (uint)(sampleRate * channels * (bitsPerSample / 8)));
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[32..34], (ushort)(channels * (bitsPerSample / 8)));
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[34..36], (ushort)bitsPerSample);
        "data"u8.CopyTo(hdr[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[40..44], dataSize);
        s.Write(hdr);
    }

    private void PlaybackLoop(IntPtr hWaveOut, AutoResetEvent ev, CancellationToken ct)
    {
        uint hdrSize = (uint)Marshal.SizeOf<WinMmOut.WAVEHDR>();
        var active = new List<OutBuffer>(SlotCount);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Reclaim finished playback buffers
                for (int i = active.Count - 1; i >= 0; i--)
                {
                    var b = active[i];
                    var hdr = Marshal.PtrToStructure<WinMmOut.WAVEHDR>(b.HeaderPtr);
                    if ((hdr.dwFlags & WinMmOut.WHDR_DONE) != 0)
                    {
                        try { WinMmOut.waveOutUnprepareHeader(hWaveOut, b.HeaderPtr, hdrSize); } catch { }
                        b.Dispose();
                        active.RemoveAt(i);
                    }
                }

                // Submit queued audio chunks while slots are free
                while (active.Count < SlotCount && _queue.TryDequeue(out var chunk))
                {
                    var ob = new OutBuffer(chunk);
                    if (WinMmOut.waveOutPrepareHeader(hWaveOut, ob.HeaderPtr, hdrSize) == 0 &&
                        WinMmOut.waveOutWrite(hWaveOut, ob.HeaderPtr, hdrSize) == 0)
                    {
                        active.Add(ob);
                    }
                    else
                    {
                        ob.Dispose();
                    }
                }

                ev.WaitOne(35);
            }
        }
        catch { }
        finally
        {
            try { WinMmOut.waveOutReset(hWaveOut); } catch { }
            foreach (var b in active)
            {
                try { WinMmOut.waveOutUnprepareHeader(hWaveOut, b.HeaderPtr, hdrSize); } catch { }
                b.Dispose();
            }
        }
    }

    public void Stop()
    {
        StopRecording();
        lock (_sync)
        {
            StopPlaybackCore();
        }
    }

    private void StopPlaybackCore()
    {
        try { _cts?.Cancel(); } catch { }
        try { _doneEvent?.Set(); } catch { }

        var thread = _playbackThread;
        _playbackThread = null;
        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            try { thread.Join(1000); } catch { }
        }

        if (_hWaveOut != IntPtr.Zero)
        {
            try { WinMmOut.waveOutReset(_hWaveOut); } catch { }
            try { WinMmOut.waveOutClose(_hWaveOut); } catch { }
            _hWaveOut = IntPtr.Zero;
        }

        while (_queue.TryDequeue(out _)) { }
        try { _doneEvent?.Dispose(); } catch { }
        _doneEvent = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
    }

    public void Dispose()
    {
        StopRecording();
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            StopPlaybackCore();
        }
    }

    private sealed class OutBuffer : IDisposable
    {
        public readonly IntPtr HeaderPtr;
        private GCHandle _pin;

        public OutBuffer(byte[] data)
        {
            _pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinMmOut.WAVEHDR>());
            var hdr = new WinMmOut.WAVEHDR
            {
                lpData = _pin.AddrOfPinnedObject(),
                dwBufferLength = (uint)data.Length,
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
            if (HeaderPtr != IntPtr.Zero) Marshal.FreeHGlobal(HeaderPtr);
            if (_pin.IsAllocated) _pin.Free();
        }
    }
}

[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal static class WinMmOut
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
    public static extern int waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    public static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    public static extern int waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    public static extern int waveOutClose(IntPtr hwo);
}
