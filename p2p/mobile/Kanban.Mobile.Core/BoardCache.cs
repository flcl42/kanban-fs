using System.Text.Json;
using System.Text.Json.Serialization;
using Kanban.P2P.Client;

namespace Kanban.Mobile.Core;

/// <summary>Last board seen per runner, so the app opens on real cards while the relay connection comes up.</summary>
public sealed class BoardCache(string directory)
{
    private string PathFor(string runnerPeerId) => Path.Combine(directory, "board-" + string.Concat(runnerPeerId.Where(char.IsLetterOrDigit)) + ".json");

    public BoardSnapshot? Load(string runnerPeerId)
    {
        try
        {
            string path = PathFor(runnerPeerId);
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), CacheJson.Default.BoardSnapshot) : null;
        }
        catch { return null; }
    }

    public DateTimeOffset? SavedAt(string runnerPeerId)
    {
        string path = PathFor(runnerPeerId);
        return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
    }

    public void Remove(string runnerPeerId)
    {
        try { File.Delete(PathFor(runnerPeerId)); } catch { }
    }

    public void Save(string runnerPeerId, BoardSnapshot board)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string path = PathFor(runnerPeerId), temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(board, CacheJson.Default.BoardSnapshot));
            File.Move(temp, path, overwrite: true);
        }
        catch { }
    }
}

[JsonSerializable(typeof(BoardSnapshot))]
internal sealed partial class CacheJson : JsonSerializerContext;
