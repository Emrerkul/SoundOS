using MultiAudioRouter.Audio;

namespace MultiAudioRouter.ViewModels;

// The device and preset values always remain unscaled. Apply this factor only
// at the boundary between the UI and the existing secondary output API.
public sealed class MasterVolumeViewModel : ObservableObject
{
    private readonly Action _changed;
    private double _percent;
    private bool _muted;
    private volatile float _factor;

    public MasterVolumeViewModel(double percent, bool muted, Action changed)
    {
        _percent = Normalize(percent);
        _muted = muted;
        _changed = changed;
        _factor = CalculateFactor();
        ToggleMuteCommand = new RelayCommand(() => IsMuted = !IsMuted);
    }

    public RelayCommand ToggleMuteCommand { get; }
    public double Percent
    {
        get => _percent;
        set { if (SetProperty(ref _percent, Normalize(value))) Update(); }
    }
    public bool IsMuted
    {
        get => _muted;
        set { if (SetProperty(ref _muted, value)) Update(); }
    }
    public string Label => $"{Percent:0}%";

    private static double Normalize(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 100;
    private float CalculateFactor() => IsMuted ? 0f : (float)(Percent / 100);

    private void Update()
    {
        _factor = CalculateFactor();
        OnPropertyChanged(nameof(Label));
        _changed();
    }

    internal float Scale(float volume) => volume * _factor;

    // Enables can run off the UI thread and take time to initialize WASAPI.
    internal bool Enable(string id, OutputDeviceSettings raw,
        Func<string, OutputDeviceSettings, bool> enable, Action<string, float> update)
    {
        float volume = Scale(raw.Volume);
        bool ok = enable(id, raw with { Volume = volume });
        float latest = Scale(raw.Volume);
        if (ok && latest != volume) update(id, latest);
        return ok;
    }
}
