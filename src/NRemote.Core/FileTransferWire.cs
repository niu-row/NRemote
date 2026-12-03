using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using NRemote.Protocol;

namespace NRemote.Core;

public sealed record FileTransferRequest(string PeerName, string PeerAddress, bool Receiving, FileManifest? File);
public enum FileTransferPhase { Waiting, Transferring, Completed, Declined, Cancelled, Failed }
public sealed record FileTransferProgress(string FileName, bool Receiving, long Bytes, long Total, FileTransferPhase Phase)
{
    public bool Active => Phase is FileTransferPhase.Waiting or FileTransferPhase.Transferring;
}
public sealed record FileTransferResult(bool Accepted, string FileName = "", long Bytes = 0, string Reason = "");
public interface IFileTransferInteraction
{
    Task<string?> ChoosePathAsync(FileTransferRequest request, CancellationToken ct);
    void Report(FileTransferProgress progress);
}

public static class FileTransferProtocol
{
    public const long MaxBytes = 64L * 1024 * 1024 * 1024;
    internal const int TokenBytes = 32;
    internal const int ChunkBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static void Validate(FileManifest manifest)
    {
        var name = manifest.Name;
        if (name.Length is 0 or > 255 || name is "." or ".." ||
            name.EndsWith(' ') || name.EndsWith('.') || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            name.Any(c => char.IsControl(c) || c is '\u202a' or '\u202b' or '\u202c' or '\u202d' or '\u202e' or '\u2066' or '\u2067' or '\u2068' or '\u2069') ||
            manifest.Size > (ulong)MaxBytes)
            throw new InvalidDataException("Invalid file name or size.");
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                stem[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3')
            throw new InvalidDataException("Reserved file name.");
        try
        {
            if (Utf8.GetByteCount(name) > 255) throw new InvalidDataException("File name is too long.");
        }
        catch (EncoderFallbackException) { throw new InvalidDataException("Invalid Unicode file name."); }
    }

    internal static void Validate(FileOpen open)
    {
        if (open.Token.Length != TokenBytes || open.Direction is not (FileDirection.FileUpload or FileDirection.FileDownload))
            throw new InvalidDataException("Invalid file channel request.");
    }

    internal static void ValidateOffer(FileOffer offer)
    {
        if (offer.Accepted)
        {
            if (offer.Manifest is null || offer.Reason.Length != 0) throw new InvalidDataException("Invalid file offer.");
            Validate(offer.Manifest);
        }
        else if (offer.Manifest is not null || offer.Reason.Length > 160 || offer.Reason.Any(char.IsControl))
            throw new InvalidDataException("Invalid file refusal.");
    }

    public static string SizeLabel(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / (1024.0 * 1024 * 1024):0.##} GiB"
        : bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.##} MiB"
        : bytes >= 1024 ? $"{bytes / 1024.0:0.##} KiB" : $"{bytes} B";
}

internal static class FileTransferWire
{
    internal static bool ExpectedFailure(Exception ex) => ex is IOException or InvalidDataException or
        InvalidOperationException or UnauthorizedAccessException or ArgumentException or AuthenticationException or
        SocketException or OperationCanceledException or TimeoutException or CryptographicException or
        Google.Protobuf.InvalidProtocolBufferException or System.Runtime.InteropServices.COMException;

    internal static void Report(Action<FileTransferProgress>? report, FileTransferProgress state)
    {
        try { report?.Invoke(state); }
        catch (Exception ex) when (ExpectedFailure(ex)) { }
    }

    internal static void CheckAuthorization(Func<bool> authorized, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!authorized()) throw new AuthenticationException("File transfer authorization ended.");
    }

    internal static async Task<string?> ChooseAsync(TcpClient tcp, Func<CancellationToken, Task<string?>> choose, CancellationToken ct)
    {
        using var dialog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dialog.CancelAfter(TimeSpan.FromSeconds(90));
        // The peer must wait for our decision while the local picker is open.
        // Detect TCP EOF without consuming or concurrently reading TLS records.
        async Task ObserveAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                while (await timer.WaitForNextTickAsync(dialog.Token).ConfigureAwait(false))
                {
                    if (tcp.Client.Poll(0, SelectMode.SelectRead) && tcp.Client.Available == 0)
                    { await dialog.CancelAsync().ConfigureAwait(false); return; }
                }
            }
            catch (OperationCanceledException) when (dialog.IsCancellationRequested) { }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            { await dialog.CancelAsync().ConfigureAwait(false); }
        }
        var observer = ObserveAsync();
        try { return await choose(dialog.Token).WaitAsync(dialog.Token).ConfigureAwait(false); }
        finally
        {
            await dialog.CancelAsync().ConfigureAwait(false);
            await observer.ConfigureAwait(false);
        }
    }

    internal static FileStream OpenSource(string path, out FileManifest manifest)
    {
        if (!Path.IsPathFullyQualified(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidOperationException("Choose a regular local file.");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileTransferProtocol.ChunkBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (!stream.CanSeek || stream.Length < 0 || stream.Length > FileTransferProtocol.MaxBytes)
                throw new InvalidDataException("File is not seekable or exceeds 64 GiB.");
            manifest = new FileManifest { Name = Path.GetFileName(path), Size = checked((ulong)stream.Length) };
            FileTransferProtocol.Validate(manifest);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static async Task<Envelope> ReadAsync(Stream stream, CancellationToken ct, int seconds = 110)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        return await FrameCodec.ReadAsync(stream, deadline.Token).ConfigureAwait(false);
    }

    internal static async Task WriteAsync(Stream stream, Envelope envelope, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await FrameCodec.WriteAsync(stream, envelope, deadline.Token).ConfigureAwait(false);
    }

    internal static async Task WriteDecisionAsync(Stream stream, bool accepted, CancellationToken ct) =>
        await WriteAsync(stream, new Envelope { Decision = new Decision { Accepted = accepted } }, ct).ConfigureAwait(false);

    internal static async Task<bool> ReadDecisionAsync(Stream stream, CancellationToken ct, int seconds = 110)
    {
        var response = await ReadAsync(stream, ct, seconds).ConfigureAwait(false);
        if (response.PayloadCase != Envelope.PayloadOneofCase.Decision ||
            response.Decision.Reason.Length > 160 || response.Decision.Reason.Any(char.IsControl))
            throw new InvalidDataException("Expected file transfer decision.");
        return response.Decision.Accepted;
    }

    internal static async Task<FileOffer> ReadOfferAsync(Stream stream, CancellationToken ct)
    {
        var message = await ReadAsync(stream, ct).ConfigureAwait(false);
        if (message.PayloadCase != Envelope.PayloadOneofCase.FileOffer) throw new InvalidDataException("Expected file offer.");
        FileTransferProtocol.ValidateOffer(message.FileOffer);
        return message.FileOffer;
    }

    internal static async Task SendAsync(SslStream stream, FileStream source, FileManifest manifest,
        Func<bool> authorized, Action<FileTransferProgress>? report, CancellationToken ct)
    {
        var size = checked((long)manifest.Size);
        long sent = 0;
        var last = Stopwatch.GetTimestamp();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(FileTransferProtocol.ChunkBytes);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Report(report, new(manifest.Name, false, 0, size, FileTransferPhase.Transferring));
            while (sent < size)
            {
                CheckAuthorization(authorized, ct);
                idle.CancelAfter(TimeSpan.FromSeconds(20));
                int length = (int)Math.Min(FileTransferProtocol.ChunkBytes, size - sent);
                await source.ReadExactlyAsync(buffer.AsMemory(0, length), idle.Token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, length);
                await stream.WriteAsync(buffer.AsMemory(0, length), idle.Token).ConfigureAwait(false);
                sent += length;
                if (Stopwatch.GetElapsedTime(last) >= TimeSpan.FromMilliseconds(250))
                {
                    Report(report, new(manifest.Name, false, sent, size, FileTransferPhase.Transferring));
                    last = Stopwatch.GetTimestamp();
                }
            }
            CheckAuthorization(authorized, ct);
            if (source.Length != size) throw new IOException("Source file length changed during transmission.");
            await WriteAsync(stream, new Envelope { FileDigest = new FileDigest { Sha256 = ByteString.CopyFrom(hash.GetHashAndReset()) } }, ct).ConfigureAwait(false);
            // A lost final ACK does not prove the receiver failed to save.
            // Never automatically retry a possibly committed file.
            if (!await ReadDecisionAsync(stream, ct, 120).ConfigureAwait(false))
                throw new IOException("Receiver did not confirm file integrity and save.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal static async Task ReceiveAsync(SslStream stream, string destination, FileManifest manifest,
        Func<bool> authorized, Action<FileTransferProgress>? report, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(destination)) throw new InvalidOperationException("Choose an absolute destination.");
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("Destination already exists. Choose a new file name.");
        var directory = Path.GetDirectoryName(destination) ?? throw new IOException("Missing destination directory.");
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Destination directory is unavailable.");
        var staging = Path.Combine(directory, ".nremote-" + Guid.NewGuid().ToString("N") + ".part");
        bool created = false, committed = false;
        var size = checked((long)manifest.Size);
        long received = 0;
        var last = Stopwatch.GetTimestamp();
        var buffer = ArrayPool<byte>.Shared.Rent(FileTransferProtocol.ChunkBytes);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            CheckAuthorization(authorized, ct);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = FileTransferProtocol.ChunkBytes
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var output = new FileStream(staging, options))
            {
                created = true;
                CheckAuthorization(authorized, ct);
                await WriteDecisionAsync(stream, true, ct).ConfigureAwait(false);
                Report(report, new(manifest.Name, true, 0, size, FileTransferPhase.Transferring));
                while (received < size)
                {
                    CheckAuthorization(authorized, ct);
                    idle.CancelAfter(TimeSpan.FromSeconds(20));
                    var length = (int)Math.Min(FileTransferProtocol.ChunkBytes, size - received);
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, length), idle.Token).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, length);
                    await output.WriteAsync(buffer.AsMemory(0, length), idle.Token).ConfigureAwait(false);
                    received += length;
                    if (Stopwatch.GetElapsedTime(last) >= TimeSpan.FromMilliseconds(250))
                    {
                        Report(report, new(manifest.Name, true, received, size, FileTransferPhase.Transferring));
                        last = Stopwatch.GetTimestamp();
                    }
                }
                var digest = await ReadAsync(stream, ct, 20).ConfigureAwait(false);
                if (digest.PayloadCase != Envelope.PayloadOneofCase.FileDigest ||
                    digest.FileDigest.Sha256.Length != 32 ||
                    !CryptographicOperations.FixedTimeEquals(digest.FileDigest.Sha256.Span, hash.GetHashAndReset()))
                    throw new InvalidDataException("File integrity check failed.");
                CheckAuthorization(authorized, ct);
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            CheckAuthorization(authorized, ct);
            File.Move(staging, destination, overwrite: false);
            committed = true;
            // Once committed the receiver has a verified file, even if the
            // sender loses its confirmation. The committed file is retained.
            try { await WriteDecisionAsync(stream, true, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ExpectedFailure(ex)) { }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            if (created && !committed) File.Delete(staging);
        }
    }
}
