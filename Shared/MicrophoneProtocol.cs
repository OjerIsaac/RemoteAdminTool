using System.Buffers.Binary;

namespace RemoteAdminTool.Shared;

/// <summary>
/// Wire DTOs and binary PCM frame codec for Consented Live Microphone Access.
/// </summary>
public readonly record struct MicrophoneDeviceInfo(
    int DeviceIndex,
    string Name,
    int Channels
);

public readonly record struct MicrophoneListResponseMessage(
    MicrophoneDeviceInfo[] Devices,
    string? Error
);

public readonly record struct MicrophoneStartMessage(
    int DeviceIndex,
    int SampleRate = 16000
);

public readonly record struct MicrophoneStatusMessage(
    bool IsStreaming,
    string Message,
    string? DeviceName = null
);

/// <summary>
/// Compact binary framing for MicrophoneFrame payloads:
/// [4B int32 LE SampleRate][2B int16 LE Channels][2B int16 LE BitsPerSample][raw PCM bytes]
/// </summary>
public static class MicrophoneFrameCodec
{
    public const int HeaderSize = 8;

    public static byte[] Pack(int sampleRate, short channels, short bitsPerSample, ReadOnlySpan<byte> pcmBytes)
    {
        var buf = new byte[HeaderSize + pcmBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), sampleRate);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(4, 2), channels);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(6, 2), bitsPerSample);
        pcmBytes.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    public static bool TryUnpack(
        ReadOnlySpan<byte> payload,
        out int sampleRate,
        out short channels,
        out short bitsPerSample,
        out ReadOnlySpan<byte> pcmBytes)
    {
        sampleRate = 0;
        channels = 0;
        bitsPerSample = 0;
        pcmBytes = default;

        if (payload.Length <= HeaderSize)
            return false;

        sampleRate = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
        channels = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(4, 2));
        bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(6, 2));
        if (sampleRate is < 8000 or > 48000 || channels is < 1 or > 2 || bitsPerSample != 16)
            return false;

        pcmBytes = payload.Slice(HeaderSize);
        return pcmBytes.Length > 0;
    }
}
