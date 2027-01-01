using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Windows.Input;
using System.Windows.Threading;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Models;
using MultiAudioRouter.Services;

namespace MultiAudioRouter.ViewModels;

/// <summary>
/// ViewModel for the Real-Time Microphone Noise Suppressor tab.
/// </summary>
public sealed class MicDenoiserViewModel : ObservableObject, IDisposable
{
    private readonly MicNoiseSuppressorService _service;
    private readonly AudioRouterEngine _engine;
    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;

    private AudioDeviceInfo? _selectedMic;
    private AudioDeviceInfo? _selectedOutput;
    private int _selectedLevelIndex;
    private bool _bypassDenoise;
    private double _outputVolumePercent = 100.0;
    private bool _isRunning;
    private string _statusText = string.Empty;
    private bool _hasError;
    private bool _hasVirtualCable;
    private double _inputPeak;
    private double _outputPeak;
    private volatile bool _disposed;

    public MicDenoiserViewModel(
        MicNoiseSuppressorService service,
        AudioRouterEngine engine,
        AppSettings settings,
        Dispatcher dispatcher)
    {
        _service = service;
        _engine = engine;
        _settings = settings;
        _dispatcher = dispatcher;

        CaptureDevices = new ObservableCollection<AudioDeviceInfo>();
        OutputDevices = new ObservableCollection<AudioDeviceInfo>();
        SuppressionLevels = new ObservableCollection<string>();
        RebuildSuppressionLevels();

        _selectedLevelIndex = Math.Clamp(settings.NoiseSuppressionLevel, 0, 3);
        _service.Level = (NoiseSuppressionLevel)_selectedLevelIndex;
        _statusText = LocalizationService.Instance["mic.idleStatus"];

        ToggleCommand = new RelayCommand(Toggle, () => CaptureDevices.Count > 0 && OutputDevices.Count > 0);
        RefreshCommand = new RelayCommand(() => _ = RefreshDevicesAsync());

        _service.StateChanged += OnServiceStateChanged;
        _ = RefreshDevicesAsync();
    }

    public ObservableCollection<AudioDeviceInfo> CaptureDevices { get; }
    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; }
    public ObservableCollection<string> SuppressionLevels { get; }

    public RelayCommand ToggleCommand { get; }
    public ICommand RefreshCommand { get; }

    public AudioDeviceInfo? SelectedMic
    {
        get => _selectedMic;
        set => SetProperty(ref _selectedMic, value);
    }

    public AudioDeviceInfo? SelectedOutput
    {
        get => _selectedOutput;
        set => SetProperty(ref _selectedOutput, value);
    }

    public int SelectedLevelIndex
    {
        get => _selectedLevelIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, 3);
            if (SetProperty(ref _selectedLevelIndex, clamped))
            {
                _service.Level = (NoiseSuppressionLevel)clamped;
                _settings.NoiseSuppressionLevel = clamped;
                SettingsService.SaveDebounced(_settings);
            }
        }
    }

    public bool BypassDenoise
    {
        get => _bypassDenoise;
        set
        {
            if (SetProperty(ref _bypassDenoise, value))
            {
                _service.BypassDenoise = value;
            }
        }
    }

    public double OutputVolumePercent
    {
        get => _outputVolumePercent;
        set
        {
            double clamped = Math.Clamp(Math.Round(value), 0.0, 200.0);
            if (SetProperty(ref _outputVolumePercent, clamped))
            {
                OnPropertyChanged(nameof(OutputVolumeLabel));
                _service.OutputVolume = (float)(clamped / 100.0);
            }
        }
    }

    public string OutputVolumeLabel => $"{OutputVolumePercent:0}%";

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(ActionButtonText));
            }
        }
    }

    public string ActionButtonText => IsRunning
        ? LocalizationService.Instance["mic.stop"]
        : LocalizationService.Instance["mic.start"];

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public bool HasVirtualCable
    {
        get => _hasVirtualCable;
        private set => SetProperty(ref _hasVirtualCable, value);
    }

    public double InputPeak
    {
        get => _inputPeak;
        private set => SetProperty(ref _inputPeak, value);
    }

    public double OutputPeak
    {
        get => _outputPeak;
        private set => SetProperty(ref _outputPeak, value);
    }

    public void RefreshLocalizedProperties()
    {
        RebuildSuppressionLevels();
        OnPropertyChanged(nameof(ActionButtonText));
        if (!IsRunning && !HasError)
        {
            StatusText = LocalizationService.Instance["mic.idleStatus"];
        }
    }

    private void RebuildSuppressionLevels()
    {
        int prevIndex = _selectedLevelIndex;
        LocalizationService loc = LocalizationService.Instance;
        SuppressionLevels.Clear();
        SuppressionLevels.Add(loc["mic.levelLight"]);
        SuppressionLevels.Add(loc["mic.levelMedium"]);
        SuppressionLevels.Add(loc["mic.levelHigh"]);
        SuppressionLevels.Add(loc["mic.levelAggressive"]);
        _selectedLevelIndex = -1;
        OnPropertyChanged(nameof(SelectedLevelIndex));
        _selectedLevelIndex = Math.Clamp(prevIndex, 0, 3);
        OnPropertyChanged(nameof(SelectedLevelIndex));
    }

    public void UpdateMeters()
    {
        if (!_isRunning)
        {
            if (_inputPeak > 0) InputPeak = 0;
            if (_outputPeak > 0) OutputPeak = 0;
            return;
        }

        InputPeak = _service.InputPeakLevel;
        OutputPeak = _service.OutputPeakLevel;
    }

    private readonly object _refreshLock = new();
    private bool _refreshing, _refreshAgain;

    public async Task RefreshDevicesAsync()
    {
        lock (_refreshLock)
        {
            if (_disposed) return;
            if (_refreshing)
            {
                _refreshAgain = true;
                return;
            }
            _refreshing = true;
        }

        // At most one device scan can be in flight. Coalesce topology bursts.
        try
        {
            while (true)
            {
                await ReadDevicesAsync().ConfigureAwait(false);
                lock (_refreshLock)
                {
                    if (!_refreshAgain || _disposed)
                    {
                        _refreshing = false;
                        return;
                    }
                    _refreshAgain = false;
                }
            }
        }
        catch
        {
            lock (_refreshLock) _refreshing = _refreshAgain = false;
            throw;
        }
    }

    private async Task ReadDevicesAsync()
    {
        if (_disposed) return;

        (IReadOnlyList<AudioDeviceInfo> mics, IReadOnlyList<AudioDeviceInfo>? outs) = await Task.Run(() =>
            (MicNoiseSuppressorService.GetActiveCaptureDevices(), _engine.GetActivePlaybackDevices())).ConfigureAwait(false);
        if (outs is null) return;

        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

        await _dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;

            string? prevMic = SelectedMic?.Id;
            string? prevOut = SelectedOutput?.Id;

            CaptureDevices.Clear();
            foreach (AudioDeviceInfo m in mics) CaptureDevices.Add(m);

            OutputDevices.Clear();
            foreach (AudioDeviceInfo o in outs) OutputDevices.Add(o);

            SelectedMic = CaptureDevices.FirstOrDefault(d => string.Equals(d.Id, prevMic, StringComparison.OrdinalIgnoreCase))
                ?? CaptureDevices.FirstOrDefault(d => d.IsDefault)
                ?? CaptureDevices.FirstOrDefault();

            AudioDeviceInfo? virtualOut = OutputDevices.FirstOrDefault(d => d.DeviceType == AudioDeviceType.Virtual);
            HasVirtualCable = virtualOut is not null;

            SelectedOutput = OutputDevices.FirstOrDefault(d => string.Equals(d.Id, prevOut, StringComparison.OrdinalIgnoreCase))
                ?? virtualOut
                ?? OutputDevices.FirstOrDefault(d => d.IsDefault)
                ?? OutputDevices.FirstOrDefault();

            ToggleCommand.RaiseCanExecuteChanged();
        });
    }

    private void Toggle()
    {
        if (_disposed) return;

        if (IsRunning)
        {
            _ = Task.Run(() => _service.Stop());
            return;
        }

        string? micId = SelectedMic?.Id;
        string? outId = SelectedOutput?.Id;
        HasError = false;
        _ = Task.Run(() =>
        {
            bool ok = _service.Start(micId, outId, out string msg);
            if (!ok)
            {
                _ = _dispatcher.BeginInvoke(() =>
                {
                    HasError = true;
                    StatusText = msg;
                });
            }
        });
    }

    private void OnServiceStateChanged(bool running, string msg)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;

        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            IsRunning = running;
            HasError = !running
                && !string.Equals(msg, LocalizationService.Instance["mic.stoppedStatus"], StringComparison.Ordinal)
                && !string.Equals(msg, LocalizationService.Instance["mic.idleStatus"], StringComparison.Ordinal);
            StatusText = msg;
            if (!running)
            {
                InputPeak = 0;
                OutputPeak = 0;
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _service.StateChanged -= OnServiceStateChanged;
    }
}

/// <summary>
/// ViewModel for LAN DeviceConnect (Cross-PC Wi-Fi Audio Bridge with PIN & Ear Pan).
/// </summary>
public sealed class LanMixerViewModel : ObservableObject, IDisposable
{
    private readonly LanDeviceConnectService _service;
    private readonly AudioRouterEngine _engine;
    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;

    private string _localIpText;
    private string _hostPin;
    private bool _isHosting;
    private string _hostStatusText = string.Empty;

    private string _remoteHostIp;
    private string _remotePin = string.Empty;
    private AudioDeviceInfo? _selectedClientOutput;
    private double _clientVolumePercent = 100.0;
    private double _clientPan;
    private bool _clientIsMono;
    private bool _isReceiving;
    private bool _isConnecting;
    private string _clientStatusText = string.Empty;
    private bool _hasClientError;
    private double _receiverPeak;
    private string _receiverMetricsText = string.Empty;
    private volatile bool _disposed;

    public LanMixerViewModel(
        LanDeviceConnectService service,
        AudioRouterEngine engine,
        AppSettings settings,
        Dispatcher dispatcher)
    {
        _service = service;
        _engine = engine;
        _settings = settings;
        _dispatcher = dispatcher;

        OutputDevices = new ObservableCollection<AudioDeviceInfo>();
        _localIpText = LanDeviceConnectService.GetLocalLanAddresses();
        _hostPin = _service.HostPin;
        _remoteHostIp = settings.LastLanHostIp ?? string.Empty;
        _hostStatusText = LocalizationService.Instance["lan.hostIdle"];
        _clientStatusText = LocalizationService.Instance["lan.clientIdle"];

        ToggleHostCommand = new RelayCommand(ToggleHost);
        RegeneratePinCommand = new RelayCommand(() => HostPin = _service.RegeneratePin(), () => !IsHosting);
        ToggleClientCommand = new RelayCommand(() => _ = ToggleClientAsync(), () => !IsConnecting);
        SetPanLeftCommand = new RelayCommand(() => ClientPan = -1.0);
        SetPanCenterCommand = new RelayCommand(() => ClientPan = 0.0);
        SetPanRightCommand = new RelayCommand(() => ClientPan = 1.0);

        _service.HostStateChanged += OnHostStateChanged;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        _service.ClientStateChanged += OnClientStateChanged;
    }

    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; }

    public ICommand ToggleHostCommand { get; }
    public RelayCommand RegeneratePinCommand { get; }
    public RelayCommand ToggleClientCommand { get; }
    public ICommand SetPanLeftCommand { get; }
    public ICommand SetPanCenterCommand { get; }
    public ICommand SetPanRightCommand { get; }

    public string LocalIpText
    {
        get => _localIpText;
        private set => SetProperty(ref _localIpText, value);
    }

    public string HostPin
    {
        get => _hostPin;
        private set => SetProperty(ref _hostPin, value);
    }

    public bool IsHosting
    {
        get => _isHosting;
        private set
        {
            if (SetProperty(ref _isHosting, value))
            {
                OnPropertyChanged(nameof(HostButtonText));
                RegeneratePinCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string HostButtonText => IsHosting
        ? LocalizationService.Instance["lan.stopHost"]
        : LocalizationService.Instance["lan.startHost"];

    public string HostStatusText
    {
        get => _hostStatusText;
        private set => SetProperty(ref _hostStatusText, value);
    }

    public string RemoteHostIp
    {
        get => _remoteHostIp;
        set
        {
            if (SetProperty(ref _remoteHostIp, value))
            {
                _settings.LastLanHostIp = value.Trim();
                SettingsService.SaveDebounced(_settings);
            }
        }
    }

    public string HostCode => _service.HostCode;
    public string RemoteCode { get; set; } = string.Empty;

    public string RemotePin
    {
        get => _remotePin;
        set => SetProperty(ref _remotePin, value);
    }

    public AudioDeviceInfo? SelectedClientOutput
    {
        get => _selectedClientOutput;
        set => SetProperty(ref _selectedClientOutput, value);
    }

    public double ClientVolumePercent
    {
        get => _clientVolumePercent;
        set
        {
            double clamped = Math.Clamp(Math.Round(value), 0.0, 200.0);
            if (SetProperty(ref _clientVolumePercent, clamped))
            {
                OnPropertyChanged(nameof(ClientVolumeLabel));
                _service.UpdateClientAudio((float)(clamped / 100.0), (float)_clientPan, _clientIsMono);
            }
        }
    }

    public string ClientVolumeLabel => $"{ClientVolumePercent:0}%";

    public double ClientPan
    {
        get => _clientPan;
        set
        {
            double clamped = Math.Clamp(Math.Round(value * 20.0) / 20.0, -1.0, 1.0);
            if (SetProperty(ref _clientPan, clamped))
            {
                OnPropertyChanged(nameof(ClientPanLabel));
                _service.UpdateClientAudio((float)(_clientVolumePercent / 100.0), (float)clamped, _clientIsMono);
            }
        }
    }

    public string ClientPanLabel => ClientPan switch
    {
        <= -0.95 => "L",
        >= 0.95 => "R",
        < -0.04 => $"L{Math.Abs(ClientPan) * 100:0}",
        > 0.04 => $"R{ClientPan * 100:0}",
        _ => "C"
    };

    public bool ClientIsMono
    {
        get => _clientIsMono;
        set
        {
            if (SetProperty(ref _clientIsMono, value))
            {
                _service.UpdateClientAudio((float)(_clientVolumePercent / 100.0), (float)_clientPan, value);
            }
        }
    }

    public bool IsReceiving
    {
        get => _isReceiving;
        private set
        {
            if (SetProperty(ref _isReceiving, value))
            {
                OnPropertyChanged(nameof(ClientButtonText));
            }
        }
    }

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value))
            {
                ToggleClientCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ClientButtonText => IsReceiving || _service.IsReconnecting
        ? LocalizationService.Instance["lan.disconnect"]
        : LocalizationService.Instance["lan.connect"];

    public string ClientStatusText
    {
        get => _clientStatusText;
        private set => SetProperty(ref _clientStatusText, value);
    }

    public bool HasClientError
    {
        get => _hasClientError;
        private set => SetProperty(ref _hasClientError, value);
    }

    public double ReceiverPeak
    {
        get => _receiverPeak;
        private set => SetProperty(ref _receiverPeak, value);
    }

    public string ReceiverMetricsText
    {
        get => _receiverMetricsText;
        private set => SetProperty(ref _receiverMetricsText, value);
    }

    public void SyncDevices(IReadOnlyList<AudioDeviceInfo> playbackDevices)
    {
        string? prev = SelectedClientOutput?.Id;
        OutputDevices.Clear();
        foreach (AudioDeviceInfo d in playbackDevices)
        {
            OutputDevices.Add(d);
        }

        SelectedClientOutput = OutputDevices.FirstOrDefault(d => string.Equals(d.Id, prev, StringComparison.OrdinalIgnoreCase))
            ?? OutputDevices.FirstOrDefault(d => d.IsDefault)
            ?? OutputDevices.FirstOrDefault();

        RefreshAddresses();
    }

    public void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(HostButtonText));
        OnPropertyChanged(nameof(ClientButtonText));
        if (!IsHosting) HostStatusText = LocalizationService.Instance["lan.hostIdle"];
        if (!IsReceiving && !_service.IsReconnecting && !HasClientError) ClientStatusText = LocalizationService.Instance["lan.clientIdle"];
    }

    public void UpdateMeters()
    {
        if (!_isReceiving)
        {
            if (_receiverPeak > 0) ReceiverPeak = 0;
            if (!string.IsNullOrEmpty(_receiverMetricsText)) ReceiverMetricsText = string.Empty;
            return;
        }

        ReceiverPeak = _service.ReceiverPeakLevel;
        ReceiverMetricsText = $"{_service.ReceiverBufferedMs:0} ms · {_service.ReceivedPackets} blocks";
    }

    private void OnAddressChanged(object? sender, EventArgs e)
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (!_disposed) RefreshAddresses();
        });
    }

    private void RefreshAddresses()
    {
        LocalIpText = LanDeviceConnectService.GetLocalLanAddresses();
        if (IsHosting && _service.ConnectedClientCount == 0)
            HostStatusText = LocalizationService.Instance.Format("lan.hostingStatus",
                LocalIpText, LanDeviceConnectService.ControlPort, HostPin);
    }

    private void ToggleHost()
    {
        if (_disposed) return;

        if (IsHosting)
        {
            _ = Task.Run(() => _service.StopHost());
            return;
        }

        RefreshAddresses();
        string? srcId = _engine.SourceDeviceId ?? _engine.TryGetDefaultPlaybackDeviceId();
        _ = Task.Run(() => _service.StartHost(srcId, out _));
    }

    private async Task ToggleClientAsync()
    {
        if (_disposed) return;

        if (IsReceiving || _service.IsReconnecting)
        {
            await Task.Run(() => _service.StopClient()).ConfigureAwait(false);
            return;
        }

        IsConnecting = true;
        HasClientError = false;
        ClientStatusText = LocalizationService.Instance["lan.connecting"];
        try
        {
            string outId = SelectedClientOutput?.Id ?? string.Empty;
            (bool ok, string msg) = await _service.StartClientAsync(
                RemoteHostIp,
                RemotePin,
                RemoteCode,
                outId,
                (float)(ClientVolumePercent / 100.0),
                (float)ClientPan,
                ClientIsMono).ConfigureAwait(false);

            if (!_disposed && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    HasClientError = !ok;
                    if (!ok || _service.IsReceiving) ClientStatusText = msg;
                });
            }
        }
        finally
        {
            if (!_disposed && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                await _dispatcher.InvokeAsync(() => IsConnecting = false);
            }
        }
    }

    private void OnHostStateChanged(bool hosting, string msg)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            IsHosting = hosting;
            OnPropertyChanged(nameof(HostCode));
            HostStatusText = msg;
            RefreshAddresses();
        });
    }

    private void OnClientStateChanged(bool receiving, string msg)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            IsReceiving = receiving;
            OnPropertyChanged(nameof(ClientButtonText));
            ClientStatusText = msg;
            if (!receiving)
            {
                ReceiverPeak = 0;
                ReceiverMetricsText = string.Empty;
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        _service.HostStateChanged -= OnHostStateChanged;
        _service.ClientStateChanged -= OnClientStateChanged;
    }
}
