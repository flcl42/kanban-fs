using System.Text.Json.Serialization;

namespace Kanban.P2P.Client;

internal sealed record EmptyRequest;
internal sealed record HelloRequest(string Client);
internal sealed record CardRequest(string Id);
internal sealed record MoveRequest(string Id, string ToColumn, int? Index);
internal sealed record CommentRequest(string Id, string Text, string? Author);
internal sealed record LogRequest(string Id, int? MaxBytes);
internal sealed record ChatRequest(string Id, int? MaxItems, string? Since);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EmptyRequest))]
[JsonSerializable(typeof(HelloRequest))]
[JsonSerializable(typeof(CardRequest))]
[JsonSerializable(typeof(MoveRequest))]
[JsonSerializable(typeof(CommentRequest))]
[JsonSerializable(typeof(LogRequest))]
[JsonSerializable(typeof(CreateCardRequest))]
[JsonSerializable(typeof(UpdateCardRequest))]
[JsonSerializable(typeof(HelloResult))]
[JsonSerializable(typeof(BoardSnapshot))]
[JsonSerializable(typeof(CardDto))]
[JsonSerializable(typeof(CardLog))]
[JsonSerializable(typeof(ChatRequest))]
[JsonSerializable(typeof(CardChat))]
internal sealed partial class ClientJson : JsonSerializerContext;
