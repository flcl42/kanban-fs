using System.Globalization;

namespace Kanban.P2P.Relay;

public sealed record RelayOptions
{
    public IReadOnlyList<string> Listen { get; init; } =
        ["/ip4/0.0.0.0/tcp/4001", "/ip4/0.0.0.0/udp/4001/quic-v1"];

    public IReadOnlyList<string> Announce { get; init; } = [];

    public string KeyFile { get; init; } = Path.Combine(
        OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "ai-kanban-relay", "relay.key");

    public int MaxReservations { get; init; } = 128;
    public uint ReservationTtlSeconds { get; init; } = 3600;
    public uint LimitDurationSeconds { get; init; }
    public ulong LimitDataBytes { get; init; }

    internal static RelayOptions Parse(string[] args)
    {
        var options = new RelayOptions();
        List<string> listen = [];
        List<string> announce = [];
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i];
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Missing value for {option}.");
            string value = args[i];
            switch (option)
            {
                case "--listen": listen.Add(value); break;
                case "--announce": announce.Add(value); break;
                case "--key-file": options = options with { KeyFile = value }; break;
                case "--max-reservations" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int max):
                    options = options with { MaxReservations = max };
                    break;
                case "--reservation-ttl-seconds" when uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint ttl) && ttl != 0:
                    options = options with { ReservationTtlSeconds = ttl };
                    break;
                case "--limit-duration-seconds" when uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint duration):
                    options = options with { LimitDurationSeconds = duration };
                    break;
                case "--limit-data-bytes" when ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong data):
                    options = options with { LimitDataBytes = data };
                    break;
                case "--max-reservations" or "--reservation-ttl-seconds" or "--limit-duration-seconds" or "--limit-data-bytes":
                    throw new ArgumentException($"Invalid value for {option}: {value}.");
                default:
                    throw new ArgumentException($"Unknown option {option}.");
            }
        }

        return options with { Listen = listen.Count > 0 ? listen : options.Listen, Announce = announce };
    }
}
