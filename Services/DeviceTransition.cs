using MultiAudioRouter.Models;

namespace MultiAudioRouter.Services;

internal sealed class DeviceTransition
{
    public bool Paused { get; private set; }
    public string? WaitingFor { get; private set; }

    public AudioDeviceInfo? Resolve(IReadOnlyList<AudioDeviceInfo> active, string? previousId)
    {
        string? preferred = WaitingFor ?? previousId;
        if (string.IsNullOrEmpty(preferred))
            return active.FirstOrDefault(d => d.IsDefault) ?? active.FirstOrDefault();

        var exact = active.FirstOrDefault(d => StringComparer.OrdinalIgnoreCase.Equals(d.Id, preferred));
        WaitingFor = exact == null ? preferred : null;
        // A returning source can be displayed again, but cannot trigger playback.
        if (exact == null) Paused = true;
        return exact;
    }

    public void ConfirmSelection()
    {
        WaitingFor = null;
        Paused = false;
    }
}
