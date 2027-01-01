using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows.Input;
using System.Windows.Threading;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Models;
using MultiAudioRouter.Services;

namespace MultiAudioRouter.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AudioRouterEngine _engine;
    private readonly AppAudioPolicyService _appPolicyService;
    private readonly SyncAssistantService _syncAssistant;
    private readonly Dispatcher _dispatcher;
    private readonly AppSettings _settings;
    private readonly DeviceMemory _memory;
    private readonly DeviceTransition _transition = new();
    private readonly Dictionary<string, string> _missingOutputs = new(StringComparer.OrdinalIgnoreCase);
    private volatile string? _requestedSource;
    public bool IsSourceMissing => _transition.WaitingFor != null;
    public string DeviceNotice => IsSourceMissing ? LocalizationService.Instance["safe.missing"]
        : _transition.Paused ? LocalizationService.Instance["safe.returned"]
        : _missingOutputs.Count == 0 ? "" : LocalizationService.Instance["safe.lost"] + " · " + string.Join(", ", _missingOutputs.Values);

    private void ConfirmSource()
    {
        if (_transition.Paused && !IsRouting)
        {
            _statusKey = "status.idlePrompt";
            _statusArg = null;
            StatusText = LocalizationService.Instance[_statusKey];
            HasStatusError = false;
        }
        _missingOutputs.Clear();
        _transition.ConfirmSelection();
        NotifyTransition();
    }

    private void NotifyTransition()
    {
        OnPropertyChanged(nameof(DeviceNotice));
        OnPropertyChanged(nameof(IsSourceMissing));
        ToggleRoutingCommand.RaiseCanExecuteChanged();
    }

    private readonly Dictionary<string, SavedDeviceProfile> _savedStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly RefreshQueue _deviceRefresh = new();
    private readonly SemaphoreSlim _audioOpGate = new(1, 1);
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _tabRefresh;

    private AudioDeviceInfo? _selectedSourceDevice;
    private bool _isRouting;
    private bool _minimizeToTray = true;
    private bool _startWithWindows;
    private bool _autoStartRouting;
    private bool _autoTriggerOnMultiBluetooth;
    private bool _hotkeysEnabled = true;
    private bool _isTipVisible = true;
    private string _statusText = string.Empty;
    private string _statusKey = "status.idlePrompt";
    private string? _statusArg;
    private bool _hasStatusError;
    private int _selectedTabIndex;
    private bool _isRefreshing;
    private bool _isWindowVisible = true;
    private bool _initialAutoStartDone;
    private string _languageSearchQuery = string.Empty;
    private bool _isLanguagePopupOpen;
    private IReadOnlyList<string> _conflictingPinnedApps = Array.Empty<string>();

    // Smart Bluetooth Source Hint
    private string? _suggestedBluetoothSourceId;
    private string _smartBluetoothHintText = string.Empty;

    // Presets
    private string _newPresetName = string.Empty;
    private RoutingPreset? _selectedPreset;

    // Sync Assistant
    private bool _isClickTestRunning;
    private bool _isAutoSyncRunning;
    private string _syncStatusText = string.Empty;
    private bool _isSyncPanelExpanded;

    // Single-App Process Loopback banner
    private string? _sharedAppName;
    private uint? _sharedAppPid;

    // Embedded Third-Party Notices viewer
    private bool _isLicenseExpanded;
    private string? _thirdPartyNoticesText;

    private volatile bool _disposed;

    public MainViewModel(
        AudioRouterEngine engine,
        AppAudioPolicyService appPolicyService,
        AppAudioSessionService appSessionService,
        SyncAssistantService syncAssistant,
        MicNoiseSuppressorService micDenoiserService,
        LanDeviceConnectService lanMixerService,
        Dispatcher dispatcher,
        AppSettings settings)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _appPolicyService = appPolicyService ?? throw new ArgumentNullException(nameof(appPolicyService));
        _syncAssistant = syncAssistant ?? throw new ArgumentNullException(nameof(syncAssistant));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _settings = settings ?? new AppSettings();
        MasterVolume = new MasterVolumeViewModel(_settings.MasterVolumePercent, _settings.MasterMuted, OnMasterVolumeChanged);
        _memory = new DeviceMemory(_settings.DevicePreferences);

        _minimizeToTray = _settings.MinimizeToTray;
        _startWithWindows = StartupService.IsEnabled();
        _autoStartRouting = _settings.AutoStartRouting;
        _autoTriggerOnMultiBluetooth = _settings.AutoTriggerOnMultiBluetooth;
        _hotkeysEnabled = _settings.HotkeysEnabled;
        _isTipVisible = !_settings.TipDismissed;
        _statusText = LocalizationService.Instance[_statusKey];

        // Load persisted per-device DSP/volume/delay states
        foreach (var kvp in _settings.DeviceStates)
        {
            if (kvp.Value is not null)
            {
                _savedStates[kvp.Key] = kvp.Value.Clone();
            }
        }

        AppRouting = new AppRoutingViewModel(engine, appPolicyService, appSessionService, dispatcher);
        MicDenoiser = new MicDenoiserViewModel(micDenoiserService, engine, _settings, dispatcher);
        LanMixer = new LanMixerViewModel(lanMixerService, engine, _settings, dispatcher);

        SourceDevices = new ObservableCollection<AudioDeviceInfo>();
        OutputDevices = new ObservableCollection<OutputDeviceViewModel>();
        FilteredLanguages = new ObservableCollection<LanguageInfo>(LanguageManifest.All);
        Presets = new ObservableCollection<RoutingPreset>(_settings.Presets);

        ToggleRoutingCommand = new RelayCommand(ToggleRouting, () => IsRouting || SelectedSourceDevice != null);
        RefreshDevicesCommand = new RelayCommand(RefreshDevices);
        SelectMultiOutputTabCommand = new RelayCommand(() => SelectedTabIndex = 0);
        SelectAppRoutingTabCommand = new RelayCommand(() => SelectedTabIndex = 1);
        SelectMicDenoiserTabCommand = new RelayCommand(() => SelectedTabIndex = 2);
        SelectLanMixerTabCommand = new RelayCommand(() => SelectedTabIndex = 3);
        SelectDiagnosticsCommand = new RelayCommand(() => SelectedTabIndex = 5);
        SelectSettingsTabCommand = new RelayCommand(() => SelectedTabIndex = 4);
        ToggleLanguagePopupCommand = new RelayCommand(() => IsLanguagePopupOpen = !IsLanguagePopupOpen);
        SelectLanguageCommand = new RelayCommand(SelectLanguage);
        ToggleThemeCommand = new RelayCommand(ToggleTheme);
        SetDarkThemeCommand = new RelayCommand(() => SetTheme(AppTheme.Dark));
        SetLightThemeCommand = new RelayCommand(() => SetTheme(AppTheme.Light));
        DismissTipCommand = new RelayCommand(DismissTip);
        ResetConflictingAppsCommand = new RelayCommand(() => _ = ResetConflictingAppsAsync(), () => _appPolicyService.IsSupported);
        SwapToBluetoothPrimaryCommand = new RelayCommand(SwapToBluetoothPrimary, () => !string.IsNullOrEmpty(_suggestedBluetoothSourceId));

        SavePresetCommand = new RelayCommand(SaveCurrentPreset);
        ApplyPresetCommand = new RelayCommand(p => ApplyPreset(p as RoutingPreset ?? SelectedPreset));
        DeletePresetCommand = new RelayCommand(p => DeletePreset(p as RoutingPreset ?? SelectedPreset));

        ToggleSyncPanelCommand = new RelayCommand(() => IsSyncPanelExpanded = !IsSyncPanelExpanded);
        ToggleClickTestCommand = new RelayCommand(ToggleClickTest);
        RunAutoSyncCommand = new RelayCommand(() => _ = RunAutoSyncAsync(), () => !IsAutoSyncRunning);
        ClearAppMultiShareCommand = new RelayCommand(() => _ = SetSharedAppProcessAsync(null, null));
        ToggleLicenseViewerCommand = new RelayCommand(() => IsLicenseExpanded = !IsLicenseExpanded);

        _engine.DevicesChanged += OnEngineDevicesChanged;
        SettingsService.SaveFailed += OnSaveFailed;
        _engine.RoutingStateChanged += OnEngineRoutingStateChanged;
        _engine.OutputDeviceError += OnEngineOutputDeviceError;
        _engine.BluetoothDeviceActivated += OnBluetoothDeviceActivated;
        _syncAssistant.ClickTestStateChanged += OnClickTestStateChanged;
        AppRouting.AppMultiOutputShareToggled += (pid, name) => _ = SetSharedAppProcessAsync(pid, name);
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        ThemeService.Instance.ThemeChanged += OnThemeChanged;

        // Lightweight 15 Hz telemetry timer — strictly paused whenever window is hidden to tray!
        _meterTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(65)
        };
        _tabRefresh = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _tabRefresh.Tick += OnTabSettled;
        Diagnostics = new DiagnosticsViewModel(this, _engine, lanMixerService, dispatcher);
        Updates = new UpdateViewModel(_settings, dispatcher, () =>
            _engine.IsRouting || IsRouting || _audioOpGate.CurrentCount == 0 || IsAutoSyncRunning ||
            micDenoiserService.IsRunning || lanMixerService.IsHosting || lanMixerService.IsReceiving ||
            lanMixerService.IsReconnecting || LanMixer.IsConnecting);
        _meterTimer.Tick += OnMeterTimerTick;
        MicDenoiser.PropertyChanged += OnMeterStateChanged;
        LanMixer.PropertyChanged += OnMeterStateChanged;
        UpdateMeterActivity();

        _ = RefreshDevicesAsync();
    }

    public AppRoutingViewModel AppRouting { get; }
    public MicDenoiserViewModel MicDenoiser { get; }
    public LanMixerViewModel LanMixer { get; }

    public ICommand SelectMultiOutputTabCommand { get; }
    public ICommand SelectAppRoutingTabCommand { get; }
    public ICommand SelectMicDenoiserTabCommand { get; }
    public ICommand SelectLanMixerTabCommand { get; }
    internal bool DiagnosticSettingsValid() => DiagnosticRules.ConfigurationValid(_settings);
    public DiagnosticsViewModel Diagnostics { get; }
    public ICommand SelectDiagnosticsCommand { get; }
    public ICommand SelectSettingsTabCommand { get; }
    public ICommand ToggleLanguagePopupCommand { get; }
    public ICommand SelectLanguageCommand { get; }
    public ICommand ToggleThemeCommand { get; }
    public ICommand SetDarkThemeCommand { get; }
    public ICommand SetLightThemeCommand { get; }
    public ICommand DismissTipCommand { get; }
    public RelayCommand ResetConflictingAppsCommand { get; }
    public RelayCommand SwapToBluetoothPrimaryCommand { get; }
    public ICommand SavePresetCommand { get; }
    public ICommand ApplyPresetCommand { get; }
    public ICommand DeletePresetCommand { get; }
    public ICommand ToggleSyncPanelCommand { get; }
    public ICommand ToggleClickTestCommand { get; }
    public RelayCommand RunAutoSyncCommand { get; }
    public ICommand ClearAppMultiShareCommand { get; }
    public ICommand ToggleLicenseViewerCommand { get; }

    public event Action<bool, string>? RoutingUiStateChanged;
    public event Action<IReadOnlyList<TrayOutputItem>, IReadOnlyList<string>>? TrayQuickMenuChanged;
    public event Action<bool>? HotkeysEnabledChanged;

    public ObservableCollection<AudioDeviceInfo> SourceDevices { get; }
    public ObservableCollection<OutputDeviceViewModel> OutputDevices { get; }
    public ObservableCollection<LanguageInfo> FilteredLanguages { get; }
    public ObservableCollection<RoutingPreset> Presets { get; }

    public RelayCommand ToggleRoutingCommand { get; }
    public ICommand RefreshDevicesCommand { get; }

    public bool IsDarkTheme
    {
        get => ThemeService.Instance.IsDarkTheme;
        set
        {
            if (ThemeService.Instance.IsDarkTheme != value)
            {
                SetTheme(value ? AppTheme.Dark : AppTheme.Light);
            }
        }
    }

    public bool IsLightTheme => ThemeService.Instance.IsLightTheme;

    public string ThemeToggleTooltip => IsDarkTheme
        ? LocalizationService.Instance["theme.switchToLight"]
        : LocalizationService.Instance["theme.switchToDark"];

    public bool IsTipVisible
    {
        get => _isTipVisible;
        private set => SetProperty(ref _isTipVisible, value);
    }

    public bool HasConflictingPinnedApps => _conflictingPinnedApps.Count > 0;

    public string ConflictingPinnedAppsWarning => _conflictingPinnedApps.Count == 0
        ? string.Empty
        : LocalizationService.Instance.Format("multi.pinnedAppsWarning", string.Join(", ", _conflictingPinnedApps));

    public bool HasSmartBluetoothHint => !string.IsNullOrEmpty(_suggestedBluetoothSourceId);

    public string SmartBluetoothHintText
    {
        get => _smartBluetoothHintText;
        private set => SetProperty(ref _smartBluetoothHintText, value);
    }

    public bool IsSharingSingleApp => _sharedAppPid.HasValue;

    public string SharedAppBannerText => _sharedAppPid.HasValue
        ? LocalizationService.Instance.Format("multi.sharedAppBanner", _sharedAppName ?? "App")
        : string.Empty;

    public LanguageInfo SelectedLanguage => LocalizationService.Instance.CurrentLanguage;
    public bool HasNoLanguageMatches => FilteredLanguages.Count == 0;

    public bool IsLanguagePopupOpen
    {
        get => _isLanguagePopupOpen;
        set
        {
            if (SetProperty(ref _isLanguagePopupOpen, value) && !value && !string.IsNullOrEmpty(_languageSearchQuery))
            {
                LanguageSearchQuery = string.Empty;
            }
        }
    }

    public string LanguageSearchQuery
    {
        get => _languageSearchQuery;
        set
        {
            if (SetProperty(ref _languageSearchQuery, value))
            {
                RebuildFilteredLanguages(value);
            }
        }
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (SetProperty(ref _selectedTabIndex, value))
            {
                OnPropertyChanged(nameof(IsMultiOutputTab));
                OnPropertyChanged(nameof(IsAppRoutingTab));
                OnPropertyChanged(nameof(IsMicDenoiserTab));
                OnPropertyChanged(nameof(IsLanMixerTab));
                OnPropertyChanged(nameof(IsSettingsTab));
                OnPropertyChanged(nameof(IsDiagnosticsTab));
                Diagnostics.Visible(IsDiagnosticsTab && _isWindowVisible);
                ScheduleTabRefresh();
                UpdateMeterActivity();
            }
        }
    }

    // Show the selected view immediately. Skip device discovery on tabs the user
    // crosses without staying, and stop the previous session poll immediately.
    private void ScheduleTabRefresh()
    {
        _tabRefresh.Stop();
        if (!IsAppRoutingTab || !_isWindowVisible) AppRouting.IsTabActive = false;
        if (!_disposed && _isWindowVisible && SelectedTabIndex is 0 or 1 or 2)
            _tabRefresh.Start();
    }

    private void OnTabSettled(object? sender, EventArgs args)
    {
        _tabRefresh.Stop();
        if (_disposed || !_isWindowVisible) return;
        if (IsMultiOutputTab) _ = RefreshConflictingPinnedAppsAsync(SelectedSourceDevice?.Id);
        else if (IsAppRoutingTab) AppRouting.IsTabActive = true;
        else if (IsMicDenoiserTab) _ = MicDenoiser.RefreshDevicesAsync();
    }

    public bool IsMultiOutputTab => SelectedTabIndex == 0;
    public bool IsAppRoutingTab => SelectedTabIndex == 1;
    public bool IsMicDenoiserTab => SelectedTabIndex == 2;
    public bool IsLanMixerTab => SelectedTabIndex == 3;
    public bool IsDiagnosticsTab => SelectedTabIndex == 5;
    public bool IsSettingsTab => SelectedTabIndex == 4;

    public AudioDeviceInfo? SelectedSourceDevice
    {
        get => _selectedSourceDevice;
        set
        {
            if (SetProperty(ref _selectedSourceDevice, value))
            {
                _requestedSource = value?.Id;
                if (!_isRefreshing)
                {
                    if (value != null) ConfirmSource();
                    _settings.SelectedSourceDeviceId = value?.Id;
                    SettingsService.SaveDebounced(_settings);
                    ApplySourceSelection(value);
                }
            }
        }
    }

    public bool IsRouting
    {
        get => _isRouting;
        private set
        {
            if (SetProperty(ref _isRouting, value))
            {
                UpdateMeterActivity();
                OnPropertyChanged(nameof(MasterButtonText));
            }
        }
    }

    public string MasterButtonText => IsRouting
        ? LocalizationService.Instance["multi.stopRouting"]
        : LocalizationService.Instance["multi.startRouting"];

    public MasterVolumeViewModel MasterVolume { get; }

    public bool MiniPanelPinned
    {
        get => _settings.MiniPanelPinned;
        set
        {
            if (_settings.MiniPanelPinned == value) return;
            _settings.MiniPanelPinned = value;
            OnPropertyChanged();
            SettingsService.SaveDebounced(_settings);
        }
    }

    private bool EnableScaledOutput(string id, OutputDeviceSettings settings) =>
        MasterVolume.Enable(id, settings, _engine.EnableOutput, _engine.UpdateOutputVolume);

    private void OnMasterVolumeChanged()
    {
        if (_disposed) return;
        _settings.MasterVolumePercent = MasterVolume.Percent;
        _settings.MasterMuted = MasterVolume.IsMuted;
        // Include disconnected outputs retained for automatic pipeline recovery.
        foreach (var (id, profile) in _savedStates)
            if (profile.IsSelected)
                _engine.UpdateOutputVolume(id, MasterVolume.Scale((float)(profile.VolumePercent / 100)));
        SettingsService.SaveDebounced(_settings);
    }

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set
        {
            if (SetProperty(ref _minimizeToTray, value))
            {
                _settings.MinimizeToTray = value;
                SettingsService.SaveDebounced(_settings);
            }
        }
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (_startWithWindows == value) return;
            if (!StartupService.TryChange(value, _settings, StartupService.SetEnabled))
            {
                _settings.StartWithWindows = _startWithWindows = StartupService.IsEnabled();
                // Refresh the toggle after WPF finishes writing the rejected value.
                _ = _dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(StartWithWindows)));
                Diagnostics.Record(DiagnosticEvent.SaveError);
                OnSaveFailed(LocalizationService.Instance["settings.startWithWindows"]);
                return;
            }
            SetProperty(ref _startWithWindows, value);
            SettingsService.SaveDebounced(_settings);
        }
    }

    public bool AutoStartRouting
    {
        get => _autoStartRouting;
        set
        {
            if (SetProperty(ref _autoStartRouting, value))
            {
                _settings.AutoStartRouting = value;
                SettingsService.SaveDebounced(_settings);
            }
        }
    }

    public bool AutoTriggerOnMultiBluetooth
    {
        get => _autoTriggerOnMultiBluetooth;
        set
        {
            if (SetProperty(ref _autoTriggerOnMultiBluetooth, value))
            {
                _settings.AutoTriggerOnMultiBluetooth = value;
                SettingsService.SaveDebounced(_settings);
            }
        }
    }

    public bool HotkeysEnabled
    {
        get => _hotkeysEnabled;
        set
        {
            if (SetProperty(ref _hotkeysEnabled, value))
            {
                _settings.HotkeysEnabled = value;
                SettingsService.SaveDebounced(_settings);
                HotkeysEnabledChanged?.Invoke(value);
            }
        }
    }

    public string NewPresetName
    {
        get => _newPresetName;
        set => SetProperty(ref _newPresetName, value);
    }

    public RoutingPreset? SelectedPreset
    {
        get => _selectedPreset;
        set => SetProperty(ref _selectedPreset, value);
    }

    public bool HasPresets => Presets.Count > 0;

    public bool IsSyncPanelExpanded
    {
        get => _isSyncPanelExpanded;
        set => SetProperty(ref _isSyncPanelExpanded, value);
    }

    public bool IsClickTestRunning
    {
        get => _isClickTestRunning;
        private set
        {
            if (SetProperty(ref _isClickTestRunning, value))
            {
                OnPropertyChanged(nameof(ClickTestButtonText));
            }
        }
    }

    public string ClickTestButtonText => IsClickTestRunning
        ? LocalizationService.Instance["sync.stopClickTest"]
        : LocalizationService.Instance["sync.startClickTest"];

    public bool IsAutoSyncRunning
    {
        get => _isAutoSyncRunning;
        private set
        {
            if (SetProperty(ref _isAutoSyncRunning, value))
            {
                RunAutoSyncCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SyncStatusText
    {
        get => _syncStatusText;
        private set => SetProperty(ref _syncStatusText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool HasStatusError
    {
        get => _hasStatusError;
        private set => SetProperty(ref _hasStatusError, value);
    }

    public string OutputSummaryText
    {
        get
        {
            int secondaryCount = OutputDevices.Count(d => !d.IsPrimarySource);
            int selectedCount = OutputDevices.Count(d => d.IsSelected);
            return LocalizationService.Instance.Format("multi.outputSummary", selectedCount, secondaryCount);
        }
    }

    public UpdateViewModel Updates { get; }
    public string AppVersionText => "SoundOS v" + UpdateVersion.Current;

    public bool IsLicenseExpanded
    {
        get => _isLicenseExpanded;
        set
        {
            if (SetProperty(ref _isLicenseExpanded, value) && value && _thirdPartyNoticesText is null)
            {
                _thirdPartyNoticesText = LoadThirdPartyNotices();
                OnPropertyChanged(nameof(ThirdPartyNoticesText));
            }
        }
    }

    public string ThirdPartyNoticesText => _thirdPartyNoticesText ?? string.Empty;

    private static string LoadThirdPartyNotices()
    {
        try
        {
            Assembly asm = typeof(MainViewModel).Assembly;
            using Stream? stream = asm.GetManifestResourceStream("SoundOS.THIRD-PARTY-NOTICES.txt");
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }
        catch
        {
        }

        return "Uses NAudio (Copyright © 2023 Mark Heath, MIT License), .NET 8 Runtime (MIT License), and Material Design Icons (Apache-2.0).";
    }

    public void SetWindowVisible(bool isVisible)
    {
        if (_disposed) return;

        _isWindowVisible = isVisible;
        ScheduleTabRefresh();
        AppRouting.IsWindowVisible = isVisible;
        Diagnostics.Visible(IsDiagnosticsTab && isVisible);

        UpdateMeterActivity();
    }

    internal static bool NeedsMeter(bool visible, int tab, bool routing, bool microphone, bool receiving) =>
        visible && (tab switch { 0 => routing, 2 => microphone, 3 => receiving, _ => false });

    private void OnMeterStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MicDenoiser.IsRunning) || e.PropertyName == nameof(LanMixer.IsReceiving))
            UpdateMeterActivity();
    }

    private void UpdateMeterActivity()
    {
        if (_disposed || _meterTimer is null) return;
        _meterTimer.IsEnabled = NeedsMeter(_isWindowVisible, SelectedTabIndex, IsRouting,
            MicDenoiser.IsRunning, LanMixer.IsReceiving);
        if (!IsRouting)
            foreach (var device in OutputDevices) device.ClearTelemetry();
        if (!MicDenoiser.IsRunning) MicDenoiser.UpdateMeters();
        if (!LanMixer.IsReceiving) LanMixer.UpdateMeters();
    }

    public void ToggleRouting()
    {
        if (!_disposed)
        {
            if (!IsRouting && SelectedSourceDevice != null) ConfirmSource();
            _syncShutdown?.Cancel();
            _ = ToggleRoutingAsync();
        }
    }

    public void ToggleOutputById(string deviceId)
    {
        OutputDeviceViewModel? vm = OutputDevices.FirstOrDefault(
            d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
        if (vm is not null && vm.CanSelectAsOutput)
        {
            vm.IsSelected = !vm.IsSelected;
        }
    }

    public void ApplyPresetByName(string presetName)
    {
        RoutingPreset? preset = Presets.FirstOrDefault(
            p => string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase));
        if (preset is not null)
        {
            ApplyPreset(preset);
        }
    }

    public void ApplyPresetByIndex(int index)
    {
        if (index >= 0 && index < Presets.Count)
        {
            ApplyPreset(Presets[index]);
        }
    }

    public void RefreshDevices()
    {
        if (!_disposed)
        {
            _ = RefreshDevicesAsync();
        }
    }

    private void OnMeterTimerTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isWindowVisible)
        {
            return;
        }

        if (IsMultiOutputTab)
        {
            if (_isRouting)
            {
                float primaryPeak = _sharedAppPid.HasValue ? 0f : _engine.GetPrimaryPeakLevel();
                foreach (OutputDeviceViewModel vm in OutputDevices)
                {
                    if (vm.IsPrimarySource)
                    {
                        vm.UpdateTelemetry(primaryPeak, 0, 0, showHealth: false);
                    }
                    else if (vm.IsSelected)
                    {
                        OutputPipelineMetrics m = _engine.GetOutputMetrics(vm.Id);
                        vm.UpdateTelemetry(m.PeakLevel, m.BufferedMs, m.UnderrunCount, showHealth: true);
                    }
                    else
                    {
                        vm.ClearTelemetry();
                    }
                }
            }
            else
            {
                foreach (OutputDeviceViewModel vm in OutputDevices)
                {
                    if (vm.PeakLevel > 0 || vm.HasHealthBadge)
                    {
                        vm.ClearTelemetry();
                    }
                }
            }
        }
        else if (IsMicDenoiserTab)
        {
            MicDenoiser.UpdateMeters();
        }
        else if (IsLanMixerTab)
        {
            LanMixer.UpdateMeters();
        }
    }

    internal DevicePreference PreferenceFor(string id) => _memory.Get(id);

    internal OfflineDevice[] OfflineDevices() =>
        _memory.Offline(_savedStates.Keys, OutputDevices.Select(d => d.Id)).OrderBy(d => d.Label).ToArray();

    internal bool EditDevice(string id, DevicePreference preference, bool reset = false, string? importId = null)
    {
        // Resolve identities again because endpoints can change while the dialog is open.
        var target = OutputDevices.FirstOrDefault(d => StringComparer.OrdinalIgnoreCase.Equals(d.Id, id));
        if (_disposed || target == null) return false;
        SavedDeviceProfile? replacement = null;
        if (reset)
        {
            preference = new DevicePreference();
            replacement = new SavedDeviceProfile();
        }
        else if (importId != null)
        {
            if (OutputDevices.Any(d => StringComparer.OrdinalIgnoreCase.Equals(d.Id, importId)) ||
                !_savedStates.TryGetValue(importId, out var old)) return false;
            preference = _memory.Get(importId);
            replacement = DeviceMemory.Import(old);
        }

        _memory.Remember(id, target.WindowsName, preference);
        target.ApplyPreference(_memory.Get(id));
        if (replacement != null)
        {
            bool wasSelected = target.IsSelected;
            target.RestoreSettingsSilently(replacement);
            target.IsDspExpanded = false;
            if (wasSelected)
            {
                target.ErrorText = null;
                _ = ApplyOutputSelectionAsync(target, target.Id, false, target.ToEngineSettings());
                OnPropertyChanged(nameof(OutputSummaryText));
            }
        }

        _savedStates[id] = target.ToSavedProfile();
        PersistDeviceStates();
        SortDeviceCards();
        UpdateSmartBluetoothHint();
        NotifyTrayQuickMenu();
        return true;
    }

    private void SortDeviceCards()
    {
        var ordered = OutputDevices.OrderByDescending(d => d.IsPrimarySource)
            .ThenByDescending(d => d.IsFavorite).ToArray();
        for (int i = 0; i < ordered.Length; ++i)
            if (OutputDevices[i] != ordered[i]) OutputDevices.Move(OutputDevices.IndexOf(ordered[i]), i);
    }

    private void PersistDeviceStates()
    {
        _settings.PublishDevices(_savedStates, _memory);
        _settings.SelectedSourceDeviceId = SelectedSourceDevice?.Id ?? _transition.WaitingFor;
        SettingsService.SaveDebounced(_settings);
    }

    private void UpdateSmartBluetoothHint()
    {
        AudioDeviceInfo? src = SelectedSourceDevice;
        if (src is null || src.DeviceType == AudioDeviceType.Bluetooth || src.DeviceType == AudioDeviceType.Virtual || _sharedAppPid.HasValue)
        {
            _suggestedBluetoothSourceId = null;
            SmartBluetoothHintText = string.Empty;
        }
        else
        {
            OutputDeviceViewModel? selectedBt = OutputDevices.FirstOrDefault(
                d => d.IsSelected && !d.IsPrimarySource && d.DeviceType == AudioDeviceType.Bluetooth);
            if (selectedBt is not null)
            {
                _suggestedBluetoothSourceId = selectedBt.Id;
                SmartBluetoothHintText = LocalizationService.Instance.Format("multi.smartBtHint", selectedBt.Name);
            }
            else
            {
                _suggestedBluetoothSourceId = null;
                SmartBluetoothHintText = string.Empty;
            }
        }

        OnPropertyChanged(nameof(HasSmartBluetoothHint));
        SwapToBluetoothPrimaryCommand.RaiseCanExecuteChanged();
    }

    private void SwapToBluetoothPrimary()
    {
        if (string.IsNullOrEmpty(_suggestedBluetoothSourceId)) return;

        AudioDeviceInfo? oldSource = SelectedSourceDevice;
        AudioDeviceInfo? btSource = SourceDevices.FirstOrDefault(
            d => string.Equals(d.Id, _suggestedBluetoothSourceId, StringComparison.OrdinalIgnoreCase));
        if (btSource is null) return;

        // Swap: Bluetooth becomes Primary Source, and old wired device becomes a selected secondary output!
        SelectedSourceDevice = btSource;
        if (oldSource is not null)
        {
            OutputDeviceViewModel? oldVm = OutputDevices.FirstOrDefault(
                d => string.Equals(d.Id, oldSource.Id, StringComparison.OrdinalIgnoreCase));
            if (oldVm is not null)
            {
                oldVm.IsSelected = true;
                if (oldVm.DelayMs == 0)
                {
                    oldVm.DelayMs = 150; // Smart starting offset for wired secondary vs BT primary
                }
            }
        }

        UpdateSmartBluetoothHint();
    }

    private void SaveCurrentPreset()
    {
        string name = string.IsNullOrWhiteSpace(NewPresetName)
            ? $"Preset {Presets.Count + 1}"
            : NewPresetName.Trim();

        var preset = new RoutingPreset
        {
            Name = name,
            SourceDeviceId = SelectedSourceDevice?.Id
        };

        foreach (OutputDeviceViewModel vm in OutputDevices)
        {
            preset.Devices[vm.Id] = vm.ToSavedProfile();
        }

        int existingIdx = -1;
        for (int i = 0; i < Presets.Count; i++)
        {
            if (string.Equals(Presets[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                existingIdx = i;
                break;
            }
        }

        if (existingIdx >= 0)
        {
            Presets[existingIdx] = preset;
        }
        else
        {
            Presets.Add(preset);
        }

        SelectedPreset = preset;
        NewPresetName = string.Empty;
        _settings.Presets = Presets.ToList();
        SettingsService.Save(_settings);
        OnPropertyChanged(nameof(HasPresets));
        NotifyTrayQuickMenu();
    }

    private void ApplyPreset(RoutingPreset? preset)
    {
        if (preset is null || _disposed) return;
        _ = ApplyPresetAsync(preset);
    }

    private async Task ApplyPresetAsync(RoutingPreset preset)
    {
        if (_disposed) return;

        // Never substitute a different endpoint for a missing preset source.
        if (!string.IsNullOrEmpty(preset.SourceDeviceId) &&
            !SourceDevices.Any(d => StringComparer.OrdinalIgnoreCase.Equals(d.Id, preset.SourceDeviceId)))
        {
            StatusText = LocalizationService.Instance["safe.preset"];
            HasStatusError = true;
            return;
        }
        string? targetSourceId = preset.SourceDeviceId is { Length: > 0 } ? preset.SourceDeviceId : SelectedSourceDevice?.Id;
        if (string.IsNullOrEmpty(targetSourceId)) return;
        ConfirmSource();
        var outputsToEnable = new List<(string Id, OutputDeviceSettings Settings)>();
        var outputsToDisable = new List<string>();

        _isRefreshing = true;
        try
        {
            if (!string.IsNullOrEmpty(preset.SourceDeviceId))
            {
                AudioDeviceInfo? matchSrc = SourceDevices.FirstOrDefault(
                    d => string.Equals(d.Id, preset.SourceDeviceId, StringComparison.OrdinalIgnoreCase));
                if (matchSrc is not null)
                {
                    SelectedSourceDevice = matchSrc;
                    targetSourceId = matchSrc.Id;
                }
            }

            foreach (OutputDeviceViewModel vm in OutputDevices)
            {
                bool isPrimary = string.Equals(vm.Id, targetSourceId, StringComparison.OrdinalIgnoreCase);
                vm.IsPrimarySource = isPrimary;
                if (isPrimary)
                {
                    vm.ErrorText = null;
                    outputsToDisable.Add(vm.Id);
                    continue;
                }

                if (preset.Devices.TryGetValue(vm.Id, out SavedDeviceProfile? saved))
                {
                    vm.RestoreSettingsSilently(saved);
                    _savedStates[vm.Id] = vm.ToSavedProfile();
                    if (vm.IsSelected)
                    {
                        outputsToEnable.Add((vm.Id, vm.ToEngineSettings()));
                    }
                    else
                    {
                        outputsToDisable.Add(vm.Id);
                    }
                }
                else
                {
                    if (vm.IsSelected)
                    {
                        vm.SetSelectionSilently(false);
                        _savedStates[vm.Id] = vm.ToSavedProfile();
                    }

                    outputsToDisable.Add(vm.Id);
                }
            }

            SortDeviceCards();
            PersistDeviceStates();
            OnPropertyChanged(nameof(OutputSummaryText));
            UpdateSmartBluetoothHint();
            NotifyTrayQuickMenu();
        }
        finally
        {
            _isRefreshing = false;
        }

        await _audioOpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            bool switchedDefault = false;
            await Task.Run(() =>
            {
                if (_disposed) return;

                if (!StringComparer.OrdinalIgnoreCase.Equals(targetSourceId, _requestedSource)) return;
                if (!string.IsNullOrEmpty(targetSourceId))
                {
                    switchedDefault = _engine.SetSourceDevice(targetSourceId, setAsWindowsDefault: !_sharedAppPid.HasValue);
                }

                foreach (string id in outputsToDisable)
                {
                    _engine.DisableOutput(id);
                }

                foreach ((string id, OutputDeviceSettings settings) in outputsToEnable)
                {
                    EnableScaledOutput(id, settings);
                }

                if (!_engine.IsRouting && outputsToEnable.Count > 0)
                {
                    _engine.StartRouting(ensureWindowsDefault: !_sharedAppPid.HasValue);
                }
            }).ConfigureAwait(false);

            if (!_disposed && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    if (switchedDefault && !string.IsNullOrEmpty(targetSourceId))
                    {
                        foreach (AudioDeviceInfo dev in SourceDevices)
                        {
                            dev.IsDefault = string.Equals(dev.Id, targetSourceId, StringComparison.OrdinalIgnoreCase);
                        }
                    }

                    UpdateLiveStatusBanner();
                });

                _ = RefreshConflictingPinnedAppsAsync(targetSourceId);
            }
        }
        catch
        {
        }
        finally
        {
            _audioOpGate.Release();
        }
    }

    private void DeletePreset(RoutingPreset? preset)
    {
        if (preset is null) return;
        Presets.Remove(preset);
        if (ReferenceEquals(SelectedPreset, preset))
        {
            SelectedPreset = Presets.FirstOrDefault();
        }

        _settings.Presets = Presets.ToList();
        SettingsService.Save(_settings);
        OnPropertyChanged(nameof(HasPresets));
        NotifyTrayQuickMenu();
    }

    private void ToggleClickTest()
    {
        if (_disposed) return;

        if (IsClickTestRunning)
        {
            _syncAssistant.StopClickTest();
            SyncStatusText = string.Empty;
            return;
        }

        string? srcId = SelectedSourceDevice?.Id ?? _engine.SourceDeviceId;
        if (string.IsNullOrEmpty(srcId))
        {
            SyncStatusText = LocalizationService.Instance["status.noPlaybackDevice"];
            return;
        }

        if (!IsRouting && OutputDevices.Any(d => d.IsSelected && !d.IsPrimarySource))
        {
            ToggleRouting();
        }

        bool started = _syncAssistant.StartClickTest(srcId);
        SyncStatusText = started
            ? LocalizationService.Instance["sync.clickTestActive"]
            : LocalizationService.Instance["sync.clickTestFailed"];
    }

    private CancellationTokenSource? _syncShutdown;

    private async Task RunAutoSyncAsync()
    {
        if (_disposed || IsAutoSyncRunning) return;
        var loc = LocalizationService.Instance;
        string? source = SelectedSourceDevice?.Id;
        var targets = OutputDevices.Where(d => d.IsSelected && !d.IsPrimarySource && !d.IsMuted && d.VolumeScalar > 0).ToArray();
        if (source == null || targets.Length == 0)
        {
            SyncStatusText = loc["sync.selectOutputFirst"];
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _syncShutdown = cancellation;
        IsAutoSyncRunning = true;
        await _audioOpGate.WaitAsync();
        var messages = new List<string>();
        bool calibrated = false;
        try
        {
            if (_disposed) return;
            if (!_engine.IsRouting || _engine.CaptureProcessId != null || _engine.SourceDeviceId != source)
            {
                SyncStatusText = loc["sync.startRouting"];
                return;
            }
            _syncAssistant.StopClickTest();
            var ct = cancellation.Token;
            ct.ThrowIfCancellationRequested();
            if (targets.Length == 2 && targets.All(d => d.DeviceType == AudioDeviceType.Bluetooth))
            {
                var a = targets[0];
                var b = targets[1];
                var initialA = a.ToEngineSettings();
                var initialB = b.ToEngineSettings();
                bool ValidPair() => !_disposed && _engine.IsRouting && SelectedSourceDevice?.Id == source &&
                    OutputDevices.Contains(a) && OutputDevices.Contains(b) && a.IsSelected && b.IsSelected &&
                    !a.IsMuted && !b.IsMuted && a.DelayMs == initialA.DelayMs && b.DelayMs == initialB.DelayMs;
                SyncStatusText = loc["sync.pairMeasuring"];
                var pair = await _syncAssistant.MeasurePairAsync(_engine, a.Id, b.Id, cancellationToken: ct);
                ct.ThrowIfCancellationRequested();
                if (!ValidPair()) { if (!_disposed) SyncStatusText = loc["sync.canceled"]; return; }
                if (!pair.Success) { SyncStatusText = pair.Message; return; }
                // Keep any common delay used to match a video, replace only the relative offset.
                int common = Math.Min(Math.Min(initialA.DelayMs, initialB.DelayMs),
                    OutputStreamPipeline.MaxDelayMs - Math.Abs(pair.RawDeltaMs));
                a.DelayMs = common + Math.Max(0, -pair.RawDeltaMs);
                b.DelayMs = common + Math.Max(0, pair.RawDeltaMs);
                SyncStatusText = loc.Format("sync.pairDone", a.Name, a.DelayMs, b.Name, b.DelayMs);
                return;
            }
            foreach (var target in targets)
            {
                int original = target.DelayMs;
                bool Valid() => !_disposed && SelectedSourceDevice?.Id == source && OutputDevices.Contains(target)
                    && target.IsSelected && !target.IsMuted && target.DelayMs == original && _engine.IsRouting;
                if (!Valid()) break;
                SyncStatusText = target.Name + " — " + loc["sync.measuring"];
                int? first = null;
                string message = loc["sync.noPulses"];
                // Require consistent estimates at two different separations to reject room echoes.
                foreach (int probe in new[] { 700, 950 })
                {
                    if (!_engine.SetCalibrationTarget(target.Id, probe)) break;
                    calibrated = true;
                    await Task.Delay(300, ct);
                    if (!Valid()) break;
                    var result = await _syncAssistant.MeasureRoutedAsync(source, probe, ct);
                    ct.ThrowIfCancellationRequested();
                    if (!Valid()) { message = loc["sync.canceled"]; break; }
                    if (!result.Success) { message = result.Message; break; }
                    if (first == null) { first = result.RawDeltaMs; continue; }
                    if (Math.Abs(first.Value - result.RawDeltaMs) > 12)
                    {
                        message = loc["sync.unstable"];
                        break;
                    }
                    int delta = (int)Math.Round((first.Value + result.RawDeltaMs) / 2.0);
                    target.DelayMs = Math.Max(0, delta);
                    message = delta < 0 ? loc.Format("sync.secondarySlower", -delta)
                        : loc.Format("sync.measuredOk", delta, delta);
                }
                messages.Add(target.Name + " — " + message);
            }
            if (!_disposed) SyncStatusText = string.Join(Environment.NewLine, messages);
        }
        catch (OperationCanceledException) { if (!_disposed) SyncStatusText = loc["sync.canceled"]; }
        catch (Exception ex) { if (!_disposed) SyncStatusText = loc.Format("sync.failed", ex.Message); }
        finally
        {
            _syncShutdown = null;
            if (calibrated && !_disposed) _engine.SetCalibrationTarget(null);
            _audioOpGate.Release();
            if (!_disposed) IsAutoSyncRunning = false;
        }
    }

    private void OnClickTestStateChanged(bool running)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        _ = _dispatcher.BeginInvoke(() => IsClickTestRunning = running);
    }

    private async Task SetSharedAppProcessAsync(uint? pid, string? appName)
    {
        if (_disposed) return;

        await _audioOpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool ok = await Task.Run(() => _engine.SetCaptureProcess(pid, appName)).ConfigureAwait(false);
            if (!ok) return;

            if (!_disposed && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                bool shouldAutoStart = false;
                await _dispatcher.InvokeAsync(() =>
                {
                    _sharedAppPid = pid;
                    _sharedAppName = appName;
                    OnPropertyChanged(nameof(IsSharingSingleApp));
                    OnPropertyChanged(nameof(SharedAppBannerText));
                    AppRouting.UpdateSharedProcessIndicator(pid);
                    UpdateSmartBluetoothHint();

                    if (pid.HasValue && !_transition.Paused)
                    {
                        bool hasOutputs = OutputDevices.Any(d => d.IsSelected && !d.IsPrimarySource);
                        if (hasOutputs)
                        {
                            shouldAutoStart = !IsRouting;
                        }
                        else
                        {
                            AppRouting.SetInfoStatus(LocalizationService.Instance["appRouting.selectOutputHint"], isError: false);
                            SelectedTabIndex = 0;
                        }
                    }
                });

                if (shouldAutoStart)
                {
                    // Start routing right away while still serialized cleanly after releasing gate below.
                    _ = _dispatcher.BeginInvoke(ToggleRouting);
                }
            }
        }
        finally
        {
            _audioOpGate.Release();
        }
    }

    private void OnBluetoothDeviceActivated(string deviceId)
    {
        if (_disposed || !_autoTriggerOnMultiBluetooth) return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(700).ConfigureAwait(false);
            if (_disposed || !_autoTriggerOnMultiBluetooth) return;

            var active = _engine.GetActivePlaybackDevices();
            if (active is null) return;
            List<AudioDeviceInfo> btDevices = active.Where(d => d.DeviceType == AudioDeviceType.Bluetooth).ToList();
            if (btDevices.Count < 2) return;

            if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || !_autoTriggerOnMultiBluetooth) return;
                    if (_transition.Paused || !_memory.Get(deviceId).RestoreSelection ||
                        btDevices.Count(d => _memory.Get(d.Id).RestoreSelection) < 2) return;
                    // Select first BT as primary if not already BT, and enable other BT devices as secondary outputs!
                    if (SelectedSourceDevice?.DeviceType != AudioDeviceType.Bluetooth)
                    {
                        AudioDeviceInfo? firstBt = SourceDevices.FirstOrDefault(d => d.DeviceType == AudioDeviceType.Bluetooth && _memory.Get(d.Id).RestoreSelection);
                        if (firstBt is not null) SelectedSourceDevice = firstBt;
                    }

                    foreach (OutputDeviceViewModel vm in OutputDevices)
                    {
                        if (!vm.IsPrimarySource && vm.DeviceType == AudioDeviceType.Bluetooth && !vm.IsSelected && _memory.Get(vm.Id).RestoreSelection)
                        {
                            vm.IsSelected = true;
                        }
                    }

                    if (!IsRouting)
                    {
                        ToggleRouting();
                    }
                });
            }
        });
    }

    private void NotifyTrayQuickMenu()
    {
        if (_disposed) return;

        var outputs = OutputDevices
            .Where(d => !d.IsPrimarySource)
            .Select(d => new TrayOutputItem(d.Id, d.Name, d.IsSelected))
            .ToList();
        var presetNames = Presets.Select(p => p.Name).ToList();
        TrayQuickMenuChanged?.Invoke(outputs, presetNames);
    }

    private void ToggleTheme()
    {
        AppTheme next = ThemeService.Instance.ToggleTheme();
        _settings.ThemeMode = next == AppTheme.Light ? "Light" : "Dark";
        SettingsService.Save(_settings);
    }

    private void SetTheme(AppTheme theme)
    {
        ThemeService.Instance.SetTheme(theme, isUserOverride: true);
        _settings.ThemeMode = theme == AppTheme.Light ? "Light" : "Dark";
        SettingsService.Save(_settings);
    }

    private void OnThemeChanged(AppTheme _)
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(ThemeToggleTooltip));
    }

    private void DismissTip()
    {
        if (IsTipVisible)
        {
            IsTipVisible = false;
            _settings.TipDismissed = true;
            SettingsService.Save(_settings);
        }
    }

    private void RebuildFilteredLanguages(string query)
    {
        string trimmed = query.Trim();
        FilteredLanguages.Clear();

        foreach (LanguageInfo lang in LanguageManifest.All)
        {
            if (string.IsNullOrEmpty(trimmed) ||
                lang.NativeName.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                lang.EnglishName.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                lang.Code.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                FilteredLanguages.Add(lang);
            }
        }

        OnPropertyChanged(nameof(HasNoLanguageMatches));
    }

    private void SelectLanguage(object? parameter)
    {
        if (parameter is LanguageInfo lang)
        {
            IsLanguagePopupOpen = false;
            LocalizationService.Instance.SetLanguage(lang.Code);
            _settings.LanguageCode = lang.Code;
            SettingsService.Save(_settings);
        }
    }

    private void OnLanguageChanged()
    {
        if (_disposed) return;

        foreach (AudioDeviceInfo dev in SourceDevices) dev.RefreshLocalizedProperties();
        foreach (OutputDeviceViewModel vm in OutputDevices) vm.RefreshLocalizedProperties();

        OnPropertyChanged(nameof(DeviceNotice));
        OnPropertyChanged(nameof(SelectedLanguage));
        OnPropertyChanged(nameof(ThemeToggleTooltip));
        OnPropertyChanged(nameof(MasterButtonText));
        OnPropertyChanged(nameof(OutputSummaryText));
        OnPropertyChanged(nameof(ConflictingPinnedAppsWarning));
        OnPropertyChanged(nameof(ClickTestButtonText));
        OnPropertyChanged(nameof(SharedAppBannerText));
        UpdateSmartBluetoothHint();

        if (IsRouting)
        {
            UpdateLiveStatusBanner();
        }
        else
        {
            StatusText = FormatLocalizedStatus(_statusKey, _statusArg);
            RoutingUiStateChanged?.Invoke(false, StatusText);
        }

        AppRouting.RefreshLocalizedProperties();
        MicDenoiser.RefreshLocalizedProperties();
        LanMixer.RefreshLocalizedProperties();
    }

    private async Task ToggleRoutingAsync()
    {
        if (_disposed) return;

        bool wasRouting = IsRouting;
        string? sourceId = SelectedSourceDevice?.Id;
        List<(string Id, OutputDeviceSettings Settings)>? outputsToEnable = null;

        if (!wasRouting)
        {
            if (string.IsNullOrEmpty(sourceId)) return;
            ClearDeviceErrors();
            HasStatusError = false;
            outputsToEnable = new List<(string, OutputDeviceSettings)>();
            foreach (OutputDeviceViewModel vm in OutputDevices)
            {
                if (vm.IsSelected && (!vm.IsPrimarySource || _sharedAppPid.HasValue))
                {
                    outputsToEnable.Add((vm.Id, vm.ToEngineSettings()));
                }
            }
        }
        else
        {
            _syncAssistant.StopClickTest();
        }

        await _audioOpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            bool switchedDefault = false;
            await Task.Run(() =>
            {
                if (_disposed) return;

                if (wasRouting)
                {
                    _engine.StopRouting("Idle – routing stopped");
                }
                else
                {
                    if (!StringComparer.OrdinalIgnoreCase.Equals(sourceId, _requestedSource)) return;
                    if (!string.IsNullOrEmpty(sourceId))
                    {
                        switchedDefault = _engine.SetSourceDevice(sourceId, setAsWindowsDefault: !_sharedAppPid.HasValue);
                    }

                    if (outputsToEnable is not null)
                    {
                        foreach ((string id, OutputDeviceSettings settings) in outputsToEnable)
                        {
                            EnableScaledOutput(id, settings);
                        }
                    }

                    _engine.StartRouting(ensureWindowsDefault: !_sharedAppPid.HasValue);
                }
            }).ConfigureAwait(false);

            if (!wasRouting && !_disposed && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                if (switchedDefault && !string.IsNullOrEmpty(sourceId))
                {
                    _ = _dispatcher.BeginInvoke(() =>
                    {
                        if (_disposed) return;
                        foreach (AudioDeviceInfo dev in SourceDevices)
                        {
                            dev.IsDefault = string.Equals(dev.Id, sourceId, StringComparison.OrdinalIgnoreCase);
                        }
                    });
                }

                _ = RefreshConflictingPinnedAppsAsync(sourceId);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            _audioOpGate.Release();
        }
    }

    private Task RefreshDevicesAsync() => _deviceRefresh.RequestAsync(RefreshOnceAsync);

    private async Task RefreshOnceAsync()
    {
        if (_disposed) return;
        try
        {
            var devices = await Task.Run(_engine.GetActivePlaybackDevices).ConfigureAwait(false);
            if (devices is null && !_disposed)
            {
                // Windows can invalidate an endpoint half-way through a hot-plug scan.
                await Task.Delay(250).ConfigureAwait(false);
                if (_disposed) return;
                devices = _engine.GetActivePlaybackDevices();
            }
            if (devices is null) { ReportRefreshFailure(); return; }
            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

            string? chosenSourceId = null;
            var manualOutputs = new List<string>();
            var outputsToRestore = new List<(string Id, OutputDeviceSettings Settings)>();

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;

                _isRefreshing = true;
                try
                {
                    var present = OutputDevices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var active = devices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (string id in active) _missingOutputs.Remove(id);
                    foreach (OutputDeviceViewModel existing in OutputDevices)
                    {
                        _savedStates[existing.Id] = existing.ToSavedProfile();
                        if (existing.IsSelected && !active.Contains(existing.Id))
                            _missingOutputs[existing.Id] = existing.Name;
                        if (existing.IsSelected && !active.Contains(existing.Id) && !_memory.Get(existing.Id).RestoreSelection)
                            manualOutputs.Add(existing.Id);
                    }

                    string? previousSourceId = SelectedSourceDevice?.Id
                        ?? _engine.SourceDeviceId
                        ?? _settings.SelectedSourceDeviceId;

                    SourceDevices.Clear();
                    foreach (AudioDeviceInfo dev in devices)
                    {
                        var preference = _memory.Get(dev.Id);
                        _memory.Remember(dev.Id, dev.FriendlyName, preference);
                        dev.SetAlias(preference.Alias);
                        SourceDevices.Add(dev);
                    }

                    var chosenSource = _transition.Resolve(devices, previousSourceId);
                    SelectedSourceDevice = chosenSource;
                    chosenSourceId = chosenSource?.Id;
                    if (IsSourceMissing)
                    {
                        _syncShutdown?.Cancel();
                        _syncAssistant.StopClickTest();
                    }
                    NotifyTransition();

                    OutputDevices.Clear();
                    foreach (AudioDeviceInfo dev in devices)
                    {
                        bool isPrimary = string.Equals(dev.Id, chosenSourceId, StringComparison.OrdinalIgnoreCase);
                        var vm = new OutputDeviceViewModel(
                            dev,
                            OnOutputSelectionChanged,
                            OnOutputVolumeChanged,
                            OnOutputMuteChanged,
                            OnOutputDelayChanged,
                            OnOutputPanChanged,
                            OnOutputMonoChanged,
                            OnOutputEqChanged,
                            OnOutputEqBandChanged)
                        {
                            IsPrimarySource = isPrimary
                        };

                        vm.ApplyPreference(_memory.Get(dev.Id));
                        if (_savedStates.TryGetValue(dev.Id, out SavedDeviceProfile? saved))
                        {
                            vm.RestoreSettingsSilently(_memory.Restore(dev.Id, saved, present.Contains(dev.Id)));
                            if (vm.IsSelected && !vm.IsPrimarySource)
                            {
                                outputsToRestore.Add((vm.Id, vm.ToEngineSettings()));
                            }
                        }

                        OutputDevices.Add(vm);
                    }

                    SortDeviceCards();
                    LanMixer.SyncDevices(devices);
                    Diagnostics.TopologyChanged();
                    Diagnostics.RefreshResult(true);
                    if (StatusText == LocalizationService.Instance["diag.scanFail"])
                        StatusText = FormatLocalizedStatus(_statusKey, _statusArg);
                    ToggleRoutingCommand.RaiseCanExecuteChanged();
                    OnPropertyChanged(nameof(OutputSummaryText));
                    UpdateSmartBluetoothHint();
                    UpdateLiveStatusBanner();
                    NotifyTrayQuickMenu();
                }
                finally
                {
                    _isRefreshing = false;
                }
            });

            if (_disposed) return;

            await _audioOpGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_disposed)
                {
                    await Task.Run(() =>
                    {
                        if (_disposed) return;
                        foreach (string id in manualOutputs) _engine.DisableOutput(id);
                        if (!StringComparer.OrdinalIgnoreCase.Equals(chosenSourceId, _requestedSource)) return;
                        _engine.SetSourceDevice(chosenSourceId);
                        foreach ((string id, OutputDeviceSettings settings) in outputsToRestore)
                        {
                            EnableScaledOutput(id, settings);
                        }
                    }).ConfigureAwait(false);
                }
            }
            finally
            {
                _audioOpGate.Release();
            }

            if (!_initialAutoStartDone)
            {
                _initialAutoStartDone = true;
                if (chosenSourceId != null && _autoStartRouting && outputsToRestore.Count > 0 && !_disposed)
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (!_disposed && !_transition.Paused && !IsRouting &&
                            StringComparer.OrdinalIgnoreCase.Equals(SelectedSourceDevice?.Id, chosenSourceId))
                            _ = ToggleRoutingAsync();
                    });
                }
            }

            if (!_disposed && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                _ = _dispatcher.BeginInvoke(UpdateLiveStatusBanner);
                _ = RefreshConflictingPinnedAppsAsync(chosenSourceId);
            }
        }
        catch (TaskCanceledException) when (_disposed || _dispatcher.HasShutdownStarted) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("Device refresh: {0} ({1:X8})", ex.GetType().Name, ex.HResult);
            ReportRefreshFailure();
        }
    }

    private void ReportRefreshFailure()
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            Diagnostics.RefreshResult(false);
            StatusText = LocalizationService.Instance["diag.scanFail"];
        });
    }

    private void ApplySourceSelection(AudioDeviceInfo? newSource)
    {
        if (_disposed) return;

        string? newSourceId = newSource?.Id;
        foreach (OutputDeviceViewModel vm in OutputDevices)
        {
            bool isPrimary = string.Equals(vm.Id, newSourceId, StringComparison.OrdinalIgnoreCase);
            vm.IsPrimarySource = isPrimary;
            if (isPrimary)
            {
                vm.ErrorText = null;
            }
        }

        OnPropertyChanged(nameof(OutputSummaryText));
        UpdateSmartBluetoothHint();
        SortDeviceCards();
        NotifyTrayQuickMenu();
        _ = ApplySourceSelectionAsync(newSourceId);
    }

    private async Task ApplySourceSelectionAsync(string? newSourceId)
    {
        await _audioOpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            bool switchedDefault = await Task.Run(
                () => StringComparer.OrdinalIgnoreCase.Equals(newSourceId, _requestedSource) &&
                    _engine.SetSourceDevice(newSourceId, setAsWindowsDefault: true)).ConfigureAwait(false);

            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                if (switchedDefault && !string.IsNullOrEmpty(newSourceId))
                {
                    foreach (AudioDeviceInfo dev in SourceDevices)
                    {
                        dev.IsDefault = string.Equals(dev.Id, newSourceId, StringComparison.OrdinalIgnoreCase);
                    }
                }

                OnPropertyChanged(nameof(OutputSummaryText));
                UpdateLiveStatusBanner();
            });

            _ = RefreshConflictingPinnedAppsAsync(newSourceId);
        }
        catch { }
        finally
        {
            _audioOpGate.Release();
        }
    }

    private void OnOutputSelectionChanged(OutputDeviceViewModel vm)
    {
        if (_disposed) return;

        _savedStates[vm.Id] = vm.ToSavedProfile();
        PersistDeviceStates();
        OnPropertyChanged(nameof(OutputSummaryText));
        UpdateSmartBluetoothHint();
        NotifyTrayQuickMenu();

        string deviceId = vm.Id;
        bool isSelected = vm.IsSelected;
        OutputDeviceSettings settings = vm.ToEngineSettings();
        if (!isSelected) vm.ErrorText = null;

        _ = ApplyOutputSelectionAsync(vm, deviceId, isSelected, settings);
    }

    private async Task ApplyOutputSelectionAsync(
        OutputDeviceViewModel vm,
        string deviceId,
        bool isSelected,
        OutputDeviceSettings settings)
    {
        await _audioOpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            bool enabledOk = true;
            await Task.Run(() =>
            {
                if (_disposed) return;
                if (isSelected) enabledOk = EnableScaledOutput(deviceId, settings);
                if (!isSelected || !enabledOk) _engine.DisableOutput(deviceId);
            }).ConfigureAwait(false);

            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;

                if (isSelected && !enabledOk)
                {
                    vm.SetSelectionSilently(false);
                    _savedStates[vm.Id] = vm.ToSavedProfile();
                    PersistDeviceStates();
                }

                OnPropertyChanged(nameof(OutputSummaryText));
                UpdateSmartBluetoothHint();
                UpdateLiveStatusBanner();
                NotifyTrayQuickMenu();
            });
        }
        catch { }
        finally
        {
            _audioOpGate.Release();
        }
    }

    private void OnOutputVolumeChanged(OutputDeviceViewModel vm)
    {
        _savedStates[vm.Id] = vm.ToSavedProfile();
        PersistDeviceStates();
        _engine.UpdateOutputVolume(vm.Id, MasterVolume.Scale(vm.VolumeScalar));
    }

    private void OnOutputMuteChanged(OutputDeviceViewModel vm)
    {
        _savedStates[vm.Id] = vm.ToSavedProfile();
        PersistDeviceStates();
        _engine.UpdateOutputMute(vm.Id, vm.IsMuted);
    }

    private void OnOutputDelayChanged(OutputDeviceViewModel vm)
    {
        _savedStates[vm.Id] = vm.ToSavedProfile();
        PersistDeviceStates();
        _engine.UpdateOutputDelay(vm.Id, vm.DelayMs);
    }

    private void OnOutputPanChanged(OutputDeviceViewModel vm)
    {
        _savedStates[vm.Id] = vm.ToSavedProfile();
        PersistDeviceStates();
        _engine.UpdateOutputPan(vm.Id, (float)vm.Pan);
    }

    private void OnOutputMonoChanged(OutputDeviceViewModel vm)
    {
        _savedStates[vm.Id] = vm.ToSavedProfile();
        PersistDeviceStates();
        _engine.UpdateOutputMono(vm.Id, vm.IsMono);
    }

    private void OnOutputEqChanged(OutputDeviceViewModel vm)
    {
        _savedStates[vm.Id] = vm.ToSavedProfile();
        PersistDeviceStates();
        _engine.UpdateOutputEqualizer(vm.Id, vm.EqEnabled, vm.GetEqBandsArray());
    }

    private void OnOutputEqBandChanged(OutputDeviceViewModel vm, int bandIndex, float gainDb)
    {
        _savedStates[vm.Id] = vm.ToSavedProfile();
        PersistDeviceStates();
        _engine.UpdateOutputEqualizerBand(vm.Id, bandIndex, gainDb);
    }

    private void UpdateLiveStatusBanner()
    {
        if (IsRouting)
        {
            int count = _engine.ActiveOutputCount;
            _statusKey = count switch
            {
                0 => "status.routingActiveZero",
                1 => "status.routingActiveOne",
                _ => "status.routingActiveMany"
            };
            _statusArg = count > 1 ? count.ToString() : null;
            StatusText = FormatLocalizedStatus(_statusKey, _statusArg);
            HasStatusError = false;
            RoutingUiStateChanged?.Invoke(true, StatusText);
        }
    }

    private static string FormatLocalizedStatus(string key, string? arg)
    {
        LocalizationService loc = LocalizationService.Instance;
        return arg is null ? loc[key] : loc.Format(key, arg);
    }

    private string LocalizeEngineMessage(bool isRouting, string rawMessage, out string key, out string? arg)
    {
        arg = null;
        if (isRouting)
        {
            int count = _engine.ActiveOutputCount;
            key = count switch
            {
                0 => "status.routingActiveZero",
                1 => "status.routingActiveOne",
                _ => "status.routingActiveMany"
            };
            arg = count > 1 ? count.ToString() : null;
            return FormatLocalizedStatus(key, arg);
        }

        if (rawMessage.StartsWith("Idle – routing stopped", StringComparison.OrdinalIgnoreCase))
        {
            key = "status.idleStopped";
            return FormatLocalizedStatus(key, null);
        }

        if (rawMessage.StartsWith("Routing stopped – no source", StringComparison.OrdinalIgnoreCase))
        {
            key = "status.routingStoppedNoSource";
            return FormatLocalizedStatus(key, null);
        }

        if (rawMessage.Equals("Routing stopped", StringComparison.OrdinalIgnoreCase))
        {
            key = "status.routingStopped";
            return FormatLocalizedStatus(key, null);
        }

        if (rawMessage.StartsWith("No active playback device", StringComparison.OrdinalIgnoreCase))
        {
            key = "status.noPlaybackDevice";
            return FormatLocalizedStatus(key, null);
        }

        if (rawMessage.StartsWith("Source device disconnected", StringComparison.OrdinalIgnoreCase))
        {
            key = "status.sourceDisconnected";
            return FormatLocalizedStatus(key, null);
        }

        const string failedPrefix = "Failed to start routing: ";
        if (rawMessage.StartsWith(failedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            key = "status.failedToStart";
            arg = rawMessage[failedPrefix.Length..];
            return FormatLocalizedStatus(key, arg);
        }

        const string interruptedPrefix = "Source capture interrupted: ";
        if (rawMessage.StartsWith(interruptedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            key = "status.sourceInterrupted";
            arg = rawMessage[interruptedPrefix.Length..];
            return FormatLocalizedStatus(key, arg);
        }

        key = "status.routingStopped";
        return rawMessage;
    }

    private async Task RefreshConflictingPinnedAppsAsync(string? targetSourceId)
    {
        if (_disposed) return;

        IReadOnlyList<string> conflicting = await Task.Run(
            () => _appPolicyService.GetAppsPinnedToOtherDevices(targetSourceId)).ConfigureAwait(false);

        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

        await _dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            _conflictingPinnedApps = conflicting;
            OnPropertyChanged(nameof(HasConflictingPinnedApps));
            OnPropertyChanged(nameof(ConflictingPinnedAppsWarning));
        });
    }

    private async Task ResetConflictingAppsAsync()
    {
        if (_disposed) return;
        await Task.Run(() => _appPolicyService.TryClearAllPersistedEndpoints(out _)).ConfigureAwait(false);
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        await RefreshConflictingPinnedAppsAsync(SelectedSourceDevice?.Id).ConfigureAwait(false);
        AppRouting.RefreshSessions(forceDeviceReload: false);
    }

    private void ClearDeviceErrors()
    {
        foreach (OutputDeviceViewModel vm in OutputDevices) vm.ErrorText = null;
    }

    private void OnEngineDevicesChanged()
    {
        if (_disposed) return;

        _ = RefreshDevicesAsync();
        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    AppRouting.OnDevicesTopologyChanged();
                    if (IsMicDenoiserTab)
                    {
                        _ = MicDenoiser.RefreshDevicesAsync();
                    }
                }
            });
        }
    }

    private void OnSaveFailed(string reason)
    {
        if (_dispatcher.HasShutdownStarted) return;
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            HasStatusError = true;
            StatusText = LocalizationService.Instance.Format("settings.saveFailed", reason);
        });
    }

    private void OnEngineRoutingStateChanged(bool isRouting, string message)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            IsRouting = isRouting;
            ToggleRoutingCommand.RaiseCanExecuteChanged();
            string localized = LocalizeEngineMessage(isRouting, message, out string key, out string? arg);
            _statusKey = key;
            _statusArg = arg;
            StatusText = localized;
            HasStatusError = !isRouting && (message.Contains("Failed", StringComparison.OrdinalIgnoreCase)
                || message.Contains("disconnected", StringComparison.OrdinalIgnoreCase)
                || message.Contains("interrupted", StringComparison.OrdinalIgnoreCase));
            Diagnostics.RoutingChanged(isRouting, HasStatusError);
            RoutingUiStateChanged?.Invoke(isRouting, localized);
        });
    }

    private void OnEngineOutputDeviceError(string deviceId, string errorMessage)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            OutputDeviceViewModel? vm = OutputDevices.FirstOrDefault(
                d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            Diagnostics.Record(DiagnosticEvent.OutputError);
            if (vm is not null) vm.ErrorText = errorMessage;
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _syncShutdown?.Cancel();
        _meterTimer.Stop();
        _tabRefresh.Stop();
        _tabRefresh.Tick -= OnTabSettled;
        _meterTimer.Tick -= OnMeterTimerTick;
        MicDenoiser.PropertyChanged -= OnMeterStateChanged;
        LanMixer.PropertyChanged -= OnMeterStateChanged;

        SettingsService.FlushPending();
        SettingsService.SaveFailed -= OnSaveFailed;

        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        ThemeService.Instance.ThemeChanged -= OnThemeChanged;
        Diagnostics.Dispose();
        Updates.Dispose();
        AppRouting.Dispose();
        MicDenoiser.Dispose();
        LanMixer.Dispose();
        _syncAssistant.ClickTestStateChanged -= OnClickTestStateChanged;
        _engine.DevicesChanged -= OnEngineDevicesChanged;
        _engine.RoutingStateChanged -= OnEngineRoutingStateChanged;
        _engine.OutputDeviceError -= OnEngineOutputDeviceError;
        _engine.BluetoothDeviceActivated -= OnBluetoothDeviceActivated;
    }
}
