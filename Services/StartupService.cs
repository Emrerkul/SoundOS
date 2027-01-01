using Microsoft.Win32;

namespace MultiAudioRouter.Services;

/// <summary>
/// Manages optional "Start with Windows" registration under HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// Launches SoundOS minimized to system tray via the --minimized flag.
/// </summary>
public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SoundOS";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            object? val = key?.GetValue(ValueName);
            return val is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static void SyncCurrentPathIfEnabled()
    {
        if (IsEnabled())
        {
            _ = SetEnabled(true);
        }
    }

    internal static bool TryChange(bool enabled, AppSettings settings, Func<bool, bool> register)
    {
        if (!register(enabled)) return false;
        settings.StartWithWindows = enabled;
        return true;
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return false;
                }

                key.DeleteValue("SplitWave", throwOnMissingValue: false);
                key.SetValue(ValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                key.DeleteValue("SplitWave", throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
