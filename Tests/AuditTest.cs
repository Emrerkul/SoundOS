using MultiAudioRouter.Services;
using MultiAudioRouter.ViewModels;

internal static class AuditTest
{
    public static void Run(Action<bool, string> check)
    {
        var settings = new AppSettings { MasterVolumePercent = 25 };
        var states = new Dictionary<string, SavedDeviceProfile> { ["BT"] = new() { DelayMs = 12 } };
        var memory = new DeviceMemory(null);
        settings.PublishDevices(states, memory);
        var pending = settings.CaptureForSave();
        states["BT"] = new() { DelayMs = 50 };
        settings.MasterVolumePercent = 75;
        settings.PublishDevices(states, memory);
        check(pending.MasterVolumePercent == 25 && pending.DeviceStates["bt"].DelayMs == 12 &&
              settings.DeviceStates["BT"].DelayMs == 50, "Pending settings retain the published generation");
        for (int tab = 0; tab <= 5; tab++)
        {
            bool ok = true;
            for (int mask = 0; mask < 16; mask++)
            {
                bool visible = (mask & 1) != 0;
                bool expected = visible && ((tab == 0 && (mask & 2) != 0) ||
                    (tab == 2 && (mask & 4) != 0) || (tab == 3 && (mask & 8) != 0));
                ok &= MainViewModel.NeedsMeter(visible, tab, (mask & 2) != 0,
                    (mask & 4) != 0, (mask & 8) != 0) == expected;
            }
            check(ok, $"Meter activity tab {tab} across visibility and streams");
        }
    }
}
