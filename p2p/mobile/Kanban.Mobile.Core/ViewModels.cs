using System.Collections.ObjectModel;
using Kanban.P2P.Client;

namespace Kanban.Mobile.Core;

public sealed class PairingViewModel(IPairingStore store, BoardSession session) : ObservableObject
{
    private string? _error;
    public ObservableCollection<SavedPairing> Pairings { get; } = [];
    public string? Error { get => _error; private set => Set(ref _error, value); }
    public async Task LoadAsync(CancellationToken ct = default)
    {
        // Read first, then swap: overlapping loads (resume + pairing link) must not interleave into duplicates.
        var items = (await store.GetAllAsync(ct)).GroupBy(p => p.RunnerPeerId).Select(g => g.Last()).ToList();
        Pairings.Clear();
        foreach (var item in items) Pairings.Add(item);
    }
    public async Task<bool> HandleDeepLinkAsync(string? uri, CancellationToken ct = default)
    {
        if (!PairingInfo.TryParse(uri, out var pairing, out var error)) { Error = error; return false; }
        var saved = SavedPairing.FromPairing(pairing!);
        await store.SaveAsync(saved, ct);
        if (!Pairings.Any(p => p.Id == saved.Id)) Pairings.Add(saved);
        Error = null;
        await session.ConnectAsync(pairing!, ct);
        return true;
    }
    public async Task ConnectAsync(SavedPairing saved, CancellationToken ct = default) { Error = null; try { await session.ConnectAsync(saved.ToPairingInfo(), ct); } catch (Exception ex) { Error = ex.Message; } }
    public async Task ForgetAsync(SavedPairing saved, CancellationToken ct = default) { await store.RemoveAsync(saved.Id, ct); Pairings.Remove(saved); }
}

public sealed class BoardViewModel : ObservableObject
{
    private readonly BoardSession session;
    public BoardViewModel(BoardSession session)
    {
        this.session = session;
        session.PropertyChanged += (_, _) => { Raise(nameof(Board)); Raise(nameof(State)); Raise(nameof(ConnectedVia)); Raise(nameof(LastError)); Raise(nameof(IsBusy)); Changed?.Invoke(this, EventArgs.Empty); };
        session.BoardUpdated += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }
    public BoardViewModel() : this(new BoardSession(new FakeKanbanBoardClientFactory())) { }
    public BoardSnapshot? Board => session.Board;
    public ConnectionState State => session.State;
    public string? ConnectedVia => session.ConnectedVia;
    public string? LastError => session.LastError;
    public bool IsBusy => session.IsBusy;
    public event EventHandler? Changed;
    public Task RefreshAsync(CancellationToken ct = default) => session.RefreshAsync(ct);
    public Task MoveCardAsync(string id, string column, int? index = null, CancellationToken ct = default) => session.MoveCardAsync(id, column, index, ct);
    public Task<CardDto> CreateCardAsync(CreateCardRequest request, CancellationToken ct = default) => session.CreateCardAsync(request, ct);
    public Task<CardDto> GetCardAsync(string id, CancellationToken ct = default) => session.GetCardAsync(id, ct);
}

public sealed class CardViewModel(BoardSession session, string cardId) : ObservableObject
{
    private CardDto? _card; private CardLog? _log; private CardChat? _chat;
    private readonly List<string> _pending = [];
    private string _cardId = cardId;
    public string CardId => _cardId;
    public CardDto? Card { get => _card; private set => Set(ref _card, value); }
    public CardLog? Log { get => _log; private set => Set(ref _log, value); }
    public IReadOnlyList<ChatItem> ChatItems => _chat?.Items ?? [];
    public bool ChatLoaded => _chat is not null;
    public bool ChatTruncated => _chat?.Truncated ?? false;
    public IReadOnlyList<ChatEntry> Timeline => ChatTimeline.Build(ChatItems, _pending, Card);
    public event EventHandler? ChatChanged;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        // A move renames the card (column/file); follow it through the board when the old id is gone.
        try { Card = await session.GetCardAsync(_cardId, ct); }
        catch (KanbanRpcException ex) when (ex.Code == "not_found" && Relocate()) { Card = await session.GetCardAsync(_cardId, ct); }
    }

    private bool Relocate()
    {
        string file = _cardId[(_cardId.LastIndexOf('/') + 1)..];
        var match = session.Board?.Columns.SelectMany(c => c.Cards).FirstOrDefault(c => c.FileName == file);
        if (match is null || match.Id == _cardId) return false;
        _cardId = match.Id; return true;
    }

    /// <summary>Fetches the chat tail; returns true when something changed.</summary>
    public async Task<bool> RefreshChatAsync(int maxItems = 120, CancellationToken ct = default)
    {
        CardChat next;
        try { next = await session.GetCardChatAsync(_cardId, maxItems, _chat?.Cursor, ct); }
        catch (KanbanRpcException ex) when (ex.Code == "not_found" && Relocate()) { next = await session.GetCardChatAsync(_cardId, maxItems, null, ct); }
        catch (KanbanRpcException ex) when (ex.Code is "unsupported" or "method_not_found")
        {
            // An older runner has no card.chat: show the task, report and comments we already have.
            if (_chat is not null) return false;
            next = new CardChat("", false, false, CommentsAsChat(Card));
        }
        if (next.Unchanged) return false;
        _chat = next;
        _pending.RemoveAll(p => next.Items.Any(i => i.Kind == ChatKinds.User && i.Text.Trim() == p.Trim()));
        ChatChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private static IReadOnlyList<ChatItem> CommentsAsChat(CardDto? card) =>
        string.IsNullOrWhiteSpace(card?.Comments) ? [] : [new ChatItem(ChatKinds.Comment, null, card!.Comments.Trim())];

    public async Task LoadLogAsync(CancellationToken ct = default) { Log = await session.GetCardLogAsync(_cardId, cancellationToken: ct); }

    public async Task ReplyAsync(string text, CancellationToken ct = default)
    {
        _pending.Add(text); ChatChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            Card = await session.CommentAsync(_cardId, text, cancellationToken: ct);
            _cardId = Card.Id;
            await RefreshChatAsync(ct: ct);
        }
        catch { _pending.Remove(text); ChatChanged?.Invoke(this, EventArgs.Empty); throw; }
    }

    public async Task UpdateAsync(UpdateCardRequest request, CancellationToken ct = default) { Card = await session.UpdateCardAsync(request with { Id = _cardId }, ct); _cardId = Card.Id; }

    public async Task MoveAsync(string column, CancellationToken ct = default)
    {
        await session.MoveCardAsync(_cardId, column, null, ct);
        _cardId = column + "/" + _cardId[(_cardId.LastIndexOf('/') + 1)..];
        await LoadAsync(ct);
    }
}
