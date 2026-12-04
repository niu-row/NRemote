using System.Buffers;
using System.Buffers.Binary;
using Google.Protobuf;

namespace NRemote.Protocol;

public static class FrameCodec
{
    public const int MaxLength = 256 * 1024;

    public static async ValueTask WriteAsync(Stream stream, Envelope message, CancellationToken ct)
    {
        if (message.PayloadCase == Envelope.PayloadOneofCase.None)
            throw new InvalidDataException("Empty envelope.");
        var length = message.CalculateSize();
        if (length is <= 0 or > MaxLength)
            throw new InvalidDataException("Invalid message length.");
        int size = length + 4;
        bool pooled = size >= 4096;
        var buffer = pooled ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer, length);
            message.WriteTo(buffer.AsSpan(4, length));
            await stream.WriteAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (pooled) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public static async ValueTask<Envelope> ReadAsync(Stream stream, CancellationToken ct, int maxLength = MaxLength)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > MaxLength || length > maxLength)
            throw new InvalidDataException("Invalid message length.");
        bool pooled = length >= 4096;
        var bytes = pooled ? ArrayPool<byte>.Shared.Rent(length) : new byte[length];
        try
        {
            await stream.ReadExactlyAsync(bytes.AsMemory(0, length), ct).ConfigureAwait(false);
            var result = Envelope.Parser.ParseFrom(bytes, 0, length);
            if (result.PayloadCase == Envelope.PayloadOneofCase.None)
                throw new InvalidDataException("Empty envelope.");
            return result;
        }
        finally
        {
            if (pooled) ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }
}
