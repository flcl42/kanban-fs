using Google.Protobuf;

namespace Kanban.P2P.Transport;

public enum HopType { Reserve = 0, Connect = 1, Status = 2 }
public enum StopType { Connect = 0, Status = 1 }

public enum RelayStatus
{
    Unused = 0,
    Ok = 100,
    ReservationRefused = 200,
    ResourceLimitExceeded = 201,
    PermissionDenied = 202,
    ConnectionFailed = 203,
    NoReservation = 204,
    MalformedMessage = 400,
    UnexpectedMessage = 401,
}

public sealed record HopMessage(HopType? Type, RelayPeer? Peer = null, Reservation? Reservation = null,
    Limit? Limit = null, RelayStatus? Status = null);

public sealed record StopMessage(StopType? Type, RelayPeer? Peer = null, Limit? Limit = null,
    RelayStatus? Status = null);

public sealed record RelayPeer(byte[] Id, IReadOnlyList<byte[]>? Addrs = null);
public sealed record Reservation(ulong? Expire, IReadOnlyList<byte[]>? Addrs = null, byte[]? Voucher = null);
public sealed record Limit(uint Duration = 0, ulong Data = 0);

/// <summary>Length-delimited protobuf messages defined by the libp2p Circuit Relay v2 specification.</summary>
public static class CircuitRelayWire
{
    public const string HopProtocol = "/libp2p/circuit/relay/0.2.0/hop";
    public const string StopProtocol = "/libp2p/circuit/relay/0.2.0/stop";

    // Matches the Go and Python implementations' control-message cap.
    private const int MaxMessageSize = 64 * 1024;

    public static async Task<HopMessage> ReadHopAsync(Stream stream, CancellationToken token = default)
    {
        using var input = new CodedInputStream(await DelimitedMessage.ReadAsync(stream, MaxMessageSize, token)
            .ConfigureAwait(false));
        HopType? type = null;
        RelayPeer? peer = null;
        Reservation? reservation = null;
        Limit? limit = null;
        RelayStatus? status = null;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 8: type = (HopType)input.ReadEnum(); break;
                case 18: peer = ReadPeer(input.ReadBytes()); break;
                case 26: reservation = ReadReservation(input.ReadBytes()); break;
                case 34: limit = ReadLimit(input.ReadBytes()); break;
                case 40: status = (RelayStatus)input.ReadEnum(); break;
                default: input.SkipLastField(); break;
            }
        }
        return new HopMessage(type, peer, reservation, limit, status);
    }

    public static async Task<StopMessage> ReadStopAsync(Stream stream, CancellationToken token = default)
    {
        using var input = new CodedInputStream(await DelimitedMessage.ReadAsync(stream, MaxMessageSize, token)
            .ConfigureAwait(false));
        StopType? type = null;
        RelayPeer? peer = null;
        Limit? limit = null;
        RelayStatus? status = null;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 8: type = (StopType)input.ReadEnum(); break;
                case 18: peer = ReadPeer(input.ReadBytes()); break;
                case 26: limit = ReadLimit(input.ReadBytes()); break;
                case 32: status = (RelayStatus)input.ReadEnum(); break;
                default: input.SkipLastField(); break;
            }
        }
        return new StopMessage(type, peer, limit, status);
    }

    public static Task WriteAsync(Stream stream, HopMessage message, CancellationToken token = default) =>
        WriteFrameAsync(stream, Serialize(output =>
        {
            if (message.Type is { } type) WriteEnum(output, 1, (int)type);
            if (message.Peer is { } peer) WriteBytes(output, 2, Serialize(o => WritePeer(o, peer)));
            if (message.Reservation is { } reservation)
                WriteBytes(output, 3, Serialize(o => WriteReservation(o, reservation)));
            if (message.Limit is { } limit) WriteBytes(output, 4, Serialize(o => WriteLimit(o, limit)));
            if (message.Status is { } status) WriteEnum(output, 5, (int)status);
        }), token);

    public static Task WriteAsync(Stream stream, StopMessage message, CancellationToken token = default) =>
        WriteFrameAsync(stream, Serialize(output =>
        {
            if (message.Type is { } type) WriteEnum(output, 1, (int)type);
            if (message.Peer is { } peer) WriteBytes(output, 2, Serialize(o => WritePeer(o, peer)));
            if (message.Limit is { } limit) WriteBytes(output, 3, Serialize(o => WriteLimit(o, limit)));
            if (message.Status is { } status) WriteEnum(output, 4, (int)status);
        }), token);

    private static RelayPeer ReadPeer(ByteString data)
    {
        using var input = data.CreateCodedInput();
        byte[] id = [];
        List<byte[]> addrs = [];
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 10: id = input.ReadBytes().ToByteArray(); break;
                case 18: addrs.Add(input.ReadBytes().ToByteArray()); break;
                default: input.SkipLastField(); break;
            }
        }
        return new RelayPeer(id, addrs);
    }

    private static Reservation ReadReservation(ByteString data)
    {
        using var input = data.CreateCodedInput();
        ulong? expiry = null;
        List<byte[]> addrs = [];
        byte[]? voucher = null;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 8: expiry = input.ReadUInt64(); break;
                case 18: addrs.Add(input.ReadBytes().ToByteArray()); break;
                case 26: voucher = input.ReadBytes().ToByteArray(); break;
                default: input.SkipLastField(); break;
            }
        }
        return new Reservation(expiry, addrs, voucher);
    }

    private static Limit ReadLimit(ByteString data)
    {
        using var input = data.CreateCodedInput();
        uint duration = 0;
        ulong bytes = 0;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 8: duration = input.ReadUInt32(); break;
                case 16: bytes = input.ReadUInt64(); break;
                default: input.SkipLastField(); break;
            }
        }
        return new Limit(duration, bytes);
    }

    private static void WritePeer(CodedOutputStream output, RelayPeer peer)
    {
        WriteBytes(output, 1, ByteString.CopyFrom(peer.Id));
        foreach (byte[] address in peer.Addrs ?? []) WriteBytes(output, 2, ByteString.CopyFrom(address));
    }

    private static void WriteReservation(CodedOutputStream output, Reservation reservation)
    {
        if (reservation.Expire is { } expiry) WriteUInt64(output, 1, expiry);
        foreach (byte[] address in reservation.Addrs ?? []) WriteBytes(output, 2, ByteString.CopyFrom(address));
        if (reservation.Voucher is { } voucher) WriteBytes(output, 3, ByteString.CopyFrom(voucher));
    }

    private static void WriteLimit(CodedOutputStream output, Limit limit)
    {
        if (limit.Duration != 0) WriteUInt64(output, 1, limit.Duration);
        if (limit.Data != 0) WriteUInt64(output, 2, limit.Data);
    }

    private static void WriteBytes(CodedOutputStream output, int field, ByteString value)
    {
        output.WriteTag(field, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(value);
    }

    private static void WriteUInt64(CodedOutputStream output, int field, ulong value)
    {
        output.WriteTag(field, WireFormat.WireType.Varint);
        output.WriteUInt64(value);
    }

    private static void WriteEnum(CodedOutputStream output, int field, int value)
    {
        output.WriteTag(field, WireFormat.WireType.Varint);
        output.WriteEnum(value);
    }

    private static ByteString Serialize(Action<CodedOutputStream> write)
    {
        using var buffer = new MemoryStream();
        using var output = new CodedOutputStream(buffer, leaveOpen: true);
        write(output);
        output.Flush();
        return ByteString.CopyFrom(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static Task WriteFrameAsync(Stream stream, ByteString body, CancellationToken token) =>
        DelimitedMessage.WriteAsync(stream, body.Memory, MaxMessageSize, token);
}
