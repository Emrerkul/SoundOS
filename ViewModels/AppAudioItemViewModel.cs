using System.Windows.Input;
using System.Windows.Media;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Models;

namespace MultiAudioRouter.ViewModels;

public sealed class AppAudioItemViewModel : ObservableObject
{
    private readonly Action<AppAudioItemViewModel> _onVolumeChanged;
    private readonly Action<AppAudioItemViewModel> _onMuteChanged;
    private readonly Action<AppAudioItemViewModel, AppOutputOption?> _onOutputDeviceChanged;
    private readonly Action<AppAudioItemViewModel> _onToggleMultiOutputShare;

    private string _appName;
    private string _processName;
    private ImageSource? _icon;
    private bool _isPlaying;
    private double _volumePercent;
    private bool _isMuted;
    private bool _isMultiOutputShared;
    private AppOutputOption? _selectedOutputDevice;
    private string? _errorText;
    private bool _isDropdownOpen;
    private bool _isDraggingSlider;
    private bool _suppressCallbacks;

    public AppAudioItemViewModel(
        AppAudioSessionSnapshot snapshot,
        AppOutputOption? initialOutput,
        Action<AppAudioItemViewModel> onVolumeChanged,
        Action<AppAudioItemViewModel> onMuteChanged,
        Action<AppAudioItemViewModel, AppOutputOption?> onOutputDeviceChanged,
        Action<AppAudioItemViewModel> onToggleMultiOutputShare)
    {
        ProcessId = snapshot.ProcessId;
        _appName = snapshot.AppName;
        _processName = snapshot.ProcessName;
        _icon = snapshot.Icon;
        _isPlaying = snapshot.IsPlaying;
        _volumePercent = Math.Clamp(Math.Round(snapshot.Volume * 100.0), 0.0, 100.0);
        _isMuted = snapshot.IsMuted;
        _selectedOutputDevice = initialOutput;

        _onVolumeChanged = onVolumeChanged;
        _onMuteChanged = onMuteChanged;
        _onOutputDeviceChanged = onOutputDeviceChanged;
        _onToggleMultiOutputShare = onToggleMultiOutputShare;

        ToggleMuteCommand = new RelayCommand(() => IsMuted = !IsMuted);
        ToggleMultiOutputShareCommand = new RelayCommand(() => _onToggleMultiOutputShare(this), () => ProcessLoopbackCapture.IsSupported);
    }

    public uint ProcessId { get; }

    public ICommand ToggleMuteCommand { get; }

    public RelayCommand ToggleMultiOutputShareCommand { get; }

    public bool IsMultiOutputShared
    {
        get => _isMultiOutputShared;
        set
        {
            if (SetProperty(ref _isMultiOutputShared, value))
            {
                OnPropertyChanged(nameof(MultiShareButtonLabel));
            }
        }
    }

    public string MultiShareButtonLabel => IsMultiOutputShared
        ? LocalizationService.Instance["appRouting.sharingActive"]
        : LocalizationService.Instance["appRouting.shareMulti"];

    public string AppName
    {
        get => _appName;
        private set => SetProperty(ref _appName, value);
    }

    public string ProcessSubtitle => IsPlaying
        ? $"{_processName} · {LocalizationService.Instance["appRouting.stateActive"]}"
        : $"{_processName} · {LocalizationService.Instance["appRouting.stateIdle"]}";

    public void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(ProcessSubtitle));
        OnPropertyChanged(nameof(MultiShareButtonLabel));
    }

    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            if (SetProperty(ref _icon, value))
            {
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    public bool HasIcon => Icon is not null;

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                OnPropertyChanged(nameof(ProcessSubtitle));
            }
        }
    }

    public double VolumePercent
    {
        get => _volumePercent;
        set
        {
            double clamped = Math.Clamp(Math.Round(value), 0.0, 100.0);
            if (SetProperty(ref _volumePercent, clamped))
            {
                OnPropertyChanged(nameof(VolumeLabel));
                if (!_suppressCallbacks)
                {
                    _onVolumeChanged(this);
                }
            }
        }
    }

    public string VolumeLabel => $"{VolumePercent:0}%";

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

    public AppOutputOption? SelectedOutputDevice
    {
        get => _selectedOutputDevice;
        set
        {
            if (ReferenceEquals(_selectedOutputDevice, value))
            {
                return;
            }

            _selectedOutputDevice = value;
            OnPropertyChanged();

            if (!_suppressCallbacks)
            {
                ErrorText = null;
                _onOutputDeviceChanged(this, value);
            }
        }
    }

    public string? ErrorText
    {
        get => _errorText;
        set => SetProperty(ref _errorText, value);
    }

    public bool IsDropdownOpen
    {
        get => _isDropdownOpen;
        set => SetProperty(ref _isDropdownOpen, value);
    }

    public bool IsDraggingSlider
    {
        get => _isDraggingSlider;
        set => SetProperty(ref _isDraggingSlider, value);
    }

    public bool IsInteracting => IsDropdownOpen || IsDraggingSlider;

    public void UpdateFromSnapshot(AppAudioSessionSnapshot snapshot, AppOutputOption? matchedOutput)
    {
        _suppressCallbacks = true;
        try
        {
            AppName = snapshot.AppName;
            if (!string.Equals(_processName, snapshot.ProcessName, StringComparison.Ordinal))
            {
                _processName = snapshot.ProcessName;
                OnPropertyChanged(nameof(ProcessSubtitle));
            }

            if (Icon is null && snapshot.Icon is not null)
            {
                Icon = snapshot.Icon;
            }

            IsPlaying = snapshot.IsPlaying;

            if (!IsDraggingSlider)
            {
                VolumePercent = Math.Clamp(Math.Round(snapshot.Volume * 100.0), 0.0, 100.0);
                IsMuted = snapshot.IsMuted;
            }

            if (!IsDropdownOpen && matchedOutput is not null)
            {
                _selectedOutputDevice = matchedOutput;
                OnPropertyChanged(nameof(SelectedOutputDevice));
            }
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SetOutputDeviceSilently(AppOutputOption? output)
    {
        _suppressCallbacks = true;
        try
        {
            _selectedOutputDevice = output;
            OnPropertyChanged(nameof(SelectedOutputDevice));
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }
}
