using System.Security.Cryptography;
using Google.Protobuf;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;

namespace Kanban.P2P.Transport;

public static class P2pIdentity
{
    public static Identity FromPrivateKey(byte[] bytes)
    {
        PrivateKey key = PrivateKey.Parser.ParseFrom(bytes);
        if (key.Type != KeyType.Ed25519 || key.Data.Length != 64)
            throw new FormatException("Expected a libp2p Ed25519 key containing a 32-byte seed and a 32-byte public key.");

        byte[] seed = key.Data.Span[..32].ToArray();
        try
        {
            Identity identity = new(seed);
            if (!CryptographicOperations.FixedTimeEquals(identity.PublicKey.Data.Span, key.Data.Span[32..]))
                throw new FormatException("The Ed25519 public key does not match the private seed.");
            return identity;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    public static byte[] ExportPrivateKey(Identity identity)
    {
        if (identity.PrivateKey is not { Type: KeyType.Ed25519 } key || key.Data.Length < 32)
            throw new ArgumentException("Expected an Ed25519 private key.", nameof(identity));

        byte[] data = new byte[64];
        key.Data.Span[..32].CopyTo(data);
        identity.PublicKey.Data.Span.CopyTo(data.AsSpan(32));
        try
        {
            return new PrivateKey { Type = KeyType.Ed25519, Data = ByteString.CopyFrom(data) }.ToByteArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    public static Identity LoadOrCreate(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
            return FromPrivateKey(File.ReadAllBytes(path));

        Identity identity = new();
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
                file.Write(ExportPrivateKey(identity));

            // Publish only after the key is complete. A concurrent starter may have created it first.
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { return FromPrivateKey(File.ReadAllBytes(path)); }
            return identity;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
