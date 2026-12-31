using System.IO;
using System.Text.Json;
using MultiAudioRouter.Audio;

namespace MultiAudioRouter.Services;

public sealed class SavedDeviceProfile
{
    public bool IsSelected { get; set; }
    public double VolumePercent { get; set; } = 100.0;
    public bool IsMuted { get; set; }
    public int DelayMs { get; set; }
    public double Pan { get; set; }
    public bool IsMono { get; set; }
    public bool EqEnabled { get; set; }
    public float[] EqBands { get; set; } = new float[EqualizerSampleProvider.BandCount];

    public SavedDeviceProfile Clone() => new()
    {
        IsSelected = IsSelected,
        VolumePercent = VolumePercent,
        IsMuted = IsMuted,
        DelayMs = DelayMs,
        Pan = Pan,
        IsMono = IsMono,
        EqEnabled = EqEnabled,
        EqBands = EqBands is { Length: EqualizerSampleProvider.BandCount }
            ? (float[])EqBands.Clone()
            : new float[EqualizerSampleProvider.BandCount]
    };
}

public sealed class RoutingPreset
{
    public override string ToString() => Name;

    public string Name { get; set; } = string.Empty;
    public string? SourceDeviceId { get; set; }
    public Dictionary<string, SavedDeviceProfile> Devices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class AppSettings
{
    // The UI replaces published collections and profiles, including preset and EQ data.
    // Never edit published objects in place while a delayed write can still read them.
    internal AppSettings CaptureForSave() => (AppSettings)MemberwiseClone();

    internal void PublishDevices(Dictionary<string, SavedDeviceProfile> states, DeviceMemory memory)
    {
        DevicePreferences = memory.Snapshot();
        DeviceStates = new(states, StringComparer.OrdinalIgnoreCase);
    }

    public string? LanguageCode { get; set; }
    public string? ThemeMode { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool TipDismissed { get; set; }
    public bool StartWithWindows { get; set; }
    public double MasterVolumePercent { get; set; } = 100;
    public bool MasterMuted { get; set; }
    public bool MiniPanelPinned { get; set; }
    public bool AutoStartRouting { get; set; }
    public bool AutoTriggerOnMultiBluetooth { get; set; }
    public bool CheckUpdatesDaily { get; set; }
    public bool DownloadUpdates { get; set; }
    public bool IncludeBeta { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public DateTimeOffset? LastUpdateAttempt { get; set; }
    public string? OfferedVersion { get; set; }
    public bool HotkeysEnabled { get; set; } = true;
    public string? SelectedSourceDeviceId { get; set; }
    public Dictionary<string, SavedDeviceProfile> DeviceStates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DevicePreference> DevicePreferences { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<RoutingPreset> Presets { get; set; } = new();
    public int NoiseSuppressionLevel { get; set; } = (int)Audio.NoiseSuppressionLevel.Medium;
    public string? LastLanHostIp { get; set; }
}

/// <summary>
/// Persists user preferences, per-device DSP/delay/volume states, and routing presets
/// in %AppData%\SoundOS\settings.json with debounced writes to avoid disk I/O spikes during slider drags.
/// </summary>
public static class SettingsService
{
    public static event Action<string>? SaveFailed;
    private static readonly object SaveLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SoundOS");

    internal static readonly string SettingsFilePath = Path.Combine(SettingsDirectory, "settings.json");
    private static System.Threading.Timer? _debounceTimer;
    private static AppSettings? _pendingSettings;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                {
                    loaded.DeviceStates ??= new Dictionary<string, SavedDeviceProfile>(StringComparer.OrdinalIgnoreCase);
                    loaded.Presets ??= new List<RoutingPreset>();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if file is missing or malformed.
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        lock (SaveLock)
        {
            _pendingSettings = null;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            WriteNowLocked(settings);
        }
    }

    public static void SaveDebounced(AppSettings settings, int delayMs = 450)
    {
        lock (SaveLock)
        {
            _pendingSettings = settings.CaptureForSave();
            _debounceTimer ??= new System.Threading.Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
            _debounceTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    public static void FlushPending()
    {
        lock (SaveLock)
        {
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            if (_pendingSettings is not null)
            {
                WriteNowLocked(_pendingSettings);
                _pendingSettings = null;
            }
        }
    }

    private static void OnDebounceElapsed(object? state)
    {
        lock (SaveLock)
        {
            if (_pendingSettings is not null)
            {
                WriteNowLocked(_pendingSettings);
                _pendingSettings = null;
            }
        }
    }

    private static void WriteNowLocked(AppSettings settings) => WriteFile(settings, SettingsFilePath);

    internal static void WriteFile(AppSettings settings, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            SaveFailed?.Invoke(ex.Message);
        }
    }
}
