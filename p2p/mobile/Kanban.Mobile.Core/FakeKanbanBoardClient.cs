using Kanban.P2P.Client;

namespace Kanban.Mobile.Core;

/// <summary>Deterministic in-memory board for offline UI development and unit tests.</summary>
public sealed class FakeKanbanBoardClient : IKanbanBoardClient
{
    private readonly object _gate = new();
    private BoardSnapshot _board;
    private ConnectionState _state = ConnectionState.Disconnected;
    public FakeKanbanBoardClient() => _board = SampleBoard();
    public Func<string, Exception?>? Failure { get; set; }
    public ConnectionState State => _state;
    public string? LastError { get; private set; }
    public string? ConnectedVia { get; private set; }
    public event EventHandler<ConnectionState>? StateChanged;
    public event EventHandler<string>? BoardChanged;
    public void SimulateState(ConnectionState state) => SetState(state);

    public Task<HelloResult> ConnectAsync(PairingInfo pairing, CancellationToken cancellationToken = default)
    {
        SetState(ConnectionState.Connecting); ConnectedVia = "fake offline"; LastError = null;
        lock (_gate) _board = _board with { Name = pairing.BoardName };
        SetState(ConnectionState.Connected);
        return Task.FromResult(new HelloResult(1, pairing.BoardName, pairing.RunnerPeerId, "fake"));
    }
    public Task DisconnectAsync() { ConnectedVia = null; SetState(ConnectionState.Disconnected); return Task.CompletedTask; }
    public Task<BoardSnapshot> GetBoardAsync(CancellationToken cancellationToken = default) { lock (_gate) return Task.FromResult(_board); }
    public Task<CardDto> GetCardAsync(string id, CancellationToken cancellationToken = default) { lock (_gate) return Task.FromResult(Find(id) with { Markdown = "# " + Find(id).Title }); }
    public Task<CardDto> MoveCardAsync(string id, string toColumn, int? index, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured("card.move");
        lock (_gate)
        {
            var source = _board.Columns.FirstOrDefault(c => c.Cards.Any(x => x.Id == id)) ?? throw Missing(id);
            var card = source.Cards.First(x => x.Id == id);
            var target = _board.Columns.FirstOrDefault(c => c.Id == toColumn) ?? throw new KanbanRpcException("not_found", $"No column {toColumn}");
            if (card.Active && source.Id == "doing" && toColumn != "doing") throw new KanbanRpcException("conflict", "Cannot move an active card out of doing.");
            var cols = _board.Columns.Select(c => new ColumnDto(c.Id, c.Title, c.Cards.ToList())).ToList();
            var s = cols.First(c => c.Id == source.Id); var t = cols.First(c => c.Id == target.Id);
            ((List<CardDto>)s.Cards).Remove(card);
            var list = (List<CardDto>)t.Cards;
            list.Insert(Math.Clamp(index ?? list.Count, 0, list.Count), card with { Id = toColumn + "/" + card.FileName, Column = toColumn });
            _board = _board with { Revision = Guid.NewGuid().ToString("N"), Columns = cols };
            var moved = list.First(c => c.FileName == card.FileName);
            Changed(); return Task.FromResult(moved);
        }
    }
    public Task<CardDto> CreateCardAsync(CreateCardRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured("card.create");
        lock (_gate)
        {
            string column = request.Column ?? (_board.Columns.Any(c => c.Id == "new") ? "new" : "backlog");
            var cols = _board.Columns.Select(c => new ColumnDto(c.Id, c.Title, c.Cards.ToList())).ToList();
            var target = cols.FirstOrDefault(c => c.Id == column) ?? throw new KanbanRpcException("not_found", $"No column {column}");
            string stem = new string(request.Title.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
            string file = (stem.Length == 0 ? "new-card" : stem) + ".md";
            var cards = (List<CardDto>)target.Cards;
            int suffix = 2; while (cards.Any(c => c.FileName == file)) file = (stem.Length == 0 ? "new-card" : stem) + "-" + suffix++ + ".md";
            var card = new CardDto(column + "/" + file, column, file, request.Title, request.Tags ?? [], request.Project ?? "", request.Model ?? "", "", null, "", request.Description ?? "", "", "", false, DateTimeOffset.UtcNow, null);
            cards.Insert(Math.Clamp(request.Index ?? cards.Count, 0, cards.Count), card);
            _board = _board with { Revision = Guid.NewGuid().ToString("N"), Columns = cols };
            Changed(); return Task.FromResult(card);
        }
    }
    public Task<CardDto> UpdateCardAsync(UpdateCardRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured("card.update");
        lock (_gate)
        {
            var old = Find(request.Id); var updated = old with { Title = request.Title ?? old.Title, Description = request.Description ?? old.Description, Tags = request.Tags ?? old.Tags, Project = request.Project ?? old.Project, Model = request.Model ?? old.Model };
            Replace(old, updated); Changed(); return Task.FromResult(updated);
        }
    }
    public Task<CardDto> CommentAsync(string id, string text, string? author = null, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured("card.comment");
        lock (_gate)
        {
            var card = Find(id);
            string reply = $"### Reply (mobile, {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC)\n{text}";
            var next = card with { Comments = string.IsNullOrWhiteSpace(card.Comments) ? reply : card.Comments + "\n\n" + reply, Column = card.Column == "blocked" ? "backlog" : card.Column, Id = card.Column == "blocked" ? "backlog/" + card.FileName : card.Id };
            Replace(card, next); Changed(); return Task.FromResult(next);
        }
    }
    public Task<CardLog> GetCardLogAsync(string id, int? maxBytes = null, CancellationToken cancellationToken = default) { _ = Find(id); return Task.FromResult(new CardLog("Fake agent log for " + id, "logs/agents/fake.log")); }
    public Task<CardChat> GetCardChatAsync(string id, int? maxItems = null, string? since = null, CancellationToken cancellationToken = default)
    {
        CardDto card; lock (_gate) card = Find(id);
        var t = DateTimeOffset.UtcNow.AddMinutes(-30);
        var items = new List<ChatItem>
        {
            new(ChatKinds.Run, t, "Claude · opus · xhigh"),
            new(ChatKinds.Agent, t.AddSeconds(20), $"I'll start by reading the card **{card.Title}** and the repository layout."),
            new(ChatKinds.Tool, t.AddSeconds(25), "Ran git status", "Bash", "git status --short --branch", true),
            new(ChatKinds.Tool, t.AddSeconds(31), "Read README.md", "Read", "README.md", true),
            new(ChatKinds.Tool, t.AddSeconds(40), "Ran dotnet test", "Bash", "dotnet test -c Release", false),
            new(ChatKinds.Agent, t.AddMinutes(2), "The tests fail in `RelayTests.Reconnect`:\n\n```\nExpected: Connected\nActual:   Reconnecting\n```\n\nShould I raise the reconnect timeout or keep it and fix the backoff?"),
            new(ChatKinds.Status, t.AddMinutes(2), "Blocked: asked whether to raise the reconnect timeout."),
        };
        foreach (var block in card.Comments.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            items.Add(block.StartsWith("### Reply", StringComparison.Ordinal)
                ? new(ChatKinds.User, t.AddMinutes(5), block[(block.IndexOf('\n') + 1)..])
                : new(ChatKinds.Comment, null, block));
        string cursor = card.Comments.GetHashCode().ToString("x");
        if (since == cursor) return Task.FromResult(new CardChat(cursor, true, false, []));
        int max = Math.Clamp(maxItems ?? 80, 1, 400);
        return Task.FromResult(new CardChat(cursor, false, items.Count > max, items.TakeLast(max).ToList()));
    }
    private CardDto Find(string id) => _board.Columns.SelectMany(c => c.Cards).FirstOrDefault(c => c.Id == id) ?? throw Missing(id);
    private static KanbanRpcException Missing(string id) => new("not_found", $"No card {id}");
    private void Replace(CardDto old, CardDto next)
    {
        var oldColumn = _board.Columns.First(c => c.Cards.Any(x => x.Id == old.Id));
        var targetColumn = _board.Columns.FirstOrDefault(c => c.Id == next.Column) ?? throw new KanbanRpcException("not_found", $"No column {next.Column}");
        var cols = _board.Columns.Select(c =>
        {
            var cards = c.Cards.ToList();
            int oldIndex = cards.FindIndex(x => x.Id == old.Id);
            if (oldIndex >= 0) cards.RemoveAt(oldIndex);
            if (c.Id == targetColumn.Id)
            {
                int insertAt = c.Id == oldColumn.Id && oldIndex >= 0 ? Math.Min(oldIndex, cards.Count) : cards.Count;
                cards.Insert(insertAt, next);
            }
            return new ColumnDto(c.Id, c.Title, cards);
        }).ToList();
        _board = _board with { Revision = Guid.NewGuid().ToString("N"), Columns = cols };
    }
    private void ThrowIfConfigured(string method) { if (Failure?.Invoke(method) is { } ex) { LastError = ex.Message; throw ex; } }
    private void Changed() => BoardChanged?.Invoke(this, _board.Revision);
    private void SetState(ConnectionState state) { _state = state; StateChanged?.Invoke(this, state); }
    private static BoardSnapshot SampleBoard()
    {
        string[] ids = ["new", "backlog", "doing", "blocked", "done", "confirmed"];
        string[] titles = ["New", "Backlog", "Doing", "Blocked", "Done", "Confirmed"];
        var cols = ids.Select((id, i) => new ColumnDto(id, titles[i], new List<CardDto>())).ToList();
        CardDto Card(string col, string file, string title, string[] tags, bool active = false) => new(col + "/" + file, col, file, title, tags, "kanban", "claude/sonnet", "", "claude", "", "Sample description for " + title, "", "", active, DateTimeOffset.UtcNow, null);
        ((List<CardDto>)cols[1].Cards).Add(Card("backlog", "mobile-polish.md", "Polish mobile board", ["mobile", "ui"]));
        ((List<CardDto>)cols[2].Cards).Add(Card("doing", "rpc-client.md", "Finish RPC client", ["p2p"], true));
        ((List<CardDto>)cols[3].Cards).Add(Card("blocked", "relay-config.md", "Configure relay", ["network"]));
        ((List<CardDto>)cols[4].Cards).Add(Card("done", "read-contract.md", "Read mobile contract", ["docs"]));
        return new BoardSnapshot("offline-demo", "fake-1", cols);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class FakeKanbanBoardClientFactory(Func<FakeKanbanBoardClient>? create = null) : IKanbanBoardClientFactory
{
    public FakeKanbanBoardClient? LastCreated { get; private set; }
    public IKanbanBoardClient Create() => LastCreated = (create ?? (() => new FakeKanbanBoardClient()))();
}
