using System.Net.Quic;
using System.Security.Cryptography;
using Kanban.P2P.Cli;
using Kanban.P2P.Client;
using Kanban.P2P.Relay;
using Kanban.P2P.Transport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nethermind.Libp2p.Core;

namespace Kanban.P2P.Tests;

[TestClass]
public sealed class EndToEndTests
{
    private const int WindowsFileNotFound = unchecked((int)0x80070002);

    [TestMethod]
    public Task TcpCircuitSupportsBoardOperationsAndReconnects() =>
        ExerciseCircuitAsync(useQuic: false);

    [TestMethod]
    public async Task QuicCircuitSupportsBoardOperationsAndReconnects()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("System.Net.Quic is unavailable on this host.");
        }

        try
        {
            await ExerciseCircuitAsync(useQuic: true);
        }
        catch (Exception error) when (OperatingSystem.IsWindows()
            && error.GetBaseException() is CryptographicException { HResult: WindowsFileNotFound } crypto
            && crypto.StackTrace is { } stack
            && stack.Contains("System.Security.Cryptography.CngKey.Create", StringComparison.Ordinal)
            && stack.Contains("CertificateHelper.WindowsCertificateKey", StringComparison.Ordinal))
        {
            Assert.Inconclusive("Windows could not create the libp2p QUIC certificate key (CNG error 0x80070002).");
        }
    }

    private static async Task ExerciseCircuitAsync(bool useQuic)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
        CancellationToken cancellationToken = timeout.Token;
        DirectoryInfo state = Directory.CreateTempSubdirectory("kanban-p2p-tests-");
        RelayOptions options = new()
        {
            Listen = useQuic
                ? ["/ip4/127.0.0.1/tcp/0", "/ip4/127.0.0.1/udp/0/quic-v1"]
                : ["/ip4/127.0.0.1/tcp/0"],
            KeyFile = Path.Combine(state.FullName, "relay.key"),
        };
        RelayServer? relay = null;
        try
        {
            relay = await RelayServer.StartAsync(options, cancellationToken);
            string tcpAddress = relay.Addresses.Single(address => address.Contains("/tcp/", StringComparison.Ordinal));
            string[] addresses = useQuic
                ? [tcpAddress, relay.Addresses.Single(address => address.Contains("/quic-v1/", StringComparison.Ordinal))]
                : [tcpAddress];

            // Reserve over TCP as the Python runner does, even when the client dials over QUIC.
            await using FakeRunner runner = await FakeRunner.StartAsync([tcpAddress], cancellationToken: cancellationToken);
            PairingInfo pairing = runner.Pairing with
            {
                CircuitAddresses = addresses.Select(address => $"{address}/p2p-circuit/p2p/{runner.Pairing.RunnerPeerId}").ToArray(),
            };
            pairing = PairingInfo.Parse(pairing.ToUri());

            await using LibP2PKanbanBoardClient client = new();
            HelloResult hello = await client.ConnectAsync(pairing, cancellationToken);
            Assert.AreEqual(1, hello.ProtocolVersion);
            Assert.AreEqual(pairing.BoardName, hello.BoardName);
            Assert.AreEqual(pairing.RunnerPeerId, hello.RunnerPeerId);
            AssertConnected(client, addresses[^1], useQuic);

            CardDto created = await ExerciseBoardAsync(client, pairing.BoardName, cancellationToken);
            await AssertUnauthorizedKeyRejectedAsync(pairing, cancellationToken);

            TaskCompletionSource reconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource reconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            client.StateChanged += (_, state) =>
            {
                if (state == ConnectionState.Reconnecting)
                {
                    reconnecting.TrySetResult();
                }
                else if (state == ConnectionState.Connected)
                {
                    reconnected.TrySetResult();
                }
            };

            await relay.DisposeAsync();
            relay = null;
            await reconnecting.Task.WaitAsync(cancellationToken);
            Assert.IsNull(client.ConnectedVia);
            Assert.IsFalse(string.IsNullOrWhiteSpace(client.LastError));

            string[] listen = addresses.Select(address => address[..address.LastIndexOf("/p2p/", StringComparison.Ordinal)]).ToArray();
            relay = await RelayServer.StartAsync(options with { Listen = listen }, cancellationToken);
            CollectionAssert.AreEquivalent(addresses, relay.Addresses.ToArray());
            await reconnected.Task.WaitAsync(cancellationToken);
            AssertConnected(client, addresses[^1], useQuic);
            CardDto afterRestart = await client.GetCardAsync(created.Id, cancellationToken);
            Assert.AreEqual(created.Title, afterRestart.Title);
            Assert.AreEqual(created.Comments, afterRestart.Comments);

            await client.DisconnectAsync();
            Assert.AreEqual(ConnectionState.Disconnected, client.State);
            Assert.IsNull(client.ConnectedVia);
        }
        finally
        {
            if (relay is not null)
            {
                await relay.DisposeAsync();
            }

            File.Delete(options.KeyFile);
            state.Delete();
        }
    }

    private static void AssertConnected(LibP2PKanbanBoardClient client, string relayAddress, bool useQuic)
    {
        Assert.AreEqual(ConnectionState.Connected, client.State);
        Assert.IsNull(client.LastError);
        Assert.IsNotNull(client.ConnectedVia);
        StringAssert.Contains(client.ConnectedVia, useQuic ? "quic" : "tcp");
        StringAssert.Contains(client.ConnectedVia, relayAddress);
    }

    private static async Task<CardDto> ExerciseBoardAsync(
        LibP2PKanbanBoardClient client,
        string boardName,
        CancellationToken cancellationToken)
    {
        BoardSnapshot board = await client.GetBoardAsync(cancellationToken);
        Assert.AreEqual(boardName, board.Name);
        CardDto initialCard = board.Columns.SelectMany(column => column.Cards)
            .Single(card => card.Id == "backlog/fix-login.md");
        Assert.IsNull(initialCard.Markdown);

        TaskCompletionSource<string> boardChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<string> onBoardChanged = (_, revision) => boardChanged.TrySetResult(revision);
        client.BoardChanged += onBoardChanged;
        try
        {
            CardDto moved = await client.MoveCardAsync(initialCard.Id, "doing", 0, cancellationToken);
            Assert.AreEqual("doing/fix-login.md", moved.Id);
            string revision = await boardChanged.Task.WaitAsync(cancellationToken);
            Assert.AreNotEqual(board.Revision, revision);
            BoardSnapshot afterMove = await client.GetBoardAsync(cancellationToken);
            Assert.AreEqual(afterMove.Revision, revision);
            Assert.AreEqual(moved.Id, afterMove.Columns.Single(column => column.Id == "doing").Cards[0].Id);
        }
        finally
        {
            client.BoardChanged -= onBoardChanged;
        }

        // This takes more than the initial Yamux receive window, so the stream must replenish credit.
        string description = new('x', 300 * 1024);
        CardDto created = await client.CreateCardAsync(new CreateCardRequest("backlog", "Check French labels", description), cancellationToken);
        Assert.AreEqual("backlog", created.Column);
        Assert.AreEqual("Check French labels", created.Title);
        Assert.AreEqual(description, created.Description);

        CardDto updated = await client.UpdateCardAsync(new UpdateCardRequest(created.Id, Tags: ["mobile"]), cancellationToken);
        CollectionAssert.AreEqual(new[] { "mobile" }, updated.Tags.ToArray());
        const string reply = "Looks good. Merci pour les détails.";
        CardDto commented = await client.CommentAsync(created.Id, reply, "integration", cancellationToken);
        StringAssert.Contains(commented.Comments, "### Reply (integration, ");
        StringAssert.Contains(commented.Comments, reply);
        Assert.IsNotNull(commented.Markdown);
        StringAssert.Contains(commented.Markdown, reply);

        Task<CardDto> card = client.GetCardAsync(created.Id, cancellationToken);
        Task<CardLog> log = client.GetCardLogAsync(created.Id, maxBytes: 1024, cancellationToken);
        await Task.WhenAll(card, log);
        Assert.AreEqual(commented.Comments, (await card).Comments);
        Assert.AreEqual(string.Empty, (await log).Text);

        KanbanRpcException missing = await Assert.ThrowsExceptionAsync<KanbanRpcException>(
            () => client.GetCardAsync("backlog/missing.md", cancellationToken));
        Assert.AreEqual("not_found", missing.Code);
        return commented;
    }

    private static async Task AssertUnauthorizedKeyRejectedAsync(PairingInfo pairing, CancellationToken cancellationToken)
    {
        PairingInfo unauthorized = pairing with { ClientPrivateKey = P2pIdentity.ExportPrivateKey(new Identity()) };
        await using LibP2PKanbanBoardClient client = new();
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        Exception? rejection = null;
        try
        {
            await client.ConnectAsync(unauthorized, deadline.Token);
        }
        catch (Exception exception)
        {
            rejection = exception;
        }

        Assert.IsNotNull(rejection, "The runner accepted a valid but unpaired Ed25519 key.");
        Assert.IsFalse(deadline.IsCancellationRequested, "The runner must reject an unpaired key before the deadline.");
        Assert.AreEqual(ConnectionState.Failed, client.State);
        Assert.IsNull(client.ConnectedVia);
    }
}
