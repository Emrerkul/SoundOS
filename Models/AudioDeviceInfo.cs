using System.ComponentModel;
using MultiAudioRouter.Localization;

namespace MultiAudioRouter.Models;

public sealed class AudioDeviceInfo : INotifyPropertyChanged
{
    private bool _isDefault;

    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Id { get; init; }
    public required string FriendlyName { get; init; }

    public required bool IsDefault
    {
        get => _isDefault;
        set
        {
            if (_isDefault != value)
            {
                _isDefault = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDefault)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
            }
        }
    }

    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public required AudioDeviceType DeviceType { get; init; }

    public string DisplayName => IsDefault
        ? LocalizationService.Instance.Format("device.defaultSuffix", FriendlyName)
        : FriendlyName;

    public string FormatSummary
    {
        get
        {
            LocalizationService loc = LocalizationService.Instance;
            string rateKhz = SampleRate > 0
                ? $"{SampleRate / 1000.0:0.#} kHz"
                : loc["device.unknownRate"];
            string channelText = Channels switch
            {
                1 => loc["device.mono"],
                2 => loc["device.stereo"],
                > 2 => loc.Format("device.channelsFormat", Channels),
                _ => loc["device.unknownChannels"]
            };
            string typeLabel = DeviceType switch
            {
                AudioDeviceType.Bluetooth => loc["device.typeBluetooth"],
                AudioDeviceType.Headphones => loc["device.typeHeadphones"],
                AudioDeviceType.Virtual => loc["device.typeVirtual"],
                AudioDeviceType.Monitor => loc["device.typeDisplayAudio"],
                _ => loc["device.typePlayback"]
            };

            return $"{rateKhz} · {channelText} · {typeLabel}";
        }
    }

    public void RefreshLocalizedProperties()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FormatSummary)));
    }

    public override string ToString() => DisplayName;
}
