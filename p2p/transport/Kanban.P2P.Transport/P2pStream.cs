using System.Buffers;
using Nethermind.Libp2p.Core;

namespace Kanban.P2P.Transport;

public sealed class P2pStream : Stream
{
    private const int WriteChunkSize = 16 * 1024;
    private int _disposed;

    internal P2pStream(IChannel channel) => Channel = channel;
    internal IChannel Channel { get; }
    public override bool CanRead => _disposed == 0;
    public override bool CanWrite => _disposed == 0;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return 0;

        ReadResult read = await Channel.ReadAsync(buffer.Length, ReadBlockingMode.WaitAny, cancellationToken).ConfigureAwait(false);
        if (read.Result == IOResult.Ended)
            return 0;
        CheckResult(read.Result, cancellationToken);
        read.Data.CopyTo(buffer.Span);
        return (int)read.Data.Length;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            int count = Math.Min(WriteChunkSize, buffer.Length);
            // The channel may retain the bytes after consuming the write.
            var chunk = new ReadOnlySequence<byte>(buffer[..count].ToArray());
            IOResult result = await Channel.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            CheckResult(result, cancellationToken);
            buffer = buffer[count..];
        }
    }

    public ValueTask ResetAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return Channel.AbortAsync();
    }

    public override ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
        ? Channel.CloseAsync()
        : ValueTask.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private static void CheckResult(IOResult result, CancellationToken token)
    {
        if (result == IOResult.Ok)
            return;
        token.ThrowIfCancellationRequested();
        throw new IOException($"Libp2p stream closed ({result}).");
    }
}
