namespace Kanban.P2P.Transport;

/// <summary>Length-delimited UTF-8 JSON messages used by the board protocol.</summary>
public static class RpcWire
{
    public const string Protocol = "/ai-kanban/rpc/1.0.0";
    public const int MaxMessageSize = 8 * 1024 * 1024;

    public static Task<byte[]> ReadAsync(Stream stream, CancellationToken token = default) =>
        DelimitedMessage.ReadAsync(stream, MaxMessageSize, token);

    public static Task WriteAsync(Stream stream, ReadOnlyMemory<byte> message, CancellationToken token = default) =>
        DelimitedMessage.WriteAsync(stream, message, MaxMessageSize, token);
}

internal static class DelimitedMessage
{
    internal static async Task<byte[]> ReadAsync(Stream stream, int maximum, CancellationToken token)
    {
        byte[] prefix = new byte[1];
        uint length = 0;
        for (int shift = 0; shift <= 28; shift += 7)
        {
            await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
            byte next = prefix[0];
            if (shift == 28 && next > 7)
                break;

            length |= (uint)(next & 0x7f) << shift;
            if (length > maximum)
                throw new InvalidDataException($"Message length exceeds {maximum} bytes.");
            if ((next & 0x80) == 0)
            {
                if (shift > 0 && next == 0)
                    throw new InvalidDataException("Invalid message length prefix.");
                byte[] message = new byte[length];
                await stream.ReadExactlyAsync(message, token).ConfigureAwait(false);
                return message;
            }
        }

        throw new InvalidDataException("Invalid message length prefix.");
    }

    internal static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> message, int maximum, CancellationToken token)
    {
        if (message.Length > maximum)
            throw new InvalidDataException($"Message length exceeds {maximum} bytes.");

        byte[] prefix = new byte[5];
        int length = message.Length;
        int index = 0;
        while (length >= 128)
        {
            prefix[index++] = (byte)((length & 0x7f) | 0x80);
            length >>= 7;
        }
        prefix[index++] = (byte)length;

        await stream.WriteAsync(prefix.AsMemory(0, index), token).ConfigureAwait(false);
        await stream.WriteAsync(message, token).ConfigureAwait(false);
    }
}
