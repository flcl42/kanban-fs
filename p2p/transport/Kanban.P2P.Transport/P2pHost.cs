using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Quic;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Protocols;

namespace Kanban.P2P.Transport;

public sealed class P2pHost : IAsyncDisposable
{
    private readonly LocalPeer _peer;
    private readonly ProtocolRef _circuit;
    private readonly ConcurrentDictionary<ISession, PeerId> _sessions = new();
    private readonly ConcurrentQueue<(Multiaddress Address, Exception Error)> _listenFailures = new();
    private IReadOnlyList<string> _listenAddresses = Array.Empty<string>();

    // The transport selector discovers these static methods through reflection.
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(ListenerTransport<IpTcpProtocol>))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(ListenerTransport<QuicProtocol>))]
    public P2pHost(Identity identity, IEnumerable<P2pProtocol> protocols, ILoggerFactory? loggerFactory = null)
    {
        var settings = new ProtocolStackSettings();
        var store = new PeerStore();
        var tcp = new ProtocolRef(new ListenerTransport<IpTcpProtocol>(new IpTcpProtocol(loggerFactory), _listenFailures));
        _circuit = new ProtocolRef(new MultistreamProtocol(loggerFactory));
        var securitySelector = new ProtocolRef(new MultistreamProtocol(loggerFactory));
        var noise = new ProtocolRef(new NoiseProtocol(loggerFactory: loggerFactory));
        var replaceSessions = new ProtocolRef(new ReplaceSessionProtocol(this));
        var muxSelector = new ProtocolRef(new MultistreamProtocol(loggerFactory));
        var yamux = new ProtocolRef(new YamuxProtocol(loggerFactory: loggerFactory));
        var appSelector = new ProtocolRef(new MultistreamProtocol(loggerFactory));
        var identify = new ProtocolRef(new IdentifyProtocol(settings, loggerFactory: loggerFactory));
        var ping = new ProtocolRef(new PingProtocol(loggerFactory));
        ProtocolRef[] custom = protocols.Where(protocol => protocol.AcceptsInbound).Select(protocol => new ProtocolRef(protocol)).ToArray();

        Dictionary<ProtocolRef, ProtocolRef[]> stack = new()
        {
            [tcp] = [securitySelector],
            [_circuit] = [securitySelector],
            [securitySelector] = [noise],
            [noise] = [replaceSessions],
            [replaceSessions] = [muxSelector],
            [muxSelector] = [yamux],
            [yamux] = [appSelector],
            [appSelector] = [identify, ping, .. custom],
            [identify] = [],
            [ping] = [],
        };
        foreach (ProtocolRef protocol in custom)
            stack.Add(protocol, []);
        settings.TopProtocols = [tcp];
        if (IsQuicSupported)
        {
            var quic = new ProtocolRef(new ListenerTransport<QuicProtocol>(new QuicProtocol(loggerFactory), _listenFailures,
                ReplaceSessions));
            settings.TopProtocols = [tcp, quic];
            stack.Add(quic, [appSelector]);
        }
        settings.Protocols = stack;

        _peer = new LocalPeer(identity, store, settings, loggerFactory: loggerFactory);
        _peer.OnConnected += TrackSession;
        _peer.ListenAddresses.CollectionChanged += (_, _) => Volatile.Write(ref _listenAddresses,
            Array.AsReadOnly(_peer.ListenAddresses.Select(address => address.ToString()).ToArray()));
    }

    // Unsupported platforms return false. Keep the platform-specific QUIC type out of callers.
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility")]
    public static bool IsQuicSupported => QuicConnection.IsSupported;

    public IReadOnlyList<string> ListenAddresses => Volatile.Read(ref _listenAddresses);

    public async Task ListenAsync(IEnumerable<string> addresses, CancellationToken token = default)
    {
        Multiaddress[] requested = addresses.Distinct(StringComparer.Ordinal).Select(Multiaddress.Decode).ToArray();
        int previous = ListenAddresses.Count;
        await _peer.StartListenAsync(requested, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (_listenFailures.TryDequeue(out var failure))
            throw new IOException($"Could not listen on {failure.Address}. {failure.Error.Message}", failure.Error);
        if (ListenAddresses.Count - previous != requested.Length)
            throw new IOException("Could not bind all requested libp2p listeners.");
    }

    public async Task<P2pConnection> DialAsync(string address, CancellationToken token = default) =>
        new(await _peer.DialAsync(Multiaddress.Decode(address), token).ConfigureAwait(false));

    public async Task<P2pConnection> UpgradeAsync(P2pStream stream, bool initiator, PeerId expectedPeer,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var session = new LocalPeer.Session(_peer);
        INewConnectionContext connection = _peer.CreateConnection(_circuit, session, !initiator, null);
        try
        {
            connection.State.LocalAddress = Multiaddress.Decode($"/p2p/{_peer.Identity.PeerId}");
            // Noise checks the signing key against this peer ID for both roles.
            connection.State.RemoteAddress = Multiaddress.Decode($"/p2p/{expectedPeer}");
            Task upgrade = connection.Upgrade(stream.Channel);
            _ = FinishCircuitAsync(upgrade, connection, stream);
            await session.Connected.WaitAsync(token).ConfigureAwait(false);
            return new P2pConnection(session);
        }
        catch
        {
            connection.Dispose();
            await stream.ResetAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync() => _peer.DisposeAsync();

    private void TrackSession(ISession session)
    {
        PeerId peer;
        try { peer = session.RemotePeerId; }
        catch (InvalidOperationException) { return; }

        _sessions[session] = peer;
        CancellationToken closed = session.Closed;
        if (closed.CanBeCanceled)
            closed.Register(() => _sessions.TryRemove(session, out _));
        if (closed.IsCancellationRequested)
            _sessions.TryRemove(session, out _);
    }

    // The library rejects a new connection while it still holds a session with the same peer. A peer
    // that comes back after losing its link (a phone switching networks, a client killed mid-session,
    // a QUIC connection closed without a CONNECTION_CLOSE) would be locked out until the stale session
    // times out. The remote has just proved its identity, so its newest connection replaces the old one.
    private void ReplaceSessions(PeerId? peer)
    {
        if (peer is null)
            return;
        foreach ((ISession session, PeerId owner) in _sessions)
        {
            if (owner != peer || !_sessions.TryRemove(session, out _))
                continue;
            try
            {
                // Disconnecting cancels the session synchronously, so the library no longer sees it as a duplicate.
                _ = ObserveAsync(session.DisconnectAsync());
            }
            catch (Exception) { /* The session is already closing. */ }
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { /* Disconnect failures leave nothing to clean up here. */ }
    }

    private static async Task FinishCircuitAsync(Task upgrade, INewConnectionContext connection, P2pStream stream)
    {
        try { await upgrade.ConfigureAwait(false); }
        catch (Exception) { /* The owning connection is closed below and releases its streams. */ }
        finally
        {
            connection.Dispose();
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    // LocalPeer logs individual listener failures and returns after the remaining listeners start.
    // Optionally replaces existing sessions for transports that create the session themselves (QUIC).
    private sealed class ListenerTransport<T>(T transport, ConcurrentQueue<(Multiaddress, Exception)> failures,
        Action<PeerId?>? replaceSessions = null)
        : ITransportProtocol where T : ITransportProtocol
    {
        public string Id => transport.Id;
        public static bool IsAddressMatch(Multiaddress address) => T.IsAddressMatch(address);
        public static Multiaddress[] GetDefaultAddresses(PeerId peerId) => T.GetDefaultAddresses(peerId);

        public Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token) =>
            transport.DialAsync(context, remoteAddr, token);

        public async Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
        {
            ITransportContext listener = replaceSessions is null ? context : new ReplacingTransportContext(context, replaceSessions);
            try { await transport.ListenAsync(listener, listenAddr, token).ConfigureAwait(false); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                failures.Enqueue((listenAddr, ex));
                throw;
            }
        }
    }

    // Sits between Noise and the muxer selector: the remote peer is authenticated, no session exists yet.
    private sealed class ReplaceSessionProtocol(P2pHost host) : IConnectionProtocol
    {
        public string Id => "/kanban/replace-session";

        public Task DialAsync(IChannel downChannel, IConnectionContext context) => context.Upgrade(downChannel);

        public Task ListenAsync(IChannel downChannel, IConnectionContext context)
        {
            host.ReplaceSessions(context.State.RemotePeerId);
            return context.Upgrade(downChannel);
        }
    }

    private sealed class ReplacingTransportContext(ITransportContext inner, Action<PeerId?> replaceSessions) : ITransportContext
    {
        public ILocalPeer Peer => inner.Peer;
        public object ConnectionAdmissionScope => inner.ConnectionAdmissionScope;
        public PeerResourceLimits ResourceLimits => inner.ResourceLimits;
        public TimeProvider Clock => inner.Clock;
        public Activity? Activity => inner.Activity;
        public void ListenerReady(Multiaddress addr) => inner.ListenerReady(addr);
        public void ListenerStopped() => inner.ListenerStopped();
        public INewConnectionContext CreateConnection() => new ReplacingConnectionContext(inner.CreateConnection(), replaceSessions);
    }

    private sealed class ReplacingConnectionContext(INewConnectionContext inner, Action<PeerId?> replaceSessions)
        : INewConnectionContext
    {
        public ILocalPeer Peer => inner.Peer;
        public CancellationToken Token => inner.Token;
        public Task Completion => inner.Completion;
        public Activity? Activity => inner.Activity;
        public string Id => inner.Id;
        public State State => inner.State;
        public IEnumerable<IProtocol> SubProtocols => inner.SubProtocols;

        public bool TryDisconnectIfIdle(TimeSpan idleTimeout) => inner.TryDisconnectIfIdle(idleTimeout);

        public INewSessionContext UpgradeToSession()
        {
            replaceSessions(inner.State.RemotePeerId);
            return inner.UpgradeToSession();
        }

        public IChannel Upgrade(UpgradeOptions? options = null) => inner.Upgrade(options);
        public IChannel Upgrade(IProtocol specificProtocol, UpgradeOptions? options = null) => inner.Upgrade(specificProtocol, options);
        public Task Upgrade(IChannel parentChannel, UpgradeOptions? options = null) => inner.Upgrade(parentChannel, options);
        public Task Upgrade(IChannel parentChannel, IProtocol specificProtocol, UpgradeOptions? options = null) =>
            inner.Upgrade(parentChannel, specificProtocol, options);

        public void Dispose() => inner.Dispose();
    }
}
