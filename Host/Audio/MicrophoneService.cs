using System.Reflection;
using RemoteAdminTool.Shared;

namespace RemoteAdminTool.Host.Audio;

/// <summary>
/// Owns the single consented active microphone stream on the Host.
/// Packs PCM16 audio chunks into wire frames and forwards them to HostAgent.
/// </summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
internal sealed class MicrophoneService : IDisposable
{
    private readonly object _sync = new();
    private MicrophoneCapture? _capture;
    private string? _activeDeviceName;
    private bool _disposed;

    public event Action<byte[]>? FrameEncoded;
    public event Action<string>? StreamFailed;

    public bool IsStreaming
    {
        get { lock (_sync) return _capture is not null; }
    }

    public string? ActiveDeviceName
    {
        get { lock (_sync) return _activeDeviceName; }
    }

    public void Start(int deviceIndex, string deviceName, int sampleRate = 16000)
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MicrophoneService));
            StopCore();

            var cap = new MicrophoneCapture();
            cap.ChunkReady += pcm =>
            {
                var packed = MicrophoneFrameCodec.Pack(cap.SampleRate, 1, 16, pcm);
                FrameEncoded?.Invoke(packed);
            };
            cap.CaptureFailed += err => StreamFailed?.Invoke(err);

            try
            {
                cap.Start(deviceIndex, sampleRate);
            }
            catch
            {
                cap.Dispose();
                throw;
            }

            _capture = cap;
            _activeDeviceName = deviceName;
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
        var cap = _capture;
        _capture = null;
        _activeDeviceName = null;
        if (cap is not null)
        {
            try { cap.Stop(); } catch { }
            try { cap.Dispose(); } catch { }
        }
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
}
