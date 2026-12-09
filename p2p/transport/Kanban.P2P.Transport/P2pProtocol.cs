using Nethermind.Libp2p.Core;

namespace Kanban.P2P.Transport;

public sealed class P2pProtocol(string id, Func<P2pConnection, P2pStream, CancellationToken, Task>? onStream = null)
    : ISessionListenerProtocol
{
    public string Id { get; } = id;
    internal bool AcceptsInbound => onStream is not null;

    async Task ISessionListenerProtocol.ListenAsync(IChannel channel, ISessionContext context)
    {
        await using var stream = new P2pStream(channel);
        if (onStream is null)
        {
            await stream.ResetAsync().ConfigureAwait(false);
            return;
        }

        var connection = new P2pConnection(context.State.RemotePeerId!, context.Token, context.DialAsync,
            context.DisconnectAsync);
        await onStream(connection, stream, context.UpgradeOptions?.CancellationToken ?? context.Token).ConfigureAwait(false);
    }

    internal sealed class OpenRequest(string id, TaskCompletionSource<P2pStream> opened) : ISessionProtocol
    {
        public string Id { get; } = id;

        public async Task DialAsync(IChannel channel, ISessionContext context)
        {
            await using var stream = new P2pStream(channel);
            if (opened.TrySetResult(stream))
                await channel;
            else
                await stream.ResetAsync().ConfigureAwait(false);
        }

        public Task ListenAsync(IChannel channel, ISessionContext context) => channel.AbortAsync().AsTask();
    }
}

public sealed class P2pConnection
{
    private readonly Func<ISessionProtocol, Task> _dial;
    private readonly Func<Task> _disconnect;

    internal P2pConnection(ISession session)
        : this(session.RemotePeerId, session.Closed, protocol => session.DialAsync(protocol, session.Closed),
            session.DisconnectAsync) { }

    internal P2pConnection(PeerId remotePeerId, CancellationToken closed,
        Func<ISessionProtocol, Task> dial, Func<Task> disconnect)
    {
        RemotePeerId = remotePeerId;
        Closed = closed;
        _dial = dial;
        _disconnect = disconnect;
    }

    public PeerId RemotePeerId { get; }
    public CancellationToken Closed { get; }

    public async Task<P2pStream> OpenStreamAsync(P2pProtocol protocol, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var opened = new TaskCompletionSource<P2pStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The caller's token covers negotiation only. The session owns the established stream.
        Task dial = _dial(new P2pProtocol.OpenRequest(protocol.Id, opened));
        _ = ObserveDialAsync(dial, opened);
        try
        {
            return await opened.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!opened.TrySetCanceled(token) && opened.Task.IsCompletedSuccessfully)
                await opened.Task.Result.ResetAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task DisconnectAsync() => _disconnect();

    private static async Task ObserveDialAsync(Task dial, TaskCompletionSource<P2pStream> opened)
    {
        try
        {
            await dial.ConfigureAwait(false);
            opened.TrySetException(new IOException("Libp2p protocol stream closed during negotiation."));
        }
        catch (Exception ex)
        {
            opened.TrySetException(new IOException("Could not open the libp2p protocol stream.", ex));
        }
    }
}
