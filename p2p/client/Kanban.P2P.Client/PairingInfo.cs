namespace Kanban.P2P.Client;

/// <summary>
/// The pairing URI carried by the QR code:
/// aikanban://pair?v=1&amp;n=&lt;board&gt;&amp;p=&lt;runner peer id&gt;&amp;a=&lt;circuit addr&gt;...&amp;k=&lt;client key&gt;
/// </summary>
public sealed record PairingInfo(
    string BoardName,
    string RunnerPeerId,
    IReadOnlyList<string> CircuitAddresses,
    /// <summary>libp2p protobuf PrivateKey bytes (Ed25519).</summary>
    byte[] ClientPrivateKey)
{
    public const string Scheme = "aikanban";
    public const string Host = "pair";
    public const int Version = 1;

    public static bool TryParse(string? text, out PairingInfo? pairing, out string? error)
    {
        pairing = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri))
        {
            error = "Not a URI.";
            return false;
        }
        if (!string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Expected {Scheme}://{Host}.";
            return false;
        }

        string? version = null, name = null, peer = null, key = null;
        List<string> addresses = [];
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string k = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            string v = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            switch (k)
            {
                case "v": version = v; break;
                case "n": name = v; break;
                case "p": peer = v; break;
                case "a": if (v.Length > 0) addresses.Add(v); break;
                case "k": key = v; break;
            }
        }

        if (version != Version.ToString())
        {
            error = $"Unsupported pairing version '{version}'.";
            return false;
        }
        if (string.IsNullOrEmpty(peer) || addresses.Count == 0 || string.IsNullOrEmpty(key))
        {
            error = "The pairing code is missing the runner peer id, a relay address, or the key.";
            return false;
        }
        byte[] keyBytes;
        try
        {
            keyBytes = FromBase64Url(key);
        }
        catch (FormatException)
        {
            error = "The pairing key is not valid base64url.";
            return false;
        }

        pairing = new PairingInfo(name ?? "board", peer, addresses, keyBytes);
        return true;
    }

    public static PairingInfo Parse(string text) =>
        TryParse(text, out PairingInfo? pairing, out string? error) ? pairing! : throw new FormatException(error);

    public string ToUri()
    {
        IEnumerable<string> query = new[] { $"v={Version}", $"n={Uri.EscapeDataString(BoardName)}", $"p={Uri.EscapeDataString(RunnerPeerId)}" }
            .Concat(CircuitAddresses.Select(a => $"a={Uri.EscapeDataString(a)}"))
            .Append($"k={Uri.EscapeDataString(ToBase64Url(ClientPrivateKey))}");
        return $"{Scheme}://{Host}?{string.Join('&', query)}";
    }

    public static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string text)
    {
        string s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
