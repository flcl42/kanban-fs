using Kanban.P2P.Relay;

const string Usage = """
    Usage: Kanban.P2P.Relay [options]

      --listen <multiaddr>            Repeatable. Defaults to TCP and QUIC on 0.0.0.0:4001.
      --announce <multiaddr>          Repeatable public address to print and include in reservations.
      --key-file <path>               Persisted Ed25519 key. Defaults to ai-kanban-relay/relay.key under the user's configuration directory.
      --max-reservations <count>      Maximum active reservations (default 128).
      --reservation-ttl-seconds <s>  Reservation lifetime (default 3600).
      --limit-duration-seconds <s>    Circuit lifetime (default 0, unlimited).
      --limit-data-bytes <bytes>      Circuit bytes per direction (default 0, unlimited).
    """;

if (args is ["--help" or "-h"])
{
    Console.WriteLine(Usage);
    return 0;
}

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += Cancel;
try
{
    RelayOptions options = RelayOptions.Parse(args);
    await using RelayServer relay = await RelayServer.StartAsync(options, stopping.Token);
    foreach (string address in relay.Addresses) Console.WriteLine(address);
    await Task.Delay(Timeout.Infinite, stopping.Token);
    return 0;
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    Console.CancelKeyPress -= Cancel;
}

void Cancel(object? sender, ConsoleCancelEventArgs eventArgs)
{
    eventArgs.Cancel = true;
    stopping.Cancel();
}
