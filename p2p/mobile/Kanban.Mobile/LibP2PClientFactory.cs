using Kanban.Mobile.Core;
using Kanban.P2P.Client;
using Microsoft.Extensions.Logging;

namespace Kanban.Mobile;

/// <summary>The only mobile app type that directly names the production P2P client.</summary>
public sealed class LibP2PClientFactory : IKanbanBoardClientFactory
{
    private readonly ILoggerFactory _loggerFactory;
    public LibP2PClientFactory(ILoggerFactory loggerFactory) => _loggerFactory = loggerFactory;
    public IKanbanBoardClient Create() => new LibP2PKanbanBoardClient(_loggerFactory);
}
