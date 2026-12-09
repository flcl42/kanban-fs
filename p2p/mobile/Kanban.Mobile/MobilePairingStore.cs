using System.Text.Json;
using Kanban.Mobile.Core;

namespace Kanban.Mobile;

public sealed class MobilePairingStore : IPairingStore
{
    private const string IndexKey = "saved-pairings-v1";
    private sealed record Entry(string Id, string BoardName, string RunnerPeerId, string[] CircuitAddresses);
    public async Task<IReadOnlyList<SavedPairing>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        var entries = JsonSerializer.Deserialize<Entry[]>(Preferences.Get(IndexKey, "[]")) ?? [];
        var result = new List<SavedPairing>();
        foreach (var e in entries)
        {
            var raw = await SecureStorage.GetAsync("pairing-key:" + e.Id);
            if (string.IsNullOrEmpty(raw)) continue;
            try { result.Add(new(e.Id, e.BoardName, e.RunnerPeerId, e.CircuitAddresses, Convert.FromBase64String(raw))); }
            catch (FormatException) { }
        }
        return result;
    }
    public async Task SaveAsync(SavedPairing pairing, CancellationToken cancellationToken = default)
    {
        await SecureStorage.SetAsync("pairing-key:" + pairing.Id, Convert.ToBase64String(pairing.ClientPrivateKey));
        var entries = JsonSerializer.Deserialize<Entry[]>(Preferences.Get(IndexKey, "[]"))?.ToList() ?? [];
        entries.RemoveAll(x => x.Id == pairing.Id);
        entries.Insert(0, new(pairing.Id, pairing.BoardName, pairing.RunnerPeerId, pairing.CircuitAddresses.ToArray()));
        Preferences.Set(IndexKey, JsonSerializer.Serialize(entries));
    }
    public async Task RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        SecureStorage.Remove("pairing-key:" + id);
        var entries = JsonSerializer.Deserialize<Entry[]>(Preferences.Get(IndexKey, "[]"))?.Where(x => x.Id != id).ToArray() ?? [];
        Preferences.Set(IndexKey, JsonSerializer.Serialize(entries));
        await Task.CompletedTask;
    }
}
