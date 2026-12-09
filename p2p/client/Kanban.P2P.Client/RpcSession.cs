using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Kanban.P2P.Transport;

namespace Kanban.P2P.Client;

internal sealed class RpcSession : IAsyncDisposable
{
    private readonly P2pStream stream;
    private readonly Action<string> boardChanged;
    private readonly CancellationTokenSource shutdown = new();
    private readonly CancellationToken shutdownToken;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly object gate = new();
    private readonly Dictionary<long, TaskCompletionSource<Response>> pending = [];
    private Exception? failure;
    private long nextId;
    private int disposed;

    public RpcSession(P2pStream stream, Action<string> boardChanged)
    {
        this.stream = stream;
        this.boardChanged = boardChanged;
        shutdownToken = shutdown.Token;
        Completion = ReadMessagesAsync();
    }

    public Task<Exception> Completion { get; }

    public async Task<T> RequestAsync<T>(string method, JsonElement parameters, JsonTypeInfo<T> resultType,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long id = Interlocked.Increment(ref nextId);
        ReadOnlyMemory<byte> request = EncodeRequest(id, method, parameters);
        if (request.Length > RpcWire.MaxMessageSize)
            throw new InvalidDataException($"RPC request exceeds {RpcWire.MaxMessageSize} bytes.");

        TaskCompletionSource<Response> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (failure is not null)
                ExceptionDispatchInfo.Throw(failure);
            pending.Add(id, reply);
        }

        try
        {
            await writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!shutdownToken.IsCancellationRequested)
                {
                    try
                    {
                        // Once the length prefix starts, only session shutdown can interrupt the frame.
                        await RpcWire.WriteAsync(stream, request, shutdownToken).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        if (ReferenceEquals(Fail(exception), exception))
                            await ResetAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                writeGate.Release();
            }

            Response response = await reply.Task.WaitAsync(token).ConfigureAwait(false);
            if (response.Error is not null)
                ExceptionDispatchInfo.Throw(response.Error);
            return response.Value.Deserialize(resultType) is T result
                ? result : throw new InvalidDataException($"The {method} response contains a null result.");
        }
        finally
        {
            lock (gate)
                pending.Remove(id);
        }
    }

    private async Task<Exception> ReadMessagesAsync()
    {
        try
        {
            while (true)
            {
                byte[] payload = await RpcWire.ReadAsync(stream, shutdownToken).ConfigureAwait(false);
                using JsonDocument document = JsonDocument.Parse(payload);
                HandleMessage(document.RootElement);
            }
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    private void HandleMessage(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a JSON object in the RPC response.");

        if (message.TryGetProperty("id", out JsonElement id))
        {
            if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long requestId))
                throw new InvalidDataException("The RPC response has an invalid request ID.");
            TaskCompletionSource<Response>? reply;
            lock (gate)
                pending.TryGetValue(requestId, out reply);
            if (reply is not null)
                reply.TrySetResult(DecodeResponse(message));
            return;
        }

        if (message.TryGetProperty("event", out JsonElement eventName) &&
            eventName.ValueKind == JsonValueKind.String && eventName.ValueEquals("board.changed"))
        {
            if (!message.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object ||
                !TryGetString(data, "revision", out string revision))
                throw new InvalidDataException("The board.changed event is missing its revision.");
            try
            {
                boardChanged(revision);
            }
            catch (Exception)
            {
                // A notification handler cannot invalidate the shared RPC connection.
            }
        }
    }

    private static Response DecodeResponse(JsonElement message)
    {
        if (message.TryGetProperty("error", out JsonElement error))
        {
            if (error.ValueKind != JsonValueKind.Object || !TryGetString(error, "code", out string code)
                || !TryGetString(error, "message", out string detail))
                throw new InvalidDataException("The RPC error is missing its code or message.");
            return new Response(default, new KanbanRpcException(code, detail));
        }

        if (message.TryGetProperty("result", out JsonElement result))
            return new Response(result.Clone(), null);
        throw new InvalidDataException("The RPC response is missing its result.");
    }

    private static bool TryGetString(JsonElement obj, string propertyName, out string value)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString()!;
            return true;
        }
        value = "";
        return false;
    }

    private Exception Fail(Exception cause)
    {
        lock (gate)
        {
            if (failure is not null)
                return failure;
            failure = cause;
            Response closed = new(default, cause);
            foreach (TaskCompletionSource<Response> reply in pending.Values)
                reply.TrySetResult(closed);
            pending.Clear();
        }
        shutdown.Cancel();
        return cause;
    }

    private async ValueTask ResetAsync()
    {
        try
        {
            await stream.ResetAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Keep the original write failure as the reason the session ended.
        }
    }

    private static ReadOnlyMemory<byte> EncodeRequest(long id, string method, JsonElement parameters)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            parameters.WriteTo(writer);
            writer.WriteEndObject();
        }
        return buffer.WrittenMemory;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        Fail(new IOException("The board RPC session closed."));
        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await Completion.ConfigureAwait(false);
            await writeGate.WaitAsync().ConfigureAwait(false);
            writeGate.Release();
            shutdown.Dispose();
        }
    }

    private sealed record Response(JsonElement Value, Exception? Error);
}
