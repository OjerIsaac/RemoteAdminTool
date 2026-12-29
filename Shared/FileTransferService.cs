using System.Security.Cryptography;
using System.Text.Json;

namespace RemoteAdminTool.Shared;

/// <summary>
/// Chunked file transfer over an existing multiplexed message stream.
/// Sends files in 64KB chunks with progress reporting and SHA-256 checksum verification.
/// Uses push-based <see cref="IncomingFileTransfer"/> receivers so the single WebSocket
/// receive loop on Host/Viewer never competes with a second ReadFrameAsync loop.
/// </summary>
public sealed class FileTransferService
{
    private const int ChunkSize = 64 * 1024; // 64KB chunks

    /// <summary>
    /// Send a file over the stream in 64KB chunks.
    /// Pass an explicit <paramref name="transferId"/> and <paramref name="sendRequest"/> = false
    /// when responding to an already-initiated download request.
    /// </summary>
    public async Task SendFileAsync(
        Stream networkStream,
        string filePath,
        string? destinationPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        string? transferId = null,
        bool sendRequest = true)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException("File not found", filePath);

        var id = string.IsNullOrWhiteSpace(transferId)
            ? Guid.NewGuid().ToString("N")[..8]
            : transferId;
        var totalChunks = Math.Max(1, (int)Math.Ceiling((double)fileInfo.Length / ChunkSize));

        if (sendRequest)
        {
            var request = new FileTransferRequestMessage(
                id, fileInfo.Name, fileInfo.Length, destinationPath);
            await MessageFraming.WriteFrameAsync(networkStream, MessageType.FileTransferRequest,
                JsonSerializer.SerializeToUtf8Bytes(request), ct);
        }

        using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha256 = SHA256.Create();
        var buffer = new byte[ChunkSize];
        int chunkIndex = 0;

        int bytesRead;
        while ((bytesRead = await fileStream.ReadAsync(buffer.AsMemory(0, ChunkSize), ct)) > 0)
        {
            sha256.TransformBlock(buffer, 0, bytesRead, null, 0);

            var chunkData = bytesRead == ChunkSize ? buffer : buffer[..bytesRead];
            var chunk = new FileTransferDataMessage(id, chunkIndex, totalChunks, chunkData);
            await MessageFraming.WriteFrameAsync(networkStream, MessageType.FileTransferData,
                JsonSerializer.SerializeToUtf8Bytes(chunk), ct);

            chunkIndex++;
            progress?.Report((double)chunkIndex / totalChunks);
        }

        if (fileInfo.Length == 0)
            progress?.Report(1.0);

        sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        var checksum = Convert.ToHexString(sha256.Hash!);

        var complete = new FileTransferCompleteMessage(id, checksum);
        await MessageFraming.WriteFrameAsync(networkStream, MessageType.FileTransferComplete,
            JsonSerializer.SerializeToUtf8Bytes(complete), ct);
    }

    public static string SanitizeFileName(string fileName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = string.Concat(fileName.Select(c => invalid.Contains(c) ? '_' : c));
        return string.IsNullOrWhiteSpace(cleaned) ? "downloaded_file" : cleaned;
    }
}

/// <summary>
/// Push-based receiver for one incoming chunked file transfer.
/// Fed directly from the single WebSocket receive loop (no competing ReadFrameAsync calls).
/// </summary>
public sealed class IncomingFileTransfer : IDisposable
{
    private readonly object _sync = new();
    private readonly FileStream _fileStream;
    private readonly SHA256 _sha256;
    private readonly IProgress<double>? _progress;
    private readonly TaskCompletionSource<string> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _finished;
    private bool _disposed;

    public string TransferId { get; }
    public string SavePath { get; }
    public Task<string> CompletionTask => _tcs.Task;

    public IncomingFileTransfer(string transferId, string fileName, string saveDirectory, IProgress<double>? progress = null)
    {
        TransferId = transferId;
        _progress = progress;

        Directory.CreateDirectory(saveDirectory);
        var savePath = Path.Combine(saveDirectory, FileTransferService.SanitizeFileName(fileName));

        // Avoid overwriting existing files
        var baseName = Path.GetFileNameWithoutExtension(savePath);
        var extension = Path.GetExtension(savePath);
        int counter = 1;
        while (File.Exists(savePath))
        {
            savePath = Path.Combine(saveDirectory, $"{baseName} ({counter}){extension}");
            counter++;
        }

        SavePath = savePath;
        _fileStream = File.Create(savePath);
        _sha256 = SHA256.Create();
    }

    public void OnChunk(FileTransferDataMessage chunk)
    {
        lock (_sync)
        {
            if (_finished || _disposed) return;
            try
            {
                if (chunk.Data is { Length: > 0 })
                {
                    _sha256.TransformBlock(chunk.Data, 0, chunk.Data.Length, null, 0);
                    _fileStream.Write(chunk.Data, 0, chunk.Data.Length);
                }

                if (chunk.TotalChunks > 0)
                    _progress?.Report(Math.Min(1.0, (double)(chunk.ChunkIndex + 1) / chunk.TotalChunks));
            }
            catch (Exception ex)
            {
                FailAndCleanupLocked(ex);
            }
        }
    }

    public void OnComplete(FileTransferCompleteMessage complete)
    {
        lock (_sync)
        {
            if (_finished || _disposed) return;
            try
            {
                _fileStream.Flush();
                _fileStream.Dispose();

                _sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var localChecksum = Convert.ToHexString(_sha256.Hash!);
                _sha256.Dispose();

                _finished = true;
                _disposed = true;

                if (!string.IsNullOrEmpty(complete.Checksum) &&
                    !string.Equals(localChecksum, complete.Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(SavePath); } catch { }
                    _tcs.TrySetException(new IOException($"Checksum mismatch (expected {complete.Checksum}, got {localChecksum})."));
                    return;
                }

                _progress?.Report(1.0);
                _tcs.TrySetResult(SavePath);
            }
            catch (Exception ex)
            {
                FailAndCleanupLocked(ex);
            }
        }
    }

    public void OnCancel(string? reason)
    {
        lock (_sync)
        {
            if (_finished || _disposed) return;
            FailAndCleanupLocked(new IOException(string.IsNullOrWhiteSpace(reason)
                ? "File transfer cancelled by remote side."
                : reason));
        }
    }

    private void FailAndCleanupLocked(Exception ex)
    {
        _finished = true;
        if (!_disposed)
        {
            _disposed = true;
            try { _fileStream.Dispose(); } catch { }
            try { _sha256.Dispose(); } catch { }
            try { if (File.Exists(SavePath)) File.Delete(SavePath); } catch { }
        }
        _tcs.TrySetException(ex);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (!_finished)
                FailAndCleanupLocked(new OperationCanceledException("File transfer aborted."));
        }
    }
}
