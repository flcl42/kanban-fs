using Kanban.P2P.Client;

namespace Kanban.Mobile.Core;

public interface IPairingStore
{
    Task<IReadOnlyList<SavedPairing>> GetAllAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(SavedPairing pairing, CancellationToken cancellationToken = default);
    Task RemoveAsync(string id, CancellationToken cancellationToken = default);
}

public sealed record SavedPairing(string Id, string BoardName, string RunnerPeerId, IReadOnlyList<string> CircuitAddresses, byte[] ClientPrivateKey)
{
    public PairingInfo ToPairingInfo() => new(BoardName, RunnerPeerId, CircuitAddresses, ClientPrivateKey);
    public static SavedPairing FromPairing(PairingInfo pairing) => new(pairing.RunnerPeerId, pairing.BoardName, pairing.RunnerPeerId, pairing.CircuitAddresses, pairing.ClientPrivateKey);
}

public interface IKanbanBoardClientFactory
{
    IKanbanBoardClient Create();
}

public sealed class DelegateKanbanBoardClientFactory(Func<IKanbanBoardClient> create) : IKanbanBoardClientFactory
{
    public IKanbanBoardClient Create() => create();
}
