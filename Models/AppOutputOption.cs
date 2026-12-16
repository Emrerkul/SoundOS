using System.ComponentModel;
using MultiAudioRouter.Localization;

namespace MultiAudioRouter.Models;

public sealed class AppOutputOption : INotifyPropertyChanged
{
    private string _displayName = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string? DeviceId { get; init; }

    public bool IsSystemDefault => DeviceId is null;

    public required string DisplayName
    {
        get => IsSystemDefault ? LocalizationService.Instance["appRouting.systemDefault"] : _displayName;
        init => _displayName = value;
    }

    public void RefreshLocalizedProperties()
    {
        if (IsSystemDefault)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        }
    }

    public override string ToString() => DisplayName;
}
