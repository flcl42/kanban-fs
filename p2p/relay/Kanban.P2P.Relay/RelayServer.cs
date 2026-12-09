using System.Net;
using System.Net.Sockets;
using Google.Protobuf;
using Kanban.P2P.Transport;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Utils;
using PeerIdComponent = Multiformats.Address.Protocols.P2P;

namespace Kanban.P2P.Relay;

/// <summary>A TCP and QUIC libp2p peer providing Circuit Relay v2 reservations and circuits.</summary>
public sealed class RelayServer : IAsyncDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly P2pProtocol Stop = new(CircuitRelayWire.StopProtocol);

    private readonly Dictionary<PeerId, ReservationEntry> _reservations = new();
    private readonly object _reservationLock = new();
    private readonly RelayOptions _options;
    private readonly Identity _identity;
    private readonly Limit? _limit;
    private readonly P2pHost _host;
    private readonly Multiaddress[] _announcedAddresses;

    private RelayServer(RelayOptions options, Identity identity, ILoggerFactory? loggerFactory)
    {
        _identity = identity;
        _options = options;
        if (options.LimitDataBytes != 0 || options.LimitDurationSeconds != 0)
            _limit = new Limit(options.LimitDurationSeconds, options.LimitDataBytes);

        _announcedAddresses = options.Announce.Select(WithPeerId).ToArray();
        _host = new P2pHost(identity, [new P2pProtocol(CircuitRelayWire.HopProtocol, HandleHopAsync), Stop], loggerFactory);
    }

    public IReadOnlyList<string> Addresses => (_announcedAddresses.Length > 0 ? _announcedAddresses : BoundAddresses())
        .Select(address => address.ToString()).Distinct(StringComparer.Ordinal).ToArray();

    public static async Task<RelayServer> StartAsync(RelayOptions options, CancellationToken cancellationToken = default,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.KeyFile);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxReservations);
        ArgumentOutOfRangeException.ThrowIfZero(options.ReservationTtlSeconds);
        if (options.Listen.Count == 0) throw new ArgumentException("At least one listen address is required.", nameof(options));

        cancellationToken.ThrowIfCancellationRequested();
        var relay = new RelayServer(options, P2pIdentity.LoadOrCreate(options.KeyFile), loggerFactory);
        try
        {
            Multiaddress[] requested = options.Listen.Select(relay.WithPeerId).ToArray();
            if (!P2pHost.IsQuicSupported && requested.Any(address => address.Has<QUICv1>()))
                throw new PlatformNotSupportedException("QUIC v1 listeners require .NET QUIC support. Use a TCP --listen address on this host.");

            await relay._host.ListenAsync(requested.Select(address => address.ToString()), cancellationToken).ConfigureAwait(false);
            return relay;
        }
        catch
        {
            await relay.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task HandleHopAsync(P2pConnection connection, P2pStream hop, CancellationToken token)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        requestTimeout.CancelAfter(HandshakeTimeout);
        HopMessage request;
        try
        {
            request = await CircuitRelayWire.ReadHopAsync(hop, requestTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidProtocolBufferException or EndOfStreamException)
        {
            await SendStatusAsync(hop, RelayStatus.MalformedMessage, requestTimeout.Token).ConfigureAwait(false);
            return;
        }

        switch (request.Type)
        {
            case HopType.Reserve:
                await ReserveAsync(connection, hop, requestTimeout.Token).ConfigureAwait(false);
                break;
            case HopType.Connect when request.Peer is { Id.Length: > 0 } peer:
                await ConnectAsync(connection, hop, new PeerId(peer.Id), token).ConfigureAwait(false);
                break;
            case HopType.Connect or null:
                await SendStatusAsync(hop, RelayStatus.MalformedMessage, requestTimeout.Token).ConfigureAwait(false);
                break;
            default:
                await SendStatusAsync(hop, RelayStatus.UnexpectedMessage, requestTimeout.Token).ConfigureAwait(false);
                break;
        }
    }

    private async Task ReserveAsync(P2pConnection connection, P2pStream hop, CancellationToken token)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long expires = now + _options.ReservationTtlSeconds;
        bool granted;
        lock (_reservationLock)
        {
            foreach (PeerId stale in _reservations.Where(item => !item.Value.IsActive(now)).Select(item => item.Key).ToArray())
                _reservations.Remove(stale);

            granted = !connection.Closed.IsCancellationRequested &&
                (_reservations.Count < _options.MaxReservations || _reservations.ContainsKey(connection.RemotePeerId));
            if (granted) _reservations[connection.RemotePeerId] = new ReservationEntry(connection, expires);
        }

        if (!granted)
        {
            await SendStatusAsync(hop, RelayStatus.ReservationRefused, token).ConfigureAwait(false);
            return;
        }

        IEnumerable<Multiaddress> addresses = _announcedAddresses.Length > 0
            ? _announcedAddresses
            : BoundAddresses();
        var reservation = new Reservation((ulong)expires, addresses.Select(address => address.ToBytes()).ToArray(),
            ReservationVoucher.Create(_identity, connection.RemotePeerId, (ulong)expires));
        await CircuitRelayWire.WriteAsync(hop,
            new HopMessage(HopType.Status, Reservation: reservation, Limit: _limit, Status: RelayStatus.Ok), token)
            .ConfigureAwait(false);
    }

    private async Task ConnectAsync(P2pConnection source, P2pStream hop, PeerId targetPeer, CancellationToken token)
    {
        P2pConnection? target = GetReservedConnection(targetPeer);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(HandshakeTimeout);
        if (target is null)
        {
            await SendStatusAsync(hop, RelayStatus.NoReservation, handshake.Token).ConfigureAwait(false);
            return;
        }

        P2pStream? stop = null;
        try
        {
            StopMessage reply;
            using (var stopHandshake = CancellationTokenSource.CreateLinkedTokenSource(handshake.Token, target.Closed))
            {
                try
                {
                    stop = await target.OpenStreamAsync(Stop, stopHandshake.Token).ConfigureAwait(false);
                    var request = new StopMessage(StopType.Connect, new RelayPeer(source.RemotePeerId.Bytes), _limit);
                    await CircuitRelayWire.WriteAsync(stop, request, stopHandshake.Token).ConfigureAwait(false);
                    reply = await CircuitRelayWire.ReadStopAsync(stop, stopHandshake.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is not OutOfMemoryException)
                {
                    await SendStatusAsync(hop, RelayStatus.ConnectionFailed, token).ConfigureAwait(false);
                    return;
                }
            }

            if (reply is not { Type: StopType.Status, Status: RelayStatus.Ok })
            {
                await SendStatusAsync(hop, RelayStatus.ConnectionFailed, handshake.Token).ConfigureAwait(false);
                return;
            }

            await CircuitRelayWire.WriteAsync(hop, new HopMessage(HopType.Status, Limit: _limit, Status: RelayStatus.Ok),
                handshake.Token).ConfigureAwait(false);
            await BridgeAsync(hop, stop, token, target.Closed).ConfigureAwait(false);
        }
        finally
        {
            if (stop is not null) await stop.DisposeAsync().ConfigureAwait(false);
        }
    }

    private P2pConnection? GetReservedConnection(PeerId peer)
    {
        lock (_reservationLock)
        {
            if (!_reservations.TryGetValue(peer, out ReservationEntry? entry)) return null;
            if (entry.IsActive(DateTimeOffset.UtcNow.ToUnixTimeSeconds())) return entry.Connection;
            _reservations.Remove(peer);
            return null;
        }
    }

    private async Task BridgeAsync(P2pStream hop, P2pStream stop, CancellationToken sourceClosed, CancellationToken targetClosed)
    {
        using var bridge = CancellationTokenSource.CreateLinkedTokenSource(sourceClosed, targetClosed);
        Task toTarget = CopyAsync(hop, stop, _options.LimitDataBytes, bridge.Token);
        Task toSource = CopyAsync(stop, hop, _options.LimitDataBytes, bridge.Token);
        Task deadline = WaitForLimitAsync(_options.LimitDurationSeconds, bridge.Token);

        Task first = await Task.WhenAny(toTarget, toSource, deadline).ConfigureAwait(false);
        bool endedNormally = first != deadline && first.IsCompletedSuccessfully;
        bridge.Cancel();
        try
        {
            // Both byte pumps may be waiting in a stream read or write. Close both streams before draining them.
            Task closeHop = endedNormally ? hop.DisposeAsync().AsTask() : hop.ResetAsync().AsTask();
            Task closeStop = endedNormally ? stop.DisposeAsync().AsTask() : stop.ResetAsync().AsTask();
            await Task.WhenAll(closeHop, closeStop).ConfigureAwait(false);
        }
        finally
        {
            await Task.WhenAll(toTarget, toSource, deadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task CopyAsync(Stream source, Stream destination, ulong limit, CancellationToken token)
    {
        byte[] buffer = new byte[32 * 1024];
        ulong remaining = limit;
        while (true)
        {
            int capacity = limit > 0 && remaining < (ulong)buffer.Length ? (int)remaining + 1 : buffer.Length;
            int count = await source.ReadAsync(buffer.AsMemory(0, capacity), token).ConfigureAwait(false);
            if (count == 0) return;

            int allowed = limit == 0 ? count : (int)Math.Min((ulong)count, remaining);
            if (allowed > 0) await destination.WriteAsync(buffer.AsMemory(0, allowed), token).ConfigureAwait(false);
            if (allowed < count) throw new IOException("Circuit data limit reached.");
            if (limit > 0) remaining -= (ulong)allowed;
        }
    }

    private static async Task WaitForLimitAsync(uint seconds, CancellationToken token)
    {
        if (seconds == 0)
        {
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            return;
        }

        // Timer delays have a smaller maximum than the protobuf's uint32 seconds.
        const uint SecondsPerDay = 86400;
        while (seconds > 0)
        {
            uint interval = Math.Min(seconds, SecondsPerDay);
            await Task.Delay(TimeSpan.FromSeconds(interval), token).ConfigureAwait(false);
            seconds -= interval;
        }
    }

    private static Task SendStatusAsync(Stream stream, RelayStatus status, CancellationToken token) =>
        CircuitRelayWire.WriteAsync(stream, new HopMessage(HopType.Status, Status: status), token);

    private Multiaddress WithPeerId(string value)
    {
        Multiaddress address = Multiaddress.Decode(value);
        if (address.Has<P2PCircuit>() || (!address.Has<TCP>() && !address.Has<QUICv1>()))
            throw new ArgumentException($"Expected a direct TCP or QUIC v1 address: {value}");

        PeerId? peer = address.GetPeerId();
        if (peer is null) return Multiaddress.Decode($"{address}/p2p/{_identity.PeerId}");
        if (peer != _identity.PeerId || address.Protocols[^1] is not PeerIdComponent)
            throw new ArgumentException($"The multiaddr must end with this relay's peer id: {value}");
        return address;
    }

    private IEnumerable<Multiaddress> BoundAddresses()
    {
        foreach (string value in _host.ListenAddresses)
        {
            Multiaddress address = WithPeerId(value);
            IPAddress? wildcard = address.Protocols[0] switch
            {
                IP4 { Value: IPAddress ip } when IPAddress.Any.Equals(ip) => ip,
                IP6 { Value: IPAddress ip } when IPAddress.IPv6Any.Equals(ip) => ip,
                _ => null,
            };
            if (wildcard is null)
            {
                yield return address;
                continue;
            }

            foreach (IPAddress candidate in IpHelper.GetListenerAddresses().Where(candidate =>
                candidate.AddressFamily == wildcard.AddressFamily && !candidate.IsIPv6LinkLocal).OrderBy(IPAddress.IsLoopback))
            {
                Multiaddress reachable = Multiaddress.Decode(address.ToString());
                if (candidate.AddressFamily == AddressFamily.InterNetwork)
                    reachable.ReplaceOrAdd<IP4>(candidate);
                else
                    reachable.ReplaceOrAdd<IP6>(candidate);
                yield return reachable;
            }
        }
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private sealed record ReservationEntry(P2pConnection Connection, long Expires)
    {
        public bool IsActive(long now) => Expires > now && !Connection.Closed.IsCancellationRequested;
    }
}
