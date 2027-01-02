// Shared/AuxWorkspaceProtocol.cs
using System;
using System.Linq;
using System.Text.Json;

namespace AuxWorkspace;

/// <summary>
/// Wire contract for the Auxiliary Workspace plugin. Uses the plugin-reserved
/// frame-type range 150-255. SessionRelay forwards these opaquely - it needs
/// zero changes. Both sides must reference AuxWorkspaceCore for the engine
/// types (Host runs it, Viewer only needs the records below, which live here).
/// </summary>
public static class AuxWsMsg
{
  // Viewer -> Host
 public const byte Start = 150; // AuxWsStartRequest
  public const byte Stop = 151;  // (empty)
  public const byte Launch = 152; // AuxWsLaunchRequest
 public const byte Snapshot = 153; // AuxWsSnapshotRequest
 public const byte Select = 154; // AuxWsSelectRequest
  public const byte Input = 155; // AuxWsInputRequest

  // Host -> Viewer
 public const byte Frame = 156; // AuxWsFrameMessage
 public const byte WindowList = 157; // AuxWsWindowInfo[]
  public const byte Log = 158;  // AuxWsLogMessage
}

public sealed record AuxWsStartRequest(string? LaunchCommand);
public sealed record AuxWsLaunchRequest(string CommandLine);
public sealed record AuxWsSnapshotRequest(int Browser, bool Fresh);
public sealed record AuxWsSelectRequest(long Hwnd);

public sealed record AuxWsInputRequest(
 string Kind, // move | down | up | rdown | rup | wheel | key | char
 long Hwnd,
 int X,
 int Y,
 int Delta, // wheel only
 int Vk, // key only
 bool Up, // key only
 string? Text); // char only

public sealed record AuxWsWindowInfo(long Hwnd, string Title, int Width, int Height);
public sealed record AuxWsFrameMessage(long Hwnd, int Width, int Height, byte[] Jpeg);
public sealed record AuxWsLogMessage(string Text);

public static class AuxWsCodec
{
 private static readonly JsonSerializerOptions Options = new()
 {
  IncludeFields = true
 };

 /// <summary>Frame layout on the wire: [1 type byte][UTF-8 JSON payload].</summary>
  public static byte[] Encode(byte type, object payload)
 {
 byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType(), Options);
  byte[] frame = new byte[1 + json.Length];
  frame[0] = type;
  json.CopyTo(frame, 1);
 return frame;
 }

 public static byte[] EncodeEmpty(byte type) => new[] { type };

 public static byte DecodeType(byte[] frame) => frame[0];

 public static byte[] DecodePayload(byte[] frame)
  {
  if (frame.Length <= 1)
  return Array.Empty<byte>();
  return frame.Skip(1).ToArray();
 }

 public static T Decode<T>(byte[] payload) =>
  JsonSerializer.Deserialize<T>(payload, Options)
 ?? throw new InvalidOperationException("failed to decode " + typeof(T).Name);
}