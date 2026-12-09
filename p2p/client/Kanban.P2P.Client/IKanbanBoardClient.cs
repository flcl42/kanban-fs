namespace Kanban.P2P.Client;

/// <summary>
/// A connection to one runner's board over /ai-kanban/rpc/1.0.0 (docs/p2p.md).
/// Implementations reconnect on their own after <see cref="ConnectAsync"/> succeeds, until disposed.
/// Events may be raised on any thread.
/// </summary>
public interface IKanbanBoardClient : IAsyncDisposable
{
    ConnectionState State { get; }

    /// <summary>Human-readable reason for the last failure, or null.</summary>
    string? LastError { get; }

    /// <summary>Which relay address and transport (for example "quic" or "tcp") the live connection uses.</summary>
    string? ConnectedVia { get; }

    event EventHandler<ConnectionState>? StateChanged;

    /// <summary>Raised with the new revision when the runner reports a board change.</summary>
    event EventHandler<string>? BoardChanged;

    Task<HelloResult> ConnectAsync(PairingInfo pairing, CancellationToken cancellationToken = default);

    Task DisconnectAsync();

    Task<BoardSnapshot> GetBoardAsync(CancellationToken cancellationToken = default);

    Task<CardDto> GetCardAsync(string id, CancellationToken cancellationToken = default);

    Task<CardDto> MoveCardAsync(string id, string toColumn, int? index, CancellationToken cancellationToken = default);

    Task<CardDto> CreateCardAsync(CreateCardRequest request, CancellationToken cancellationToken = default);

    Task<CardDto> UpdateCardAsync(UpdateCardRequest request, CancellationToken cancellationToken = default);

    Task<CardDto> CommentAsync(string id, string text, string? author = null, CancellationToken cancellationToken = default);

    Task<CardLog> GetCardLogAsync(string id, int? maxBytes = null, CancellationToken cancellationToken = default);

    /// <summary>The tail of the card's agent conversation. Pass the last <see cref="CardChat.Cursor"/> as
    /// <paramref name="since"/> to get <c>Unchanged = true</c> cheaply when nothing happened.</summary>
    Task<CardChat> GetCardChatAsync(string id, int? maxItems = null, string? since = null, CancellationToken cancellationToken = default);
}
