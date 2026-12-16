using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MultiAudioRouter.Services;

/// <summary>
/// Registers an explicit Windows AppUserModelID (AUMID) and notification icon URI
/// in HKCU so Windows 10/11 displays the crisp SoundOS icon in toast/tray notifications
/// rather than a stale cached shell icon.
/// </summary>
public static class AppIdentityService
{
    public const string AppUserModelId = "SoundOS.Desktop";

    public static void Register()
    {
        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch
        {
            // Ignore on older/restricted environments.
        }

        try
        {
            string iconPath = EnsureLocalIconFile();
            if (string.IsNullOrEmpty(iconPath))
            {
                return;
            }

            using RegistryKey key = Registry.CurrentUser.CreateSubKey(
                $@"Software\Classes\AppUserModelId\{AppUserModelId}");
            key.SetValue("DisplayName", "SoundOS", RegistryValueKind.String);
            key.SetValue("IconUri", iconPath, RegistryValueKind.String);
            key.SetValue("IconBackgroundColor", "0", RegistryValueKind.String);
        }
        catch
        {
            // Never block app startup if registry or AppData is unavailable.
        }
    }

    private static string EnsureLocalIconFile()
    {
        string appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoundOS");
        Directory.CreateDirectory(appDataDir);

        string iconPath = Path.Combine(appDataDir, "SoundOS.ico");

        var uri = new Uri("pack://application:,,,/SoundOS;component/Assets/SoundOS.ico", UriKind.Absolute);
        var streamInfo = System.Windows.Application.GetResourceStream(uri);
        if (streamInfo?.Stream is null)
        {
            return File.Exists(iconPath) ? iconPath : string.Empty;
        }

        using Stream resourceStream = streamInfo.Stream;
        using var ms = new MemoryStream();
        resourceStream.CopyTo(ms);
        byte[] iconBytes = ms.ToArray();

        if (!File.Exists(iconPath) || new FileInfo(iconPath).Length != iconBytes.Length)
        {
            File.WriteAllBytes(iconPath, iconBytes);
        }

        return iconPath;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);
}
