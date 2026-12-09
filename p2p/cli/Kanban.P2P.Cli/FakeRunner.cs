using Kanban.P2P.Client;
using Kanban.P2P.Transport;
using Multiformats.Address;
using Nethermind.Libp2p.Core;

namespace Kanban.P2P.Cli;

public sealed class FakeRunner : IAsyncDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MinimumBackoff = TimeSpan.FromMilliseconds(250);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object reservationGate = new();
    private readonly P2pHost host;
    private readonly P2pProtocol hop = new(CircuitRelayWire.HopProtocol);
    private readonly PeerId authorizedClient;
    private readonly HashSet<PeerId> relayPeers;
    private readonly FakeBoard board;
    private readonly Action<string>? reportError;
    private readonly Task[] workers;
    private TaskCompletionSource reservationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int activeReservations;
    private int disposed;

    private FakeRunner(IReadOnlyList<string> relayAddresses, string? stateDirectory, Action<string>? reportError)
    {
        this.reportError = reportError;
        var addresses = relayAddresses.Select(address =>
        {
            if (address.Contains("/p2p-circuit", StringComparison.Ordinal))
                throw new FormatException($"Expected a direct relay multiaddr, received {address}.");
            PeerId peerId = Multiaddress.Decode(address).GetPeerId()
                ?? throw new FormatException($"The relay address must include its peer ID: {address}");
            return (Address: address, PeerId: peerId);
        }).ToArray();
        relayPeers = addresses.Select(relay => relay.PeerId).ToHashSet();

        Identity runnerIdentity = stateDirectory is null
            ? new Identity()
            : P2pIdentity.LoadOrCreate(Path.Combine(stateDirectory, "runner.key"));
        Identity clientIdentity = stateDirectory is null
            ? new Identity()
            : P2pIdentity.LoadOrCreate(Path.Combine(stateDirectory, "client.key"));
        string boardName = stateDirectory is null
            ? "fake-board"
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory)));
        if (boardName.Length == 0)
            boardName = "fake-board";

        authorizedClient = clientIdentity.PeerId;
        string runnerPeerId = runnerIdentity.PeerId.ToString();
        Pairing = new PairingInfo(boardName, runnerPeerId,
            addresses.Select(relay => $"{relay.Address}/p2p-circuit/p2p/{runnerPeerId}").ToArray(),
            P2pIdentity.ExportPrivateKey(clientIdentity));
        board = new FakeBoard(boardName, runnerPeerId);
        host = new P2pHost(runnerIdentity,
        [
            hop,
            new P2pProtocol(CircuitRelayWire.StopProtocol, AcceptStopAsync),
            new P2pProtocol(RpcWire.Protocol, AcceptRpcAsync),
        ]);
        workers = addresses.GroupBy(relay => relay.PeerId)
            .Select(group => MaintainReservationAsync(group
                .OrderBy(relay => relay.Address.Contains("/quic-v1/", StringComparison.Ordinal))
                .Select(relay => relay.Address).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();
    }

    public PairingInfo Pairing { get; }

    public static async Task<FakeRunner> StartAsync(IReadOnlyList<string> relayAddresses, string? stateDirectory = null,
        CancellationToken cancellationToken = default, Action<string>? reportError = null)
    {
        if (relayAddresses.Count == 0)
            throw new ArgumentException("Supply at least one relay address.", nameof(relayAddresses));
        cancellationToken.ThrowIfCancellationRequested();

        FakeRunner runner = new(relayAddresses, stateDirectory, reportError);
        try
        {
            await runner.WaitUntilReservedAsync(cancellationToken);
            return runner;
        }
        catch
        {
            await runner.DisposeAsync();
            throw;
        }
    }

    public Task WaitUntilReservedAsync(CancellationToken cancellationToken = default)
    {
        lock (reservationGate)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            return reservationReady.Task.WaitAsync(cancellationToken);
        }
    }

    private async Task MaintainReservationAsync(string[] addresses)
    {
        CancellationToken token = lifetime.Token;
        TimeSpan backoff = MinimumBackoff;
        try
        {
            while (!token.IsCancellationRequested)
            {
                foreach (string address in addresses)
                {
                    P2pConnection? connection = null;
                    bool reserved = false;
                    try
                    {
                        using (CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            handshake.CancelAfter(HandshakeTimeout);
                            connection = await host.DialAsync(address, handshake.Token);
                        }
                        using CancellationTokenSource connected =
                            CancellationTokenSource.CreateLinkedTokenSource(token, connection.Closed);
                        DateTimeOffset expires = await ReserveAsync(connection, connected.Token);
                        backoff = MinimumBackoff;
                        reserved = true;
                        ReservationStarted();
                        while (true)
                        {
                            TimeSpan remaining = expires - DateTimeOffset.UtcNow;
                            if (remaining <= TimeSpan.Zero)
                                throw new IOException("The relay reservation has expired.");
                            TimeSpan refreshDelay = TimeSpan.FromTicks(remaining.Ticks * 3 / 4);
                            await Task.Delay(refreshDelay < TimeSpan.FromDays(1) ? refreshDelay : TimeSpan.FromDays(1),
                                connected.Token);
                            expires = await ReserveAsync(connection, connected.Token);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        string error = connection?.Closed.IsCancellationRequested == true
                            ? "The relay connection closed."
                            : ex.Message;
                        reportError?.Invoke($"Relay {address}: {error}");
                    }
                    finally
                    {
                        if (reserved)
                            ReservationEnded();
                        if (connection is not null)
                            await connection.DisconnectAsync();
                    }
                }

                await Task.Delay(backoff, token);
                backoff = TimeSpan.FromMilliseconds(Math.Min(backoff.TotalMilliseconds * 2, 5_000));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task<DateTimeOffset> ReserveAsync(P2pConnection connection, CancellationToken token)
    {
        using CancellationTokenSource exchange = CancellationTokenSource.CreateLinkedTokenSource(token);
        exchange.CancelAfter(HandshakeTimeout);
        await using P2pStream stream = await connection.OpenStreamAsync(hop, exchange.Token);
        await CircuitRelayWire.WriteAsync(stream, new HopMessage(HopType.Reserve), exchange.Token);
        HopMessage reply = await CircuitRelayWire.ReadHopAsync(stream, exchange.Token);
        if (reply is not { Type: HopType.Status, Status: RelayStatus.Ok, Reservation.Expire: ulong expire })
            throw new IOException($"The relay refused the reservation ({reply.Status?.ToString() ?? "missing status"}).");

        DateTimeOffset expiration = DateTimeOffset.FromUnixTimeSeconds(checked((long)expire));
        if (expiration <= DateTimeOffset.UtcNow)
            throw new IOException("The relay returned an expired reservation.");
        return expiration;
    }

    private void ReservationStarted()
    {
        lock (reservationGate)
        {
            activeReservations++;
            reservationReady.TrySetResult();
        }
    }

    private void ReservationEnded()
    {
        lock (reservationGate)
        {
            if (--activeReservations == 0 && disposed == 0)
                reservationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private async Task AcceptStopAsync(P2pConnection relay, P2pStream stream, CancellationToken token)
    {
        using CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        handshake.CancelAfter(HandshakeTimeout);
        StopMessage connect = await CircuitRelayWire.ReadStopAsync(stream, handshake.Token);
        if (connect is not { Type: StopType.Connect, Peer.Id.Length: > 0 })
        {
            RelayStatus status = connect.Type == StopType.Status
                ? RelayStatus.UnexpectedMessage : RelayStatus.MalformedMessage;
            await CircuitRelayWire.WriteAsync(stream, new StopMessage(StopType.Status, Status: status), handshake.Token);
            return;
        }

        if (!relayPeers.Contains(relay.RemotePeerId))
        {
            await CircuitRelayWire.WriteAsync(stream,
                new StopMessage(StopType.Status, Status: RelayStatus.PermissionDenied), handshake.Token);
            return;
        }

        await CircuitRelayWire.WriteAsync(stream, new StopMessage(StopType.Status, Status: RelayStatus.Ok), handshake.Token);
        P2pConnection client = await host.UpgradeAsync(stream, initiator: false, new PeerId(connect.Peer.Id), handshake.Token);
        try
        {
            using CancellationTokenSource connected =
                CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token, client.Closed);
            await Task.Delay(Timeout.InfiniteTimeSpan, connected.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await client.DisconnectAsync();
        }
    }

    private async Task AcceptRpcAsync(P2pConnection connection, P2pStream stream, CancellationToken token)
    {
        if (connection.RemotePeerId != authorizedClient)
        {
            await stream.ResetAsync();
            return;
        }

        using CancellationTokenSource rpc = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        await FakeRpcSession.ServeAsync(board, stream, rpc.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        lifetime.Cancel();
        lock (reservationGate)
            reservationReady.TrySetCanceled(lifetime.Token);
        try
        {
            await Task.WhenAll(workers);
        }
        finally
        {
            await host.DisposeAsync();
            lifetime.Dispose();
        }
    }
}
