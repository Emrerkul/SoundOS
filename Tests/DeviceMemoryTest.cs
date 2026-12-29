using System.Text.Json;
using MultiAudioRouter.Services;

internal static class DeviceMemoryTest
{
    public static void Run(Action<bool,string> check)
    {
        var legacy = JsonSerializer.Deserialize<AppSettings>("{}")!;
        var memory = new DeviceMemory(legacy.DevicePreferences);
        var settings = new SavedDeviceProfile { IsSelected = true, VolumePercent = 65, DelayMs = 32,
            IsMuted = true, IsMono = true, Pan = -0.2, EqEnabled = true };
        settings.EqBands[2] = 3;
        check(memory.Restore("A", settings, false).IsSelected, "previous versions restore selected devices");
        memory.Remember("A", "Windows", new DevicePreference("", "  Desk  ", true, false));
        check(memory.Get("a").Label == "Desk" && memory.Get("a").Favorite, "device alias and favorite ignore ID casing");
        check(!memory.Restore("A", settings, false).IsSelected, "manual reconnect stays deselected");
        check(memory.Restore("A", settings, true).IsSelected, "manual selection survives device list refresh");
        check(!memory.Restore("B", new SavedDeviceProfile(), false).IsSelected, "unselected outputs stay off");
        var offline = memory.Offline(new[] { "A", "B" }, new[] { "b" }).Single();
        check(offline.Id == "A" && offline.Label.Contains("Desk"), "only offline records offered for import");
        var imported = DeviceMemory.Import(settings);
        check(!imported.IsSelected && settings.IsSelected && imported.IsMuted && imported.IsMono &&
            imported.DelayMs == 32 && imported.VolumePercent == 65 && imported.Pan == -0.2 &&
            imported.EqEnabled && imported.EqBands[2] == 3, "import restores DSP without activating output");
        imported.EqBands[2] = 0;
        check(settings.EqBands[2] == 3, "import does not share EQ buffers");
        legacy.DevicePreferences = memory.Snapshot();
        var roundTrip = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(legacy))!;
        check(new DeviceMemory(roundTrip.DevicePreferences).Get("a") == memory.Get("A"), "device memory persists with settings");
        memory.Remember("A", "Windows", new DevicePreference());
        check(memory.Get("A").Label == "Windows" && !memory.Get("A").Favorite &&
            memory.Get("A").RestoreSelection && legacy.DevicePreferences["A"].Favorite, "reset leaves existing snapshots intact");
    }
}
