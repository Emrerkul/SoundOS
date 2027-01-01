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

    public static AppSettings Load() => LoadFile(SettingsFilePath);

    internal static AppSettings LoadFile(string path)
    {
        if (!File.Exists(path)) return new AppSettings();
        var current = ReadFile(path);
        if (current != null) return current;

        // An older snapshot must not reactivate audio, startup or network access.
        var previous = ReadFile(path + ".bak") ?? new AppSettings();
        previous.AutoStartRouting = false;
        previous.AutoTriggerOnMultiBluetooth = false;
        previous.StartWithWindows = false;
        previous.CheckUpdatesDaily = false;
        previous.DownloadUpdates = false;
        previous.OfferedVersion = null;
        return previous;
    }

    private static AppSettings? ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
            if (settings == null) return null;

            settings.MasterVolumePercent = Math.Clamp(settings.MasterVolumePercent, 0, 100);
            settings.DeviceStates = NormalizeProfiles(settings.DeviceStates);
            var preferences = new Dictionary<string, DevicePreference>(StringComparer.OrdinalIgnoreCase);
            if (settings.DevicePreferences != null)
                foreach (var (id, pref) in settings.DevicePreferences)
                    if (!string.IsNullOrWhiteSpace(id) && pref != null)
                        preferences[id] = pref with { Alias = pref.Alias ?? "", WindowsName = pref.WindowsName ?? "" };
            settings.DevicePreferences = preferences;
            settings.Presets ??= new();
            settings.Presets.RemoveAll(p => p == null || string.IsNullOrWhiteSpace(p.Name) || p.Devices == null);
            foreach (var preset in settings.Presets)
                preset.Devices = NormalizeProfiles(preset.Devices);
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<string, SavedDeviceProfile> NormalizeProfiles(Dictionary<string, SavedDeviceProfile>? input)
    {
        var result = new Dictionary<string, SavedDeviceProfile>(StringComparer.OrdinalIgnoreCase);
        if (input == null) return result;
        foreach (var (id, profile) in input)
        {
            if (string.IsNullOrWhiteSpace(id) || profile == null) continue;
            profile.VolumePercent = Math.Clamp(profile.VolumePercent, 0, 200);
            profile.Pan = Math.Clamp(profile.Pan, -1, 1);
            profile.DelayMs = Math.Clamp(profile.DelayMs, 0, OutputStreamPipeline.MaxDelayMs);
            if (profile.EqBands is not { Length: EqualizerSampleProvider.BandCount })
                profile.EqBands = new float[EqualizerSampleProvider.BandCount];
            for (int i = 0; i < profile.EqBands.Length; i++)
                profile.EqBands[i] = Math.Clamp(profile.EqBands[i],
                    EqualizerSampleProvider.MinGainDb, EqualizerSampleProvider.MaxGainDb);
            result[id] = profile;
        }
        return result;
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
            // Keep exactly one prior readable generation. A damaged file must
            // never overwrite the working backup during the first recovery save.
            if (ReadFile(path) != null)
                File.Replace(tempPath, path, path + ".bak");
            else
                File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            SaveFailed?.Invoke(ex.Message);
        }
    }
}
