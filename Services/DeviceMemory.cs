namespace MultiAudioRouter.Services;

// Identity and reconnect choices belong to the endpoint, not a routing preset.
public sealed record DevicePreference(string WindowsName = "", string Alias = "",
    bool Favorite = false, bool RestoreSelection = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => string.IsNullOrWhiteSpace(Alias) ? WindowsName : Alias;
}

internal sealed record OfflineDevice(string Id, string Label);

internal sealed class DeviceMemory
{
    private readonly Dictionary<string, DevicePreference> _entries = new(StringComparer.OrdinalIgnoreCase);

    public DeviceMemory(Dictionary<string, DevicePreference>? entries)
    {
        if (entries == null) return;
        foreach (var (id, entry) in entries)
            if (entry != null) _entries[id] = entry;
    }

    public DevicePreference Get(string id) => _entries.GetValueOrDefault(id) ?? new();

    public void Remember(string id, string windowsName, DevicePreference preference) =>
        _entries[id] = preference with { WindowsName = windowsName, Alias = preference.Alias?.Trim() ?? "" };

    public Dictionary<string, DevicePreference> Snapshot() => new(_entries, StringComparer.OrdinalIgnoreCase);

    public SavedDeviceProfile Restore(string id, SavedDeviceProfile saved, bool wasPresent)
    {
        var copy = saved.Clone();
        // Refreshing a live device must never turn off a manually selected output.
        copy.IsSelected &= wasPresent || Get(id).RestoreSelection;
        return copy;
    }

    public IEnumerable<OfflineDevice> Offline(IEnumerable<string> known, IEnumerable<string> connected)
    {
        foreach (string id in known.Except(connected, StringComparer.OrdinalIgnoreCase))
        {
            var entry = Get(id);
            string label = string.IsNullOrWhiteSpace(entry.Label) ? id : $"{entry.Label} · {id[^Math.Min(9, id.Length)..]}";
            yield return new OfflineDevice(id, label);
        }
    }

    public static SavedDeviceProfile Import(SavedDeviceProfile saved)
    {
        var copy = saved.Clone();
        copy.IsSelected = false;
        return copy;
    }
}
