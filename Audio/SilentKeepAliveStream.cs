using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Opens a lightweight Shared-mode silent render stream on the active loopback source device.
/// Windows WASAPI Loopback stops emitting packets whenever a render endpoint has no active
/// audio sessions (causing buffer drain and Bluetooth A2DP idle/suspend cutouts). Feeding
/// bit-exact digital silence (0.0f) keeps the Windows Audio Engine mix graph continuously
/// clocked without altering audible output.
/// </summary>
public sealed class SilentKeepAliveStream : IDisposable
{
    private const int KeepAliveLatencyMs = 100;

    private readonly MMDevice _device;
    private readonly WasapiOut _wasapiOut;
    private int _disposed;

    private SilentKeepAliveStream(MMDevice device, WasapiOut wasapiOut)
    {
        _device = device;
        _wasapiOut = wasapiOut;
    }

    public static SilentKeepAliveStream? TryStart(MMDeviceEnumerator enumerator, string deviceId)
    {
        MMDevice? device = null;
        WasapiOut? wasapiOut = null;

        try
        {
            device = enumerator.GetDevice(deviceId);
            if (device.State != DeviceState.Active)
            {
                device.Dispose();
                return null;
            }

            WaveFormat mixFormat = device.AudioClient.MixFormat;
            ISampleProvider silence = new SilenceSampleProvider(mixFormat.SampleRate, mixFormat.Channels);

            wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: false, latency: KeepAliveLatencyMs);
            wasapiOut.Init(silence);
            wasapiOut.Play();

            return new SilentKeepAliveStream(device, wasapiOut);
        }
        catch
        {
            try
            {
                wasapiOut?.Dispose();
            }
            catch
            {
            }

            try
            {
                device?.Dispose();
            }
            catch
            {
            }

            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _wasapiOut.Stop();
        }
        catch (COMException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception)
        {
        }

        try
        {
            _wasapiOut.Dispose();
        }
        catch (COMException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception)
        {
        }

        try
        {
            _device.Dispose();
        }
        catch (COMException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception)
        {
        }
    }

    private sealed class SilenceSampleProvider : ISampleProvider
    {
        public SilenceSampleProvider(int sampleRate, int channels)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(
                Math.Max(8000, sampleRate),
                Math.Max(1, channels));
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) buffer[offset+i] = 0f;
            return count;
        }
    }
}
