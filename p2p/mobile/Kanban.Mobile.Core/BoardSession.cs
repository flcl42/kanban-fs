using System.Collections.ObjectModel;
using Kanban.P2P.Client;

namespace Kanban.Mobile.Core;

public sealed class BoardSession : ObservableObject, IAsyncDisposable
{
    private readonly IKanbanBoardClientFactory _factory;
    private IKanbanBoardClient? _client;
    private PairingInfo? _pairing;
    private CancellationTokenSource? _refreshDebounce;
    private BoardSnapshot? _board;
    private ConnectionState _state = ConnectionState.Disconnected;
    private string? _connectedVia, _lastError;
    private int _busy;

    public BoardSession(IKanbanBoardClientFactory factory) => _factory = factory;
    public BoardSnapshot? Board { get => _board; private set => Set(ref _board, value); }
    public ConnectionState State { get => _state; private set => Set(ref _state, value); }
    public string? ConnectedVia { get => _connectedVia; private set => Set(ref _connectedVia, value); }
    public string? LastError { get => _lastError; private set => Set(ref _lastError, value); }
    public bool IsBusy { get => _busy != 0; private set { _busy = value ? 1 : 0; Raise(); } }
    public IKanbanBoardClient? Client => _client;
    public string? BoardName => _pairing?.BoardName;
    public string? RunnerPeerId => _pairing?.RunnerPeerId;
    public event EventHandler? BoardUpdated;
    /// <summary>Optional cache: the last board is shown while connecting and saved after each live refresh.</summary>
    public BoardCache? Cache { get; set; }
    /// <summary>True while <see cref="Board"/> is the cached copy, not yet confirmed by the runner.</summary>
    public bool IsStale { get; private set; }

    public async Task ConnectAsync(PairingInfo pairing, CancellationToken cancellationToken = default)
    {
        await DisconnectAsync();
        _pairing = pairing;
        if (Cache?.Load(pairing.RunnerPeerId) is { } cached) { Board = cached; IsStale = true; BoardUpdated?.Invoke(this, EventArgs.Empty); }
        _client = _factory.Create();
        _client.StateChanged += OnStateChanged;
        _client.BoardChanged += OnBoardChanged;
        try
        {
            await _client.ConnectAsync(pairing, cancellationToken);
            CopyConnection();
            await RefreshAsync(cancellationToken);
        }
        catch
        {
            CopyConnection();
            throw;
        }
    }

    public Task ReconnectAsync(CancellationToken cancellationToken = default) =>
        _pairing is null ? Task.FromException(new InvalidOperationException("No pairing is available to reconnect.")) : ConnectAsync(_pairing, cancellationToken);

    public async Task DisconnectAsync()
    {
        CancelDebounce();
        if (_client is { } old)
        {
            old.StateChanged -= OnStateChanged;
            old.BoardChanged -= OnBoardChanged;
            _client = null;
            await old.DisconnectAsync();
            await old.DisposeAsync();
        }
        Board = null;
        IsStale = false;
        State = ConnectionState.Disconnected;
        ConnectedVia = null;
        LastError = null;
        BoardUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_client is null) return;
        try
        {
            IsBusy = true;
            Board = await _client.GetBoardAsync(cancellationToken);
            IsStale = false;
            LastError = _client.LastError;
            if (_pairing is not null) Cache?.Save(_pairing.RunnerPeerId, Board);
            BoardUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) { LastError = ex.Message; throw; }
        finally { IsBusy = false; CopyConnection(); }
    }

    public async Task MoveCardAsync(string id, string toColumn, int? index, CancellationToken cancellationToken = default)
    {
        var old = Board ?? throw new InvalidOperationException("Board is not loaded.");
        var moved = OptimisticMove(old, id, toColumn, index);
        Board = moved;
        BoardUpdated?.Invoke(this, EventArgs.Empty);
        try { await ClientRequired().MoveCardAsync(id, toColumn, index, cancellationToken); await RefreshAsync(cancellationToken); }
        catch (Exception ex) { Board = old; LastError = ex.Message; BoardUpdated?.Invoke(this, EventArgs.Empty); throw; }
    }

    public async Task<CardDto> CreateCardAsync(CreateCardRequest request, CancellationToken cancellationToken = default)
    {
        var card = await ClientRequired().CreateCardAsync(request, cancellationToken); await RefreshAsync(cancellationToken); return card;
    }
    public async Task<CardDto> UpdateCardAsync(UpdateCardRequest request, CancellationToken cancellationToken = default)
    {
        var card = await ClientRequired().UpdateCardAsync(request, cancellationToken); await RefreshAsync(cancellationToken); return card;
    }
    public Task<CardDto> CommentAsync(string id, string text, string? author = null, CancellationToken cancellationToken = default) => ClientRequired().CommentAsync(id, text, author, cancellationToken);
    public Task<CardDto> GetCardAsync(string id, CancellationToken cancellationToken = default) => ClientRequired().GetCardAsync(id, cancellationToken);
    public Task<CardChat> GetCardChatAsync(string id, int? maxItems = null, string? since = null, CancellationToken cancellationToken = default) => ClientRequired().GetCardChatAsync(id, maxItems, since, cancellationToken);
    public Task<CardLog> GetCardLogAsync(string id, int? maxBytes = null, CancellationToken cancellationToken = default) => ClientRequired().GetCardLogAsync(id, maxBytes, cancellationToken);

    private IKanbanBoardClient ClientRequired() => _client ?? throw new InvalidOperationException("No board is connected.");
    private void OnStateChanged(object? sender, ConnectionState e) { CopyConnection(); }
    private void CopyConnection() { if (_client is null) return; State = _client.State; ConnectedVia = _client.ConnectedVia; LastError = _client.LastError; }
    private void OnBoardChanged(object? sender, string revision)
    {
        CancelDebounce();
        _refreshDebounce = new CancellationTokenSource();
        var token = _refreshDebounce.Token;
        _ = Task.Run(async () => { try { await Task.Delay(250, token); await RefreshAsync(token); } catch (OperationCanceledException) { } catch (Exception ex) { LastError = ex.Message; } }, token);
    }
    private void CancelDebounce() { _refreshDebounce?.Cancel(); _refreshDebounce?.Dispose(); _refreshDebounce = null; }
    private static BoardSnapshot OptimisticMove(BoardSnapshot board, string id, string toColumn, int? index)
    {
        var columns = board.Columns.Select(c => new ColumnDto(c.Id, c.Title, c.Cards.ToList())).ToList();
        var source = columns.FirstOrDefault(c => c.Cards.Any(x => x.Id == id)) ?? throw new KanbanRpcException("not_found", $"No card {id}");
        var card = source.Cards.First(x => x.Id == id);
        var target = columns.FirstOrDefault(c => c.Id == toColumn) ?? throw new KanbanRpcException("not_found", $"No column {toColumn}");
        ((List<CardDto>)source.Cards).Remove(card);
        var cards = (List<CardDto>)target.Cards;
        int at = Math.Clamp(index ?? cards.Count, 0, cards.Count);
        cards.Insert(at, card with { Column = target.Id, Id = target.Id + "/" + card.FileName });
        return board with { Columns = columns };
    }
    public async ValueTask DisposeAsync() => await DisconnectAsync();
}
