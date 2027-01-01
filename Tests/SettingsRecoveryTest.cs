using System.IO;
using MultiAudioRouter.Services;

internal static class SettingsRecoveryTest
{
    public static void Run(Action<bool,string> check)
    {
        var dir = Directory.CreateTempSubdirectory("SoundOS-recovery-");
        var path = Path.Combine(dir.FullName, "settings.json");
        try
        {
            SettingsService.WriteFile(new AppSettings {
                MasterVolumePercent = 39, AutoStartRouting = true, AutoTriggerOnMultiBluetooth = true,
                CheckUpdatesDaily = true, DownloadUpdates = true, StartWithWindows = true
            }, path);
            SettingsService.WriteFile(new AppSettings { MasterVolumePercent = 74 }, path);
            File.WriteAllText(path, "{broken");
            var recovered = SettingsService.LoadFile(path);
            check(recovered.MasterVolumePercent == 39, "recover previous readable settings");
            check(!recovered.AutoStartRouting && !recovered.AutoTriggerOnMultiBluetooth &&
                !recovered.CheckUpdatesDaily && !recovered.DownloadUpdates && !recovered.StartWithWindows,
                "recovery does not automatically reactivate audio or networking");
            SettingsService.WriteFile(new AppSettings { MasterVolumePercent = 56 }, path);
            File.WriteAllText(path, "null");
            check(SettingsService.LoadFile(path).MasterVolumePercent == 39, "damaged generation cannot replace backup");
            File.WriteAllText(path, """
                {"DeviceStates":{"bad":null,"BT":{"VolumePercent":-50,"DelayMs":5000,"Pan":2,"EqBands":null}},
                 "DevicePreferences":{"bad":null,"BT":{"Alias":"headset"}},
                 "Presets":[null,{"Name":"bad","Devices":null},{"Name":"ok","Devices":{"BT":{"DelayMs":45}}}]}
                """);
            var clean = SettingsService.LoadFile(path);
            check(clean.DeviceStates.Count == 1 && clean.DeviceStates.TryGetValue("bt", out var bt) &&
                bt.VolumePercent == 0 && bt.DelayMs == 1000 && bt.Pan == 1 && bt.EqBands.Length == 10,
                "sanitize damaged device settings and restore ID comparer");
            check(clean.Presets.Count == 1 && clean.Presets[0].Devices["bt"].DelayMs == 45 &&
                clean.DevicePreferences.Count == 1 && clean.DevicePreferences["bt"].Alias == "headset",
                "preserve valid presets and device names while removing broken entries");
            File.Delete(path);
            check(SettingsService.LoadFile(path).MasterVolumePercent == 100, "explicit settings removal starts fresh");
        }
        finally { dir.Delete(true); }
    }
}
