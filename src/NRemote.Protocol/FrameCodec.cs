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
        var buffer = new byte[length + 4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, length);
        message.WriteTo(buffer.AsSpan(4));
        await stream.WriteAsync(buffer, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async ValueTask<Envelope> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxLength)
            throw new InvalidDataException("Invalid message length.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        var result = Envelope.Parser.ParseFrom(bytes);
        if (result.PayloadCase == Envelope.PayloadOneofCase.None)
            throw new InvalidDataException("Empty envelope.");
        return result;
    }
}
