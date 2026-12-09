using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Kanban.P2P.Client;
using Kanban.P2P.Transport;

namespace Kanban.P2P.Cli;

internal static class FakeRpcSession
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                typeInfo =>
                {
                    if (typeInfo.Type == typeof(CardDto))
                        typeInfo.Properties.Single(property => property.Name == "markdown")
                            .ShouldSerialize = (_, value) => value is not null;
                },
            },
        },
    };

    public static async Task ServeAsync(FakeBoard board, Stream stream, CancellationToken token)
    {
        using CancellationTokenSource session = CancellationTokenSource.CreateLinkedTokenSource(token);
        Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
        {
            SingleReader = true,
        });
        void BoardChanged(string revision)
        {
            byte[] message = Serialize(new { @event = "board.changed", data = new { revision } });
            if (!outgoing.Writer.TryWrite(message))
                outgoing.Writer.TryComplete(new IOException("The client stopped reading board change events."));
        }

        board.Changed += BoardChanged;
        try
        {
            Task reader = ReadRequestsAsync(board, stream, outgoing.Writer, session.Token);
            Task writer = WriteResponsesAsync(stream, outgoing.Reader, session.Token);
            await Task.WhenAny(reader, writer);
            await session.CancelAsync();
            try
            {
                await Task.WhenAll(reader, writer);
            }
            catch (Exception exception) when (exception is EndOfStreamException or OperationCanceledException)
            {
            }
        }
        finally
        {
            board.Changed -= BoardChanged;
        }
    }

    private static async Task ReadRequestsAsync(FakeBoard board, Stream stream, ChannelWriter<byte[]> outgoing,
        CancellationToken token)
    {
        while (true)
        {
            byte[] payload = await RpcWire.ReadAsync(stream, token);
            using JsonDocument document = JsonDocument.Parse(payload);
            byte[] response = HandleRequest(board, document.RootElement);
            await outgoing.WriteAsync(response, token);
        }
    }

    private static async Task WriteResponsesAsync(Stream stream, ChannelReader<byte[]> outgoing, CancellationToken token)
    {
        await foreach (byte[] response in outgoing.ReadAllAsync(token))
            await RpcWire.WriteAsync(stream, response, token);
    }

    private static byte[] HandleRequest(FakeBoard board, JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("id", out JsonElement id))
            return Serialize(new { id = (object?)null, error = new { code = "invalid_params", message = "A request requires an id." } });

        try
        {
            if (!message.TryGetProperty("method", out JsonElement method) || method.ValueKind != JsonValueKind.String)
                throw new KanbanRpcException("invalid_params", "A request requires a method name.");
            message.TryGetProperty("params", out JsonElement args);
            return Serialize(new { id, result = board.Execute(method.GetString()!, args) });
        }
        catch (KanbanRpcException ex)
        {
            return Serialize(new { id, error = new { code = ex.Code, message = ex.Message } });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Serialize(new { id, error = new { code = "internal", message = "Could not complete the request." } });
        }
    }

    private static byte[] Serialize<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, WireJson);
}
