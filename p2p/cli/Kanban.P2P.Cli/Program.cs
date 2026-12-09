using System.Globalization;
using System.Text.Json;
using Kanban.P2P.Client;

namespace Kanban.P2P.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions DisplayJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static async Task<int> Main(string[] args)
    {
        using CancellationTokenSource shutdown = new();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            return await RunAsync(args, shutdown.Token);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return 0;
        }
        catch (KanbanRpcException ex)
        {
            Console.Error.WriteLine($"{ex.Code}: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken token)
    {
        if (args is [] or ["--help"] or ["-h"])
        {
            PrintUsage(Console.Out);
            return 0;
        }

        if (args[0] == "serve-fake")
        {
            await ServeFakeAsync(args[1..], token);
            return 0;
        }

        if (!HasCommandArguments(args))
        {
            PrintUsage(Console.Error);
            return 1;
        }

        PairingInfo pairing = PairingInfo.Parse(args[1]);
        if (args[0] == "pair-info")
        {
            Print(new { pairing.BoardName, pairing.RunnerPeerId, pairing.CircuitAddresses });
            return 0;
        }

        int? index = null;
        if (args is ["move", _, _, _, string value])
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedIndex))
                throw new FormatException("The move index must be a nonnegative integer.");
            index = parsedIndex;
        }

        await using LibP2PKanbanBoardClient client = new();
        if (args[0] == "watch")
        {
            client.BoardChanged += (_, revision) => Console.WriteLine(JsonSerializer.Serialize(
                new { @event = "board.changed", data = new { revision } }));
        }

        await client.ConnectAsync(pairing, token);
        switch (args[0])
        {
            case "board":
                Print(await client.GetBoardAsync(token));
                break;
            case "watch":
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                break;
            case "card":
                Print(await client.GetCardAsync(args[2], token));
                break;
            case "move":
                Print(await client.MoveCardAsync(args[2], args[3], index, token));
                break;
            case "create":
                Print(await client.CreateCardAsync(new CreateCardRequest(
                    args[2], args[3], args.Length == 5 ? args[4] : null), token));
                break;
            case "comment":
                Print(await client.CommentAsync(args[2], args[3], cancellationToken: token));
                break;
            case "log":
                Print(await client.GetCardLogAsync(args[2], cancellationToken: token));
                break;
            case "chat":
                Print(await client.GetCardChatAsync(args[2], cancellationToken: token));
                break;
        }
        return 0;
    }

    private static bool HasCommandArguments(string[] args) => args is
        ["pair-info" or "board" or "watch", _] or
        ["card" or "log" or "chat", _, _] or
        ["move" or "create" or "comment", _, _, _] or
        ["move" or "create", _, _, _, _];

    private static async Task ServeFakeAsync(string[] args, CancellationToken token)
    {
        List<string> relays = [];
        string? stateDirectory = null;
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Missing value for {args[i]}.");
            switch (args[i])
            {
                case "--relay":
                    relays.Add(args[i + 1]);
                    break;
                case "--state-dir" when stateDirectory is null:
                    stateDirectory = args[i + 1];
                    break;
                default:
                    throw new ArgumentException($"Unexpected option {args[i]}.");
            }
        }
        if (relays.Count == 0)
            throw new ArgumentException("Supply at least one --relay <multiaddr>.");

        await using FakeRunner runner = await FakeRunner.StartAsync(
            relays, stateDirectory, token, message => Console.Error.WriteLine(message));
        Console.WriteLine(runner.Pairing.ToUri());
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }

    private static void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, DisplayJson));

    private static void PrintUsage(TextWriter writer) => writer.WriteLine("""
        Usage
          pair-info <uri>
          board <uri>
          watch <uri>
          card <uri> <id>
          move <uri> <id> <column> [index]
          create <uri> <column> <title> [description]
          comment <uri> <id> <text>
          log <uri> <id>
          chat <uri> <id>
          serve-fake --relay <multiaddr> [--relay <multiaddr> ...] [--state-dir <dir>]
        """);
}
