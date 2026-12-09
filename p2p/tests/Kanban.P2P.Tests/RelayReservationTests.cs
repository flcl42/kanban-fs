using Google.Protobuf;
using Kanban.P2P.Relay;
using Kanban.P2P.Transport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;

namespace Kanban.P2P.Tests;

[TestClass]
public sealed class RelayReservationTests
{
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReservationVoucherBindsRelayPeerAndExpiry(bool limited)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        DirectoryInfo state = Directory.CreateTempSubdirectory("kanban-relay-tests-");
        RelayOptions options = new()
        {
            Listen = ["/ip4/127.0.0.1/tcp/0"],
            KeyFile = Path.Combine(state.FullName, "relay.key"),
            MaxReservations = 1,
            ReservationTtlSeconds = 120,
            LimitDurationSeconds = limited ? 90u : 0u,
            LimitDataBytes = limited ? 1_000_000UL : 0UL,
        };
        try
        {
            await using RelayServer relay = await RelayServer.StartAsync(options, timeout.Token);
            string relayAddress = relay.Addresses.Single();
            Identity reservedPeer = new();
            await using P2pHost reservedHost = new(reservedPeer, []);
            P2pConnection reservedConnection = await reservedHost.DialAsync(relayAddress, timeout.Token);
            ulong earliestExpiry = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + options.ReservationTtlSeconds;
            HopMessage accepted = await ReserveAsync(reservedConnection, timeout.Token);
            ulong latestExpiry = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + options.ReservationTtlSeconds;

            Assert.AreEqual(HopType.Status, accepted.Type);
            Assert.AreEqual(RelayStatus.Ok, accepted.Status);
            Assert.AreEqual(limited ? new Limit(90, 1_000_000) : null, accepted.Limit);
            Assert.IsNotNull(accepted.Reservation);
            Assert.IsNotNull(accepted.Reservation.Expire);
            Assert.IsTrue(accepted.Reservation.Expire >= earliestExpiry && accepted.Reservation.Expire <= latestExpiry);
            VerifyVoucher(accepted.Reservation, reservedConnection.RemotePeerId, reservedPeer.PeerId);

            await using P2pHost refusedHost = new(new Identity(), []);
            P2pConnection refusedConnection = await refusedHost.DialAsync(relayAddress, timeout.Token);
            HopMessage refused = await ReserveAsync(refusedConnection, timeout.Token);
            Assert.AreEqual(HopType.Status, refused.Type);
            Assert.AreEqual(RelayStatus.ReservationRefused, refused.Status);
            Assert.IsNull(refused.Reservation);

            HopMessage refreshed = await ReserveAsync(reservedConnection, timeout.Token);
            Assert.AreEqual(RelayStatus.Ok, refreshed.Status);
        }
        finally
        {
            File.Delete(options.KeyFile);
            state.Delete();
        }
    }

    private static async Task<HopMessage> ReserveAsync(P2pConnection relay, CancellationToken token)
    {
        await using P2pStream hop = await relay.OpenStreamAsync(new P2pProtocol(CircuitRelayWire.HopProtocol), token);
        await CircuitRelayWire.WriteAsync(hop, new HopMessage(HopType.Reserve), token);
        return await CircuitRelayWire.ReadHopAsync(hop, token);
    }

    private static void VerifyVoucher(Reservation reservation, PeerId relayPeer, PeerId reservingPeer)
    {
        Assert.IsNotNull(reservation.Voucher);
        SignedEnvelope envelope = SignedEnvelope.Parser.ParseFrom(reservation.Voucher);
        Identity signer = new(PublicKey.Parser.ParseFrom(envelope.PublicKey));
        Assert.AreEqual(relayPeer, signer.PeerId);
        CollectionAssert.AreEqual(new byte[] { 0x03, 0x02 }, envelope.PayloadType.ToByteArray());

        using var payload = envelope.Payload.CreateCodedInput();
        Assert.AreEqual(10u, payload.ReadTag());
        CollectionAssert.AreEqual(relayPeer.Bytes, payload.ReadBytes().ToByteArray());
        Assert.AreEqual(18u, payload.ReadTag());
        CollectionAssert.AreEqual(reservingPeer.Bytes, payload.ReadBytes().ToByteArray());
        Assert.AreEqual(24u, payload.ReadTag());
        Assert.AreEqual(reservation.Expire, payload.ReadUInt64());
        Assert.AreEqual(0u, payload.ReadTag());

        using MemoryStream signingData = new();
        using (var output = new CodedOutputStream(signingData, leaveOpen: true))
        {
            output.WriteString("libp2p-relay-rsvp");
            output.WriteBytes(envelope.PayloadType);
            output.WriteBytes(envelope.Payload);
        }
        Assert.IsTrue(signer.VerifySignature(signingData.ToArray(), envelope.Signature.ToByteArray()));
    }
}
