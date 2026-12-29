using System.Collections.ObjectModel;
using System.Windows.Input;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Models;
using MultiAudioRouter.Services;

namespace MultiAudioRouter.ViewModels;

public sealed class EqBandViewModel : ObservableObject
{
    private readonly Action<int, float> _onGainChanged;
    private double _gainDb;

    public EqBandViewModel(int index, string label, Action<int, float> onGainChanged)
    {
        Index = index;
        Label = label;
        _onGainChanged = onGainChanged;
    }

    public int Index { get; }

    public string Label { get; }

    public double GainDb
    {
        get => _gainDb;
        set
        {
            double clamped = Math.Clamp(Math.Round(value * 2.0) / 2.0, EqualizerSampleProvider.MinGainDb, EqualizerSampleProvider.MaxGainDb);
            if (SetProperty(ref _gainDb, clamped))
            {
                OnPropertyChanged(nameof(GainLabel));
                _onGainChanged(Index, (float)clamped);
            }
        }
    }

    public string GainLabel => GainDb > 0.05 ? $"+{GainDb:0.#}" : $"{GainDb:0.#}";

    public void SetSilently(double gainDb)
    {
        double clamped = Math.Clamp(Math.Round(gainDb * 2.0) / 2.0, EqualizerSampleProvider.MinGainDb, EqualizerSampleProvider.MaxGainDb);
        if (SetProperty(ref _gainDb, clamped, nameof(GainDb)))
        {
            OnPropertyChanged(nameof(GainLabel));
        }
    }
}

public sealed class OutputDeviceViewModel : ObservableObject
{
    private readonly Action<OutputDeviceViewModel> _onSelectionChanged;
    private readonly Action<OutputDeviceViewModel> _onVolumeChanged;
    private readonly Action<OutputDeviceViewModel> _onMuteChanged;
    private readonly Action<OutputDeviceViewModel> _onDelayChanged;
    private readonly Action<OutputDeviceViewModel> _onPanChanged;
    private readonly Action<OutputDeviceViewModel> _onMonoChanged;
    private readonly Action<OutputDeviceViewModel> _onEqChanged;
    private readonly Action<OutputDeviceViewModel, int, float> _onEqBandChanged;

    private AudioDeviceInfo _deviceInfo;
    private string _name;
    private string _formatSummary;
    private AudioDeviceType _deviceType;
    private bool _isPrimarySource;
    private bool _isSelected;
    private double _volumePercent = 100.0;
    private bool _isMuted;
    private int _delayMs;
    private double _pan;
    private bool _isMono;
    private bool _eqEnabled;
    private bool _isDspExpanded;
    private double _peakLevel;
    private string _healthBadgeText = string.Empty;
    private bool _hasHealthBadge;
    private bool _isStreamHealthy = true;
    private string? _errorText;
    private bool _suppressCallbacks;

    public OutputDeviceViewModel(
        AudioDeviceInfo device,
        Action<OutputDeviceViewModel> onSelectionChanged,
        Action<OutputDeviceViewModel> onVolumeChanged,
        Action<OutputDeviceViewModel> onMuteChanged,
        Action<OutputDeviceViewModel> onDelayChanged,
        Action<OutputDeviceViewModel> onPanChanged,
        Action<OutputDeviceViewModel> onMonoChanged,
        Action<OutputDeviceViewModel> onEqChanged,
        Action<OutputDeviceViewModel, int, float> onEqBandChanged)
    {
        _deviceInfo = device;
        Id = device.Id;
        _name = device.FriendlyName;
        _formatSummary = device.FormatSummary;
        _deviceType = device.DeviceType;

        _onSelectionChanged = onSelectionChanged;
        _onVolumeChanged = onVolumeChanged;
        _onMuteChanged = onMuteChanged;
        _onDelayChanged = onDelayChanged;
        _onPanChanged = onPanChanged;
        _onMonoChanged = onMonoChanged;
        _onEqChanged = onEqChanged;
        _onEqBandChanged = onEqBandChanged;

        EqBands = new ObservableCollection<EqBandViewModel>();
        for (int i = 0; i < EqualizerSampleProvider.BandCount; i++)
        {
            EqBands.Add(new EqBandViewModel(i, EqualizerSampleProvider.BandLabels[i], OnSingleBandChanged));
        }

        ToggleMuteCommand = new RelayCommand(() => IsMuted = !IsMuted);
        ToggleDspPanelCommand = new RelayCommand(() => IsDspExpanded = !IsDspExpanded);
        SetPanLeftCommand = new RelayCommand(() => Pan = -1.0);
        SetPanCenterCommand = new RelayCommand(() => Pan = 0.0);
        SetPanRightCommand = new RelayCommand(() => Pan = 1.0);
        ApplyEqPresetCommand = new RelayCommand(p => ApplyEqPreset(p as string ?? "Flat"));
    }

    public string Id { get; }

    public ICommand ToggleMuteCommand { get; }
    public ICommand ToggleDspPanelCommand { get; }
    public ICommand SetPanLeftCommand { get; }
    public ICommand SetPanCenterCommand { get; }
    public ICommand SetPanRightCommand { get; }
    public ICommand ApplyEqPresetCommand { get; }

    public ObservableCollection<EqBandViewModel> EqBands { get; }

    public string WindowsName => _deviceInfo.FriendlyName;
    private bool _isFavorite;
    public bool IsFavorite => _isFavorite;

    internal void ApplyPreference(DevicePreference preference)
    {
        _deviceInfo.SetAlias(preference.Alias);
        Name = _deviceInfo.PreferredName;
        SetProperty(ref _isFavorite, preference.Favorite, nameof(IsFavorite));
    }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string FormatSummary
    {
        get => _formatSummary;
        set => SetProperty(ref _formatSummary, value);
    }

    public AudioDeviceType DeviceType
    {
        get => _deviceType;
        set => SetProperty(ref _deviceType, value);
    }

    public bool IsPrimarySource
    {
        get => _isPrimarySource;
        set
        {
            if (SetProperty(ref _isPrimarySource, value))
            {
                if (value && _isSelected)
                {
                    SetSelectionSilently(false);
                }

                if (value)
                {
                    IsDspExpanded = false;
                }

                OnPropertyChanged(nameof(CanSelectAsOutput));
                OnPropertyChanged(nameof(AreControlsEnabled));
            }
        }
    }

    public bool CanSelectAsOutput => !IsPrimarySource;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            bool effectiveValue = IsPrimarySource ? false : value;
            if (SetProperty(ref _isSelected, effectiveValue))
            {
                if (effectiveValue)
                {
                    ErrorText = null;
                }

                OnPropertyChanged(nameof(AreControlsEnabled));
                if (!_suppressCallbacks)
                {
                    _onSelectionChanged(this);
                }
            }
        }
    }

    public bool AreControlsEnabled => !IsPrimarySource && IsSelected;

    /// <summary>
    /// Volume from 0% to 200% (above 100% engages smooth soft-knee boost limiter).
    /// </summary>
    public double VolumePercent
    {
        get => _volumePercent;
        set
        {
            double clamped = Math.Clamp(Math.Round(value), 0.0, 200.0);
            if (SetProperty(ref _volumePercent, clamped))
            {
                OnPropertyChanged(nameof(VolumeLabel));
                OnPropertyChanged(nameof(IsBoosted));
                if (!_suppressCallbacks)
                {
                    _onVolumeChanged(this);
                }
            }
        }
    }

    public string VolumeLabel => $"{VolumePercent:0}%";

    public bool IsBoosted => VolumePercent > 100.5;

    public float VolumeScalar => (float)(VolumePercent / 100.0);

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
            {
                if (!_suppressCallbacks)
                {
                    _onMuteChanged(this);
                }
            }
        }
    }

    /// <summary>
    /// Click-free latency compensation from 0 ms to 1000 ms.
    /// </summary>
    public int DelayMs
    {
        get => _delayMs;
        set
        {
            int clamped = Math.Clamp(value, 0, OutputStreamPipeline.MaxDelayMs);
            if (SetProperty(ref _delayMs, clamped))
            {
                OnPropertyChanged(nameof(DelayLabel));
                if (!_suppressCallbacks)
                {
                    _onDelayChanged(this);
                }
            }
        }
    }

    public string DelayLabel => $"{DelayMs} ms";

    /// <summary>
    /// Stereo pan / ear separation: -1.0 (Left only), 0.0 (Center), +1.0 (Right only).
    /// </summary>
    public double Pan
    {
        get => _pan;
        set
        {
            double clamped = Math.Clamp(Math.Round(value * 20.0) / 20.0, -1.0, 1.0);
            if (SetProperty(ref _pan, clamped))
            {
                OnPropertyChanged(nameof(PanLabel));
                if (!_suppressCallbacks)
                {
                    _onPanChanged(this);
                }
            }
        }
    }

    public string PanLabel => Pan switch
    {
        <= -0.95 => "L",
        >= 0.95 => "R",
        < -0.04 => $"L{Math.Abs(Pan) * 100:0}",
        > 0.04 => $"R{Pan * 100:0}",
        _ => "C"
    };

    public bool IsMono
    {
        get => _isMono;
        set
        {
            if (SetProperty(ref _isMono, value))
            {
                if (!_suppressCallbacks)
                {
                    _onMonoChanged(this);
                }
            }
        }
    }

    public bool EqEnabled
    {
        get => _eqEnabled;
        set
        {
            if (SetProperty(ref _eqEnabled, value))
            {
                if (!_suppressCallbacks)
                {
                    _onEqChanged(this);
                }
            }
        }
    }

    public bool IsDspExpanded
    {
        get => _isDspExpanded;
        set => SetProperty(ref _isDspExpanded, value);
    }

    public double PeakLevel
    {
        get => _peakLevel;
        private set => SetProperty(ref _peakLevel, value);
    }

    public string HealthBadgeText
    {
        get => _healthBadgeText;
        private set => SetProperty(ref _healthBadgeText, value);
    }

    public bool HasHealthBadge
    {
        get => _hasHealthBadge;
        private set => SetProperty(ref _hasHealthBadge, value);
    }

    public bool IsStreamHealthy
    {
        get => _isStreamHealthy;
        private set => SetProperty(ref _isStreamHealthy, value);
    }

    public string? ErrorText
    {
        get => _errorText;
        set => SetProperty(ref _errorText, value);
    }

    public float[] GetEqBandsArray()
    {
        var arr = new float[EqualizerSampleProvider.BandCount];
        for (int i = 0; i < EqBands.Count && i < arr.Length; i++)
        {
            arr[i] = (float)EqBands[i].GainDb;
        }

        return arr;
    }

    public OutputDeviceSettings ToEngineSettings() => new(
        Volume: VolumeScalar,
        IsMuted: IsMuted,
        DelayMs: DelayMs,
        Pan: (float)Pan,
        IsMono: IsMono,
        EqEnabled: EqEnabled,
        EqBands: GetEqBandsArray());

    public SavedDeviceProfile ToSavedProfile() => new()
    {
        IsSelected = IsSelected,
        VolumePercent = VolumePercent,
        IsMuted = IsMuted,
        DelayMs = DelayMs,
        Pan = Pan,
        IsMono = IsMono,
        EqEnabled = EqEnabled,
        EqBands = GetEqBandsArray()
    };

    public void UpdateTelemetry(float peak, double bufferedMs, long underruns, bool showHealth)
    {
        PeakLevel = Math.Clamp(peak, 0f, 1f);
        HasHealthBadge = showHealth;
        if (showHealth)
        {
            IsStreamHealthy = bufferedMs >= 15.0 && bufferedMs <= 280.0;
            HealthBadgeText = underruns > 0
                ? $"{bufferedMs:0} ms · {underruns}!"
                : $"{bufferedMs:0} ms";
        }
        else
        {
            HealthBadgeText = string.Empty;
        }
    }

    public void ClearTelemetry()
    {
        PeakLevel = 0.0;
        HasHealthBadge = false;
        HealthBadgeText = string.Empty;
    }

    public void UpdateMetadata(AudioDeviceInfo info)
    {
        _deviceInfo = info;
        Name = info.PreferredName;
        FormatSummary = info.FormatSummary;
        DeviceType = info.DeviceType;
    }

    public void RefreshLocalizedProperties()
    {
        FormatSummary = _deviceInfo.FormatSummary;
    }

    public void SetSelectionSilently(bool isSelected)
    {
        _suppressCallbacks = true;
        try
        {
            IsSelected = isSelected;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void RestoreSettingsSilently(SavedDeviceProfile profile)
    {
        _suppressCallbacks = true;
        try
        {
            VolumePercent = profile.VolumePercent;
            IsMuted = profile.IsMuted;
            DelayMs = profile.DelayMs;
            Pan = profile.Pan;
            IsMono = profile.IsMono;
            EqEnabled = profile.EqEnabled;

            for (int i = 0; i < EqBands.Count; i++)
            {
                double val = profile.EqBands is not null && i < profile.EqBands.Length ? profile.EqBands[i] : 0.0;
                EqBands[i].SetSilently(val);
            }

            IsSelected = !IsPrimarySource && profile.IsSelected;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    private void OnSingleBandChanged(int bandIndex, float gainDb)
    {
        if (!_suppressCallbacks)
        {
            if (!_eqEnabled && Math.Abs(gainDb) >= 0.1f)
            {
                _eqEnabled = true;
                OnPropertyChanged(nameof(EqEnabled));
                _onEqChanged(this);
                return;
            }

            _onEqBandChanged(this, bandIndex, gainDb);
        }
    }

    private void ApplyEqPreset(string presetName)
    {
        float[] bands = EqualizerSampleProvider.GetPresetBands(presetName);
        _suppressCallbacks = true;
        try
        {
            for (int i = 0; i < EqBands.Count && i < bands.Length; i++)
            {
                EqBands[i].SetSilently(bands[i]);
            }

            bool shouldEnable = !string.Equals(presetName, "Flat", StringComparison.OrdinalIgnoreCase);
            _eqEnabled = shouldEnable;
            OnPropertyChanged(nameof(EqEnabled));
        }
        finally
        {
            _suppressCallbacks = false;
        }

        _onEqChanged(this);
    }
}
