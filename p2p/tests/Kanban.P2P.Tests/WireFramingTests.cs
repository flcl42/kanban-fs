using Kanban.P2P.Transport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kanban.P2P.Tests;

[TestClass]
public sealed class WireFramingTests
{
    [TestMethod]
    public async Task RpcFramesEnforceEightMiBBoundary()
    {
        byte[] body = new byte[8 * 1024 * 1024];
        body[0] = 0x10;
        body[^1] = 0x20;
        using MemoryStream stream = new();
        await RpcWire.WriteAsync(stream, body);
        Assert.AreEqual(body.Length + 4L, stream.Length);
        CollectionAssert.AreEqual(new byte[] { 0x80, 0x80, 0x80, 0x04 }, stream.GetBuffer()[..4]);
        stream.Position = 0;
        byte[] decoded = await RpcWire.ReadAsync(stream);
        Assert.IsTrue(body.AsSpan().SequenceEqual(decoded));

        stream.SetLength(0);
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => RpcWire.WriteAsync(stream, new byte[body.Length + 1]));
        Assert.AreEqual(0L, stream.Length);

        using MemoryStream oversized = new(new byte[] { 0x81, 0x80, 0x80, 0x04 });
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => RpcWire.ReadAsync(oversized));
    }

    [TestMethod]
    public async Task RelayStopStatusUsesSpecProtobufFieldNumbers()
    {
        byte[] frame = [0x04, 0x08, 0x01, 0x20, 0x64];
        StopMessage status = new(StopType.Status, Status: RelayStatus.Ok);

        using MemoryStream input = new(frame);
        Assert.AreEqual(status, await CircuitRelayWire.ReadStopAsync(input));

        using MemoryStream output = new();
        await CircuitRelayWire.WriteAsync(output, status);
        CollectionAssert.AreEqual(frame, output.ToArray());
    }
}
