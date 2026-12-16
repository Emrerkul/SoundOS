using System.Runtime.InteropServices;
using MultiAudioRouter.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Real-time telemetry snapshot for an active secondary output pipeline.
/// </summary>
public readonly record struct OutputPipelineMetrics(
    float PeakLevel,
    double BufferedMs,
    double DriftRate,
    long UnderrunCount);

/// <summary>
/// Manages an independent playback pipeline for a single secondary output device:
/// AdaptiveJitterBufferProvider (pre-buffer + clock-drift compensation) ->
/// Channel Mapper -> WdlResamplingSampleProvider -> 10-Band EQ -> Click-free Delay (0–1000 ms) ->
/// Gain/Boost (0–200% + Soft Limiter) / Pan / Mono / Peak VU -> WasapiOut.
/// </summary>
public sealed class OutputStreamPipeline : IDisposable
{
    private const int WiredWasapiLatencyMs = 60;
    private const int WiredFallbackLatencyMs = 80;
    private const int BluetoothWasapiLatencyMs = 100;
    private const int BluetoothFallbackLatencyMs = 120;
    public const int MaxDelayMs = 1000;

    private readonly object _syncLock = new();
    private readonly MMDevice _device;
    private readonly AdaptiveJitterBufferProvider _jitterBuffer;
    private readonly EqualizerSampleProvider _eqProvider;
    private readonly DelaySampleProvider _delayProvider;
    private readonly GainSampleProvider _gainProvider;
    private readonly WasapiOut _wasapiOut;
    private volatile bool _disposed;

    public OutputStreamPipeline(
        MMDevice device,
        WaveFormat captureFormat,
        AudioDeviceType deviceType,
        OutputDeviceSettings settings)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        ArgumentNullException.ThrowIfNull(captureFormat);

        DeviceId = device.ID;
        DeviceName = device.FriendlyName;
        DeviceType = deviceType;

        bool isBluetooth = deviceType == AudioDeviceType.Bluetooth;

        _jitterBuffer = isBluetooth
            ? new AdaptiveJitterBufferProvider(
                captureFormat,
                targetFillMs: 70,
                preBufferMs: 60,
                maxFillMs: 260,
                capacityMs: 600,
                deadbandMs: 14)
            : new AdaptiveJitterBufferProvider(
                captureFormat,
                targetFillMs: 40,
                preBufferMs: 35,
                maxFillMs: 180,
                capacityMs: 400,
                deadbandMs: 8);

        WaveFormat targetFormat = device.AudioClient.MixFormat;
        ISampleProvider pipeline = _jitterBuffer;

        // 1. Match channel layout if source and target differ.
        if (pipeline.WaveFormat.Channels != targetFormat.Channels)
        {
            pipeline = BuildChannelAdapter(pipeline, targetFormat.Channels);
        }

        // 2. Resample if source and target sample rates differ.
        if (pipeline.WaveFormat.SampleRate != targetFormat.SampleRate)
        {
            pipeline = new WdlResamplingSampleProvider(pipeline, targetFormat.SampleRate);
        }

        // 3. Apply per-device 10-band Peaking EQ (0% CPU bypass when disabled or flat).
        _eqProvider = new EqualizerSampleProvider(pipeline);
        _eqProvider.SetAllBands(settings.EqEnabled, settings.EqBands);

        // 4. Apply click-free per-device delay compensation (0 - 1000 ms).
        _delayProvider = new DelaySampleProvider(_eqProvider, MaxDelayMs)
        {
            DelayMs = settings.DelayMs
        };

        // 5. Apply per-device volume/boost (0 - 200% + soft limiter), mute, pan, mono & peak VU.
        _gainProvider = new GainSampleProvider(_delayProvider)
        {
            Volume = settings.Volume,
            IsMuted = settings.IsMuted,
            Pan = settings.Pan,
            IsMono = settings.IsMono
        };

        // 6. Initialize WASAPI Shared Mode output with device-appropriate latency & safe fallback.
        int primaryLatency = isBluetooth ? BluetoothWasapiLatencyMs : WiredWasapiLatencyMs;
        int fallbackLatency = isBluetooth ? BluetoothFallbackLatencyMs : WiredFallbackLatencyMs;
        _wasapiOut = CreateAndInitWasapiOut(device, _gainProvider, primaryLatency, fallbackLatency);
        _wasapiOut.PlaybackStopped += OnPlaybackStopped;
    }

    public string DeviceId { get; }

    public string DeviceName { get; }

    public AudioDeviceType DeviceType { get; }

    public event Action<string, Exception>? PipelineFaulted;

    public OutputPipelineMetrics GetMetrics()
    {
        if (_disposed)
        {
            return default;
        }

        return new OutputPipelineMetrics(
            PeakLevel: _gainProvider.PeakLevel,
            BufferedMs: _jitterBuffer.BufferedMs,
            DriftRate: _jitterBuffer.CurrentRate,
            UnderrunCount: _jitterBuffer.UnderrunCount);
    }

    public void Start()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _wasapiOut.Play();
        }
    }

    public void WriteCapturedAudio(byte[] buffer, int offset, int count)
    {
        if (_disposed || count <= 0)
        {
            return;
        }

        try
        {
            _jitterBuffer.AddBytes(buffer, offset, count);
        }
        catch (ObjectDisposedException)
        {
            // Ignore race during shutdown.
        }
        catch (Exception)
        {
            // Never allow one secondary output failure to disrupt sibling outputs on the capture thread.
        }
    }

    public void ApplySettings(OutputDeviceSettings settings)
    {
        _gainProvider.Volume = settings.Volume;
        _gainProvider.IsMuted = settings.IsMuted;
        _gainProvider.Pan = settings.Pan;
        _gainProvider.IsMono = settings.IsMono;
        _delayProvider.DelayMs = settings.DelayMs;
        _eqProvider.SetAllBands(settings.EqEnabled, settings.EqBands);
    }

    public void SetVolume(float volume) => _gainProvider.Volume = volume;

    public void SetMuted(bool isMuted) => _gainProvider.IsMuted = isMuted;

    public void SetDelayMs(int delayMs) => _delayProvider.DelayMs = delayMs;

    public void SetPan(float pan) => _gainProvider.Pan = pan;

    public void SetMono(bool isMono) => _gainProvider.IsMono = isMono;

    public void SetEqualizer(bool enabled, float[]? bands) => _eqProvider.SetAllBands(enabled, bands);

    public void SetEqualizerBand(int bandIndex, float gainDb) => _eqProvider.SetBandGain(bandIndex, gainDb);

    private static ISampleProvider BuildChannelAdapter(ISampleProvider source, int targetChannels)
    {
        int sourceChannels = source.WaveFormat.Channels;
        if (sourceChannels == 1 && targetChannels == 2)
        {
            return new MonoToStereoSampleProvider(source);
        }

        if (sourceChannels == 2 && targetChannels == 1)
        {
            return new StereoToMonoSampleProvider(source);
        }

        var multiplexer = new MultiplexingSampleProvider(new[] { source }, targetChannels);
        for (int outChannel = 0; outChannel < targetChannels; outChannel++)
        {
            multiplexer.ConnectInputToOutput(outChannel % sourceChannels, outChannel);
        }

        return multiplexer;
    }

    private static WasapiOut CreateAndInitWasapiOut(
        MMDevice device,
        ISampleProvider provider,
        int primaryLatencyMs,
        int fallbackLatencyMs)
    {
        WasapiOut? primary = null;
        try
        {
            primary = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: primaryLatencyMs);
            primary.Init(provider);
            return primary;
        }
        catch
        {
            try
            {
                primary?.Dispose();
            }
            catch
            {
            }

            WasapiOut? fallback = null;
            try
            {
                fallback = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: false, latency: fallbackLatencyMs);
                fallback.Init(provider);
                return fallback;
            }
            catch
            {
                try
                {
                    fallback?.Dispose();
                }
                catch
                {
                }

                throw;
            }
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (!_disposed && e.Exception is not null)
        {
            PipelineFaulted?.Invoke(DeviceId, e.Exception);
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _wasapiOut.PlaybackStopped -= OnPlaybackStopped;

            try { _wasapiOut.Stop(); }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (Exception) { }

            try { _wasapiOut.Dispose(); }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (Exception) { }

            try { _device.Dispose(); }
            catch (COMException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (Exception) { }
        }
    }
}
