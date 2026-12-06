using System.Buffers.Binary;

namespace LuoDian.Protocol;

public static class BridgeFrames
{
    public const string PipeName = "LuoDian.Downloads.v1";
    public const int MaxMessageBytes = 16 * 1024;

    public static async ValueTask<byte[]?> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[sizeof(int)];
        int received = await stream.ReadAtLeastAsync(header, header.Length, false, cancellationToken);
        if (received == 0)
        {
            return null;
        }

        if (received != header.Length)
        {
            throw new EndOfStreamException("Incomplete message header.");
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        CheckLength(length);
        var message = new byte[length];
        await stream.ReadExactlyAsync(message, cancellationToken);
        return message;
    }

    public static async ValueTask WriteAsync(
        Stream stream,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        CheckLength(payload.Length);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static void CheckLength(int length)
    {
        if (length < 1 || length > MaxMessageBytes)
        {
            throw new InvalidDataException("Message size is out of range.");
        }
    }
}
