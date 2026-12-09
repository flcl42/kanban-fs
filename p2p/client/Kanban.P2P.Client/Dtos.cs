using System.Text.Json.Serialization;

namespace Kanban.P2P.Client;

// Wire types of the /ai-kanban/rpc/1.0.0 protocol. See docs/p2p.md. JSON names are camelCase.

public sealed record HelloResult(
    [property: JsonPropertyName("protocolVersion")] int ProtocolVersion,
    [property: JsonPropertyName("boardName")] string BoardName,
    [property: JsonPropertyName("runnerPeerId")] string RunnerPeerId,
    [property: JsonPropertyName("runnerVersion")] string? RunnerVersion);

public sealed record BoardSnapshot(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("columns")] IReadOnlyList<ColumnDto> Columns);

public sealed record ColumnDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("cards")] IReadOnlyList<CardDto> Cards);

public sealed record CardDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("column")] string Column,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags,
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("agent")] string Agent,
    [property: JsonPropertyName("agentKind")] string? AgentKind,
    [property: JsonPropertyName("repo")] string Repo,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("comments")] string Comments,
    [property: JsonPropertyName("report")] string Report,
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("modifiedAtUtc")] DateTimeOffset? ModifiedAtUtc,
    [property: JsonPropertyName("markdown")] string? Markdown);

public sealed record CreateCardRequest(
    [property: JsonPropertyName("column")] string? Column,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags = null,
    [property: JsonPropertyName("project")] string? Project = null,
    [property: JsonPropertyName("model")] string? Model = null,
    [property: JsonPropertyName("index")] int? Index = null);

public sealed record UpdateCardRequest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags = null,
    [property: JsonPropertyName("project")] string? Project = null,
    [property: JsonPropertyName("model")] string? Model = null);

public sealed record CardLog(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("path")] string? Path);

/// <summary>One entry of a card's agent conversation (<c>card.chat</c>, docs/p2p.md).</summary>
public sealed record ChatItem(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("time")] DateTimeOffset? Time,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("tool")] string? Tool = null,
    [property: JsonPropertyName("detail")] string? Detail = null,
    [property: JsonPropertyName("ok")] bool? Ok = null);

public sealed record CardChat(
    [property: JsonPropertyName("cursor")] string Cursor,
    [property: JsonPropertyName("unchanged")] bool Unchanged,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("items")] IReadOnlyList<ChatItem> Items);

public static class ChatKinds
{
    public const string Run = "run", Agent = "agent", Tool = "tool", User = "user", Comment = "comment", Status = "status", Error = "error";
}

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Failed,
}

/// <summary>A JSON-RPC error returned by the runner (codes listed in docs/p2p.md).</summary>
public sealed class KanbanRpcException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
