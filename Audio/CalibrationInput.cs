using System;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MultiAudioRouter.Audio;

internal static class CalibrationInput
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevices
    {
        void EnumAudioEndpoints();
        void GetDefaultAudioEndpoint();
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid id, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    // Declare the base IAudioClient slots explicitly for COM vtable ordering.
    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClient2
    {
        void Initialize();
        void GetBufferSize();
        void GetStreamLatency();
        void GetCurrentPadding();
        void IsFormatSupported();
        void GetMixFormat();
        void GetDevicePeriod();
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle();
        void GetService();
        void IsOffloadCapable();
        void SetClientProperties(IntPtr properties);
    }

    internal static AudioClient Open(MMDevice device)
    {
        try { return OpenRaw(device.ID); }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotSupportedException)
        {
            var client = device.AudioClient;
            try
            {
                client.Initialize(AudioClientShareMode.Shared, 0, 1000000, 0, client.MixFormat, Guid.Empty);
                return client;
            }
            catch { client.Dispose(); throw; }
        }
    }

    private static AudioClient OpenRaw(string deviceId)
    {
        var type = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true)!;
        var devices = (IDevices)Activator.CreateInstance(type)!;
        try
        {
            devices.GetDevice(deviceId, out var device);
            try
            {
                Guid iid = typeof(IAudioClient2).GUID;
                device.Activate(ref iid, 23, IntPtr.Zero, out object instance);
                var client = new AudioClient((IAudioClient)instance);
                try
                {
                    int size = Marshal.SizeOf<AudioClientProperties>();
                    IntPtr ptr = Marshal.AllocHGlobal(size);
                    try
                    {
                        var props = new AudioClientProperties { cbSize = (uint)size, Options = AudioClientStreamOptions.Raw };
                        Marshal.StructureToPtr(props, ptr, false);
                        ((IClient2)instance).SetClientProperties(ptr);
                    }
                    finally { Marshal.FreeHGlobal(ptr); }
                    client.Initialize(AudioClientShareMode.Shared, 0, 1000000, 0, client.MixFormat, Guid.Empty);
                    return client;
                }
                catch { client.Dispose(); throw; }
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(devices); }
    }
}
