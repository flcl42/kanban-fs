using Kanban.Mobile.Core;
using Kanban.P2P.Client;

namespace Kanban.Mobile.Core.Tests;

public sealed class MobileCoreTests
{
    private static readonly PairingInfo Pairing = new("demo board", "12D3KooWtest", ["/ip4/127.0.0.1/tcp/4001/p2p/12D3KooWrelay/p2p-circuit/p2p/12D3KooWtest"], Enumerable.Range(0, 64).Select(i => (byte)i).ToArray());

    [Fact]
    public async Task DeepLink_is_parsed_saved_and_connected()
    {
        var store = new MemoryPairingStore(); var factory = new FakeKanbanBoardClientFactory();
        await using var session = new BoardSession(factory); var vm = new PairingViewModel(store, session);
        Assert.True(await vm.HandleDeepLinkAsync(Pairing.ToUri()));
        Assert.Single(vm.Pairings); Assert.Equal("demo board", session.Board!.Name); Assert.Equal(ConnectionState.Connected, session.State);
    }

    [Fact]
    public async Task Board_loads_from_fake()
    {
        await using var session = new BoardSession(new FakeKanbanBoardClientFactory());
        await session.ConnectAsync(Pairing);
        Assert.Equal(6, session.Board!.Columns.Count);
        Assert.Contains(session.Board.Columns.SelectMany(c => c.Cards), c => c.Title == "Polish mobile board");
    }

    [Fact]
    public async Task Failed_move_rolls_back_optimistic_board()
    {
        var factory = new FakeKanbanBoardClientFactory(); await using var session = new BoardSession(factory);
        await session.ConnectAsync(Pairing); var before = session.Board!;
        factory.LastCreated!.Failure = method => method == "card.move" ? new KanbanRpcException("conflict", "active") : null;
        await Assert.ThrowsAsync<KanbanRpcException>(() => session.MoveCardAsync("backlog/mobile-polish.md", "doing", 0));
        Assert.Equal(before, session.Board);
    }

    [Fact]
    public async Task Create_card_adds_to_board()
    {
        await using var session = new BoardSession(new FakeKanbanBoardClientFactory()); await session.ConnectAsync(Pairing);
        var card = await session.CreateCardAsync(new CreateCardRequest("new", "Write tests", "Description", ["qa"], "mobile", "gpt"));
        Assert.Equal("new", card.Column); Assert.Contains(session.Board!.Columns.Single(c => c.Id == "new").Cards, c => c.Id == card.Id);
    }

    [Fact]
    public async Task Comment_appends_mobile_reply_and_unblocks_card()
    {
        var factory = new FakeKanbanBoardClientFactory(); await using var session = new BoardSession(factory); await session.ConnectAsync(Pairing);
        var card = await session.CommentAsync("blocked/relay-config.md", "Relay is ready");
        Assert.Equal("backlog", card.Column); Assert.Contains("### Reply (mobile, ", card.Comments); Assert.Contains("Relay is ready", card.Comments);
    }

    [Fact]
    public async Task Connection_state_displays_reconnecting()
    {
        var factory = new FakeKanbanBoardClientFactory(); await using var session = new BoardSession(factory); await session.ConnectAsync(Pairing);
        factory.LastCreated!.SimulateState(ConnectionState.Reconnecting);
        Assert.Equal(ConnectionState.Reconnecting, session.State);
        Assert.Equal("fake offline", session.ConnectedVia);
    }

    private sealed class MemoryPairingStore : IPairingStore
    {
        private readonly List<SavedPairing> _items = [];
        public Task<IReadOnlyList<SavedPairing>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SavedPairing>>(_items.ToList());
        public Task SaveAsync(SavedPairing pairing, CancellationToken cancellationToken = default) { _items.RemoveAll(x => x.Id == pairing.Id); _items.Add(pairing); return Task.CompletedTask; }
        public Task RemoveAsync(string id, CancellationToken cancellationToken = default) { _items.RemoveAll(x => x.Id == id); return Task.CompletedTask; }
    }
}
