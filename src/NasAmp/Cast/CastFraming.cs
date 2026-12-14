using Google.Protobuf;
using NasAmp.Cast.Protocol;

namespace NasAmp.Cast;

public static class CastFraming
{
    public const int HeaderSize = 4;
    public const int MaxMessageSize = 4 * 1024 * 1024;

    public static byte[] Frame(CastMessage message)
    {
        var payload = message.ToByteArray();
        if (payload.Length > MaxMessageSize)
            throw new InvalidDataException("Cast message is too large.");

        var frame = new byte[HeaderSize + payload.Length];
        frame[0] = (byte)(payload.Length >> 24);
        frame[1] = (byte)(payload.Length >> 16);
        frame[2] = (byte)(payload.Length >> 8);
        frame[3] = (byte)payload.Length;
        payload.CopyTo(frame, HeaderSize);
        return frame;
    }

    public static int ReadLength(ReadOnlySpan<byte> header)
    {
        if (header.Length != HeaderSize)
            throw new ArgumentException("A Cast frame header is four bytes.", nameof(header));
        var length = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
        if (length <= 0 || length > MaxMessageSize)
            throw new InvalidDataException($"Invalid Cast frame length {length}.");
        return length;
    }

    public static async Task<CastMessage> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderSize];
        await ReadExactlyAsync(stream, header, cancellationToken);
        var payload = new byte[ReadLength(header)];
        await ReadExactlyAsync(stream, payload, cancellationToken);
        return Parse(payload);
    }

    public static CastMessage Parse(ReadOnlySpan<byte> payload) =>
        CastMessage.Parser.ParseFrom(payload.ToArray());

    private static async Task ReadExactlyAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        while (!buffer.IsEmpty)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                throw new EndOfStreamException("Cast frame ended before the payload was complete.");
            buffer = buffer[read..];
        }
    }
}
