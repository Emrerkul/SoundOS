using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Bridges Windows Core Audio <see cref="IMMNotificationClient"/> callbacks to managed events
/// for real-time audio device hot-plugging detection.
/// </summary>
public sealed class DeviceNotificationClient : IMMNotificationClient
{
    public event Action<string, DeviceState>? DeviceStateChanged;
    public event Action<string>? DeviceAdded;
    public event Action<string>? DeviceRemoved;
    public event Action<DataFlow, Role, string>? DefaultDeviceChanged;

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        DeviceStateChanged?.Invoke(deviceId, newState);
    }

    public void OnDeviceAdded(string pwstrDeviceId)
    {
        DeviceAdded?.Invoke(pwstrDeviceId);
    }

    public void OnDeviceRemoved(string deviceId)
    {
        DeviceRemoved?.Invoke(deviceId);
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        DefaultDeviceChanged?.Invoke(flow, role, defaultDeviceId);
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
        // Intentionally ignored to avoid unnecessary UI churn from volume/peak meter property updates.
    }
}
