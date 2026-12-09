using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Kanban.P2P.Transport;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;

namespace Kanban.P2P.Client;

public sealed class LibP2PKanbanBoardClient(ILoggerFactory? loggerFactory = null) : IKanbanBoardClient
{
    private static readonly P2pProtocol HopProtocol = new(CircuitRelayWire.HopProtocol);
    private static readonly P2pProtocol BoardProtocol = new(RpcWire.Protocol);
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly object _gate = new();
    private readonly ILogger? _logger = loggerFactory?.CreateLogger<LibP2PKanbanBoardClient>();
    private ConnectionState _state;
    private string? _lastError;
    private string? _connectedVia;
    private RpcSession? _rpc;
    private ConnectionRun? _run;
    private bool _disposed;

    public ConnectionState State { get { lock (_gate) return _state; } }
    public string? LastError { get { lock (_gate) return _lastError; } }
    public string? ConnectedVia { get { lock (_gate) return _connectedVia; } }

    public event EventHandler<ConnectionState>? StateChanged;
    public event EventHandler<string>? BoardChanged;

    public Task<HelloResult> ConnectAsync(PairingInfo pairing, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is not null)
                throw new InvalidOperationException("Disconnect the current pairing before connecting again.");

            var run = new ConnectionRun();
            _run = run;
            run.Worker = Task.Run(() => RunAsync(run, pairing, cancellationToken));
            return run.FirstHello.Task;
        }
    }

    public Task DisconnectAsync() => StopAsync(dispose: false);

    public ValueTask DisposeAsync() => new(StopAsync(dispose: true));

    private Task StopAsync(bool dispose)
    {
        bool notify = false;
        lock (_gate)
        {
            _disposed |= dispose;
            if (_run is { } run)
            {
                run.Stop.Cancel();
                return run.Worker;
            }
            notify = _state != ConnectionState.Disconnected;
            _state = ConnectionState.Disconnected;
            _lastError = null;
            _connectedVia = null;
        }
        if (notify)
            Notify(StateChanged, ConnectionState.Disconnected);
        return Task.CompletedTask;
    }

    private async Task RunAsync(ConnectionRun run, PairingInfo pairing, CancellationToken initialToken)
    {
        using var initial = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token, initialToken);
        bool connectedOnce = false;
        Exception? initialFailure = null;
        TimeSpan delay = FirstRetryDelay;
        try
        {
            Publish(ConnectionState.Connecting);
            Identity identity = P2pIdentity.FromPrivateKey(pairing.ClientPrivateKey);
            var runnerPeer = new PeerId(pairing.RunnerPeerId);
            CircuitRoute[] routes = OrderRoutes(pairing, runnerPeer);
            while (true)
            {
                CancellationToken token = connectedOnce ? run.Stop.Token : initial.Token;
                token.ThrowIfCancellationRequested();
                try
                {
                    await using ActiveConnection connection = await ConnectRoutesAsync(routes, identity, runnerPeer, token)
                        .ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    Publish(ConnectionState.Connected, via: connection.Via, rpc: connection.Rpc);
                    if (!connectedOnce)
                    {
                        connectedOnce = true;
                        run.FirstHello.TrySetResult(connection.Hello);
                    }
                    delay = FirstRetryDelay;

                    Exception failure = await connection.Rpc.Completion.WaitAsync(run.Stop.Token).ConfigureAwait(false);
                    Publish(ConnectionState.Reconnecting, Describe(failure));
                }
                catch (Exception ex) when (connectedOnce && !run.Stop.IsCancellationRequested)
                {
                    Publish(ConnectionState.Reconnecting, Describe(ex));
                }

                await Task.Delay(delay, run.Stop.Token).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(10_000, delay.TotalMilliseconds * 2));
            }
        }
        catch (Exception ex)
        {
            initialFailure = ex;
        }
        finally
        {
            bool canceled = run.Stop.IsCancellationRequested || (!connectedOnce && initialToken.IsCancellationRequested);
            ConnectionState state = canceled ? ConnectionState.Disconnected : ConnectionState.Failed;
            string? error = state == ConnectionState.Failed && initialFailure is not null ? Describe(initialFailure) : null;
            lock (_gate)
            {
                _rpc = null;
                _state = state;
                _lastError = error;
                _connectedVia = null;
                _run = null;
                run.Stop.Dispose();
            }

            Notify(StateChanged, state);
            if (canceled)
                run.FirstHello.TrySetCanceled(initialToken.IsCancellationRequested ? initialToken : new CancellationToken(true));
            else if (initialFailure is not null)
                run.FirstHello.TrySetException(initialFailure);
        }
    }

    private async Task<ActiveConnection> ConnectRoutesAsync(CircuitRoute[] routes, Identity identity, PeerId runnerPeer,
        CancellationToken token)
    {
        List<Exception> failures = [];
        foreach (CircuitRoute route in routes)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await OpenCircuitAsync(route, identity, runnerPeer, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger?.LogDebug(ex, "Could not connect through relay {Relay}", route.Address);
                failures.Add(ex);
            }
        }

        if (failures.OfType<KanbanRpcException>().FirstOrDefault() is { } rpcError)
            throw rpcError;
        throw new IOException($"Could not connect through a pairing relay. {string.Join(" ", failures.Select(Describe).Distinct())}",
            new AggregateException(failures));
    }

    private async Task<ActiveConnection> OpenCircuitAsync(CircuitRoute route, Identity identity, PeerId runnerPeer,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken attempt = deadline.Token;
        var host = new P2pHost(identity, [], loggerFactory);
        RpcSession? rpc = null;
        try
        {
            P2pConnection relay = await host.DialAsync(route.Address, attempt).ConfigureAwait(false);
            P2pStream hop = await relay.OpenStreamAsync(HopProtocol, attempt).ConfigureAwait(false);
            await CircuitRelayWire.WriteAsync(hop, new HopMessage(HopType.Connect, new RelayPeer(runnerPeer.Bytes)), attempt)
                .ConfigureAwait(false);
            HopMessage reply = await CircuitRelayWire.ReadHopAsync(hop, attempt).ConfigureAwait(false);
            if (reply is not { Type: HopType.Status, Status: RelayStatus.Ok })
                throw new IOException($"Relay rejected the circuit ({reply.Status?.ToString() ?? "missing status"}).");

            P2pConnection runner = await host.UpgradeAsync(hop, initiator: true, runnerPeer, attempt).ConfigureAwait(false);
            P2pStream stream = await runner.OpenStreamAsync(BoardProtocol, attempt).ConfigureAwait(false);
            rpc = new RpcSession(stream, revision => Notify(BoardChanged, revision));
            ClientJson json = ClientJson.Default;
            HelloResult hello = await rpc.RequestAsync("hello", JsonSerializer.SerializeToElement(new HelloRequest("kanban-mobile/1.0"),
                json.HelloRequest), json.HelloResult, attempt).ConfigureAwait(false);
            if (hello.ProtocolVersion != PairingInfo.Version || !string.Equals(hello.RunnerPeerId, runnerPeer.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException("The runner's hello response does not match the pairing.");

            return new ActiveConnection(host, rpc, hello, $"{(route.Quic ? "quic" : "tcp")} {route.Address}");
        }
        catch (Exception ex)
        {
            try
            {
                if (rpc is not null)
                    await rpc.DisposeAsync().ConfigureAwait(false);
            }
            finally { await host.DisposeAsync().ConfigureAwait(false); }

            if (ex is OperationCanceledException && !token.IsCancellationRequested && deadline.IsCancellationRequested)
                throw new TimeoutException($"Connecting through {route.Address} timed out.", ex);
            throw;
        }
    }

    private static CircuitRoute[] OrderRoutes(PairingInfo pairing, PeerId runnerPeer)
    {
        (string Address, PeerId Relay, bool Quic)[] addresses = pairing.CircuitAddresses.Select(address =>
        {
            const string separator = "/p2p-circuit/p2p/";
            int split = address.IndexOf(separator, StringComparison.Ordinal);
            if (split < 0 || !string.Equals(address[(split + separator.Length)..], runnerPeer.ToString(), StringComparison.Ordinal))
                throw new FormatException("A pairing circuit address does not match the runner peer ID.");

            string direct = address[..split];
            Multiaddress relay = Multiaddress.Decode(direct);
            PeerId peer = relay.GetPeerId() ?? throw new FormatException("The relay address is missing its peer ID.");
            bool quic = relay.Has<QUICv1>();
            if (!quic && !relay.Has<TCP>())
                throw new FormatException("Expected a TCP or QUIC v1 relay address.");
            return (direct, peer, quic);
        }).ToArray();

        bool quicSupported = P2pHost.IsQuicSupported;
        var tried = new HashSet<string>(StringComparer.Ordinal);
        var routes = new List<CircuitRoute>();
        foreach (var address in addresses)
        {
            if (quicSupported)
            {
                foreach (var alternative in addresses.Where(other => other.Quic && other.Relay == address.Relay))
                    if (tried.Add(alternative.Address))
                        routes.Add(new CircuitRoute(alternative.Address, true));
            }

            if (!address.Quic && tried.Add(address.Address))
                routes.Add(new CircuitRoute(address.Address, false));
        }

        if (routes.Count == 0)
            throw new NotSupportedException("The pairing contains no relay transport supported by this device.");
        return routes.ToArray();
    }

    public Task<BoardSnapshot> GetBoardAsync(CancellationToken cancellationToken = default) =>
        RequestAsync("board.get", new EmptyRequest(), ClientJson.Default.EmptyRequest, ClientJson.Default.BoardSnapshot, cancellationToken);

    public Task<CardDto> GetCardAsync(string id, CancellationToken cancellationToken = default) =>
        RequestAsync("card.get", new CardRequest(id), ClientJson.Default.CardRequest, ClientJson.Default.CardDto, cancellationToken);

    public Task<CardDto> MoveCardAsync(string id, string toColumn, int? index, CancellationToken cancellationToken = default) =>
        RequestAsync("card.move", new MoveRequest(id, toColumn, index), ClientJson.Default.MoveRequest, ClientJson.Default.CardDto, cancellationToken);

    public Task<CardDto> CreateCardAsync(CreateCardRequest request, CancellationToken cancellationToken = default) =>
        RequestAsync("card.create", request, ClientJson.Default.CreateCardRequest, ClientJson.Default.CardDto, cancellationToken);

    public Task<CardDto> UpdateCardAsync(UpdateCardRequest request, CancellationToken cancellationToken = default) =>
        RequestAsync("card.update", request, ClientJson.Default.UpdateCardRequest, ClientJson.Default.CardDto, cancellationToken);

    public Task<CardDto> CommentAsync(string id, string text, string? author = null, CancellationToken cancellationToken = default) =>
        RequestAsync("card.comment", new CommentRequest(id, text, author), ClientJson.Default.CommentRequest, ClientJson.Default.CardDto, cancellationToken);

    public Task<CardLog> GetCardLogAsync(string id, int? maxBytes = null, CancellationToken cancellationToken = default) =>
        RequestAsync("card.log", new LogRequest(id, maxBytes), ClientJson.Default.LogRequest, ClientJson.Default.CardLog, cancellationToken);

    public Task<CardChat> GetCardChatAsync(string id, int? maxItems = null, string? since = null, CancellationToken cancellationToken = default) =>
        RequestAsync("card.chat", new ChatRequest(id, maxItems, since), ClientJson.Default.ChatRequest, ClientJson.Default.CardChat, cancellationToken);

    private Task<TResult> RequestAsync<TParams, TResult>(string method, TParams parameters, JsonTypeInfo<TParams> parameterType,
        JsonTypeInfo<TResult> resultType, CancellationToken token)
    {
        RpcSession rpc;
        lock (_gate)
            rpc = _rpc ?? throw new InvalidOperationException("The board is disconnected.");
        return rpc.RequestAsync(method, JsonSerializer.SerializeToElement(parameters, parameterType), resultType, token);
    }

    private void Publish(ConnectionState state, string? error = null, string? via = null, RpcSession? rpc = null)
    {
        bool changed;
        lock (_gate)
        {
            changed = _state != state || _lastError != error || _connectedVia != via;
            _state = state;
            _lastError = error;
            _connectedVia = via;
            _rpc = rpc;
        }

        if (changed)
            Notify(StateChanged, state);
    }

    private void Notify<T>(EventHandler<T>? listeners, T value)
    {
        if (listeners is null)
            return;
        foreach (EventHandler<T> listener in listeners.GetInvocationList())
        {
            try { listener(this, value); }
            catch (Exception ex) { _logger?.LogWarning(ex, "A board client event handler failed"); }
        }
    }

    private static string Describe(Exception error) => error is EndOfStreamException
        ? "The board connection closed."
        : error.Message;

    private sealed class ConnectionRun
    {
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource<HelloResult> FirstHello { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Worker { get; set; } = Task.CompletedTask;
    }

    private sealed record CircuitRoute(string Address, bool Quic);

    private sealed record ActiveConnection(P2pHost Host, RpcSession Rpc, HelloResult Hello, string Via) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await Rpc.DisposeAsync().ConfigureAwait(false); }
            finally { await Host.DisposeAsync().ConfigureAwait(false); }
        }
    }
}
