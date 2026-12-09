using Google.Protobuf;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;

namespace Kanban.P2P.Relay;

internal static class ReservationVoucher
{
    private static readonly ByteString Domain = ByteString.CopyFromUtf8("libp2p-relay-rsvp");
    private static readonly ByteString PayloadType = ByteString.CopyFrom([0x03, 0x02]);

    public static byte[] Create(Identity relay, PeerId reservingPeer, ulong expires)
    {
        // The voucher payload is canonical protobuf with fields in tag order.
        ByteString payload = Encode(output =>
        {
            output.WriteTag(1, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(relay.PeerId.Bytes));
            output.WriteTag(2, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(reservingPeer.Bytes));
            output.WriteTag(3, WireFormat.WireType.Varint);
            output.WriteUInt64(expires);
        });

        // The signed envelope joins three unsigned-varint-prefixed byte strings.
        ByteString signingData = Encode(output =>
        {
            output.WriteBytes(Domain);
            output.WriteBytes(PayloadType);
            output.WriteBytes(payload);
        });

        var envelope = new SignedEnvelope
        {
            PublicKey = relay.PublicKey.ToByteString(),
            PayloadType = PayloadType,
            Payload = payload,
            Signature = ByteString.CopyFrom(relay.Sign(signingData.ToByteArray())),
        };
        return envelope.ToByteArray();
    }

    private static ByteString Encode(Action<CodedOutputStream> write)
    {
        using var buffer = new MemoryStream();
        using var output = new CodedOutputStream(buffer, leaveOpen: true);
        write(output);
        output.Flush();
        return ByteString.CopyFrom(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }
}
