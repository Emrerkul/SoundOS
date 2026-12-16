using System.Runtime.InteropServices;
using MultiAudioRouter.Localization;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Built-in Synchronization Assistant:
/// 1. Rhythmic Click / Metronome Test — plays crisp, transient audio clicks on the primary source
///    (which naturally fan out through SoundOS to all secondary outputs) so the user can dial
///    each device's delay slider until both ears merge into a single sharp click.
/// 2. Acoustic Auto-Sync via Microphone — plays two isolated sharp chirps sequentially on the primary
///    and target secondary device while recording through the PC microphone, detects acoustic peak
///    arrival times, and calculates the exact latency delta in milliseconds.
/// </summary>
public sealed class SyncAssistantService : IDisposable
{
    private readonly object _lock = new();
    private MMDevice? _clickDevice;
    private WasapiOut? _clickOut;
    private volatile bool _isClickRunning;
    private volatile bool _disposed;

    public bool IsClickTestRunning => _isClickRunning;

    public event Action<bool>? ClickTestStateChanged;

    public bool StartClickTest(string sourceDeviceId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sourceDeviceId))
        {
            return false;
        }

        StopClickTest();

        lock (_lock)
        {
            if (_disposed)
            {
                return false;
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                _clickDevice = enumerator.GetDevice(sourceDeviceId);
                if (_clickDevice.State != DeviceState.Active)
                {
                    _clickDevice.Dispose();
                    _clickDevice = null;
                    return false;
                }

                WaveFormat mix = _clickDevice.AudioClient.MixFormat;
                var clickProvider = new MetronomeClickSampleProvider(mix.SampleRate, mix.Channels, intervalMs: 650);
                _clickOut = new WasapiOut(_clickDevice, AudioClientShareMode.Shared, useEventSync: false, latency: 40);
                _clickOut.Init(clickProvider);
                _clickOut.Play();
                _isClickRunning = true;
            }
            catch
            {
                CleanupClickLocked();
                return false;
            }
        }

        ClickTestStateChanged?.Invoke(true);
        return true;
    }

    public void StopClickTest()
    {
        bool wasRunning;
        lock (_lock)
        {
            wasRunning = _isClickRunning;
            CleanupClickLocked();
        }

        if (wasRunning)
        {
            ClickTestStateChanged?.Invoke(false);
        }
    }

    /// <summary>
    /// Measures acoustic latency difference between <paramref name="primaryDeviceId"/> and
    /// <paramref name="secondaryDeviceId"/> using the default Windows microphone.
    /// Returns positive ms when secondary is ahead of primary (so secondary should be delayed by that amount),
    /// or negative ms when secondary is already lagging behind primary.
    /// </summary>
    public async Task<(bool Success, int RecommendedDelayMs, int RawDeltaMs, string Message)> MeasureAutoSyncAsync(
        string primaryDeviceId,
        string secondaryDeviceId,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return (false, 0, 0, "Service disposed.");
        }

        StopClickTest();

        return await Task.Run(async () =>
        {
            MMDevice? mic = null;
            WasapiCapture? capture = null;
            var recorded = new List<float>(48000 * 3);
            object recLock = new();
            int micSampleRate = 48000;
            int micChannels = 1;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                try
                {
                    mic = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                }
                catch
                {
                    return (false, 0, 0, LocalizationService.Instance["sync.noMic"]);
                }

                capture = new WasapiCapture(mic, useEventSync: false, audioBufferMillisecondsLength: 20);
                micSampleRate = capture.WaveFormat.SampleRate;
                micChannels = Math.Max(1, capture.WaveFormat.Channels);
                bool isFloat = capture.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat ||
                               (capture.WaveFormat.Encoding == WaveFormatEncoding.Extensible && capture.WaveFormat.BitsPerSample == 32);

                capture.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded <= 0) return;
                    lock (recLock)
                    {
                        if (isFloat)
                        {
                            int count = e.BytesRecorded / 4;
                            ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, count * 4));
                            for (int i = 0; i < count; i += micChannels)
                            {
                                recorded.Add(floats[i]);
                            }
                        }
                        else if (capture.WaveFormat.BitsPerSample == 16)
                        {
                            int count = e.BytesRecorded / 2;
                            ReadOnlySpan<short> pcm = MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, count * 2));
                            for (int i = 0; i < count; i += micChannels)
                            {
                                recorded.Add(pcm[i] / 32768.0f);
                            }
                        }
                    }
                };

                capture.StartRecording();
                await Task.Delay(220, cancellationToken).ConfigureAwait(false);

                // Measure noise floor before impulses.
                int noiseSamples;
                lock (recLock) { noiseSamples = recorded.Count; }

                // Pulse 1 on Primary Device.
                int mark1;
                lock (recLock) { mark1 = recorded.Count; }
                await PlaySingleImpulseAsync(enumerator, primaryDeviceId, cancellationToken).ConfigureAwait(false);

                await Task.Delay(650, cancellationToken).ConfigureAwait(false);

                // Pulse 2 on Secondary Device.
                int mark2;
                lock (recLock) { mark2 = recorded.Count; }
                await PlaySingleImpulseAsync(enumerator, secondaryDeviceId, cancellationToken).ConfigureAwait(false);

                await Task.Delay(550, cancellationToken).ConfigureAwait(false);

                capture.StopRecording();

                float[] samples;
                lock (recLock)
                {
                    samples = recorded.ToArray();
                }

                if (samples.Length < mark2 + (micSampleRate / 4))
                {
                    return (false, 0, 0, LocalizationService.Instance["sync.tooShort"]);
                }

                // Estimate ambient noise peak during initial quiet period.
                float noisePeak = 0.005f;
                int quietEnd = Math.Min(noiseSamples, samples.Length);
                for (int i = 0; i < quietEnd; i++)
                {
                    float a = MathF.Abs(samples[i]);
                    if (a > noisePeak) noisePeak = a;
                }

                float threshold = Math.Max(0.03f, noisePeak * 2.5f);

                int peak1 = FindImpulseOnset(samples, mark1, Math.Min(mark2 - 10, samples.Length), threshold);
                int peak2 = FindImpulseOnset(samples, mark2, samples.Length, threshold);

                if (peak1 < 0 || peak2 < 0)
                {
                    return (false, 0, 0, LocalizationService.Instance["sync.noPulses"]);
                }

                double latency1Ms = (peak1 - mark1) * 1000.0 / micSampleRate;
                double latency2Ms = (peak2 - mark2) * 1000.0 / micSampleRate;
                int rawDeltaMs = (int)Math.Round(latency1Ms - latency2Ms);

                // If primary is slower than secondary (rawDeltaMs > 0), delay secondary by rawDeltaMs.
                int recommended = Math.Clamp(rawDeltaMs, 0, OutputStreamPipeline.MaxDelayMs);
                string message = rawDeltaMs >= 0
                    ? LocalizationService.Instance.Format("sync.measuredOk", rawDeltaMs, recommended)
                    : LocalizationService.Instance.Format("sync.secondarySlower", Math.Abs(rawDeltaMs));

                return (true, recommended, rawDeltaMs, message);
            }
            catch (OperationCanceledException)
            {
                return (false, 0, 0, LocalizationService.Instance["sync.canceled"]);
            }
            catch (Exception ex)
            {
                return (false, 0, 0, LocalizationService.Instance.Format("sync.failed", ex.Message));
            }
            finally
            {
                try { capture?.StopRecording(); } catch { }
                try { capture?.Dispose(); } catch { }
                try { mic?.Dispose(); } catch { }
            }
        }, cancellationToken);
    }

    private static async Task PlaySingleImpulseAsync(MMDeviceEnumerator enumerator, string deviceId, CancellationToken ct)
    {
        using MMDevice dev = enumerator.GetDevice(deviceId);
        WaveFormat mix = dev.AudioClient.MixFormat;
        var provider = new SingleImpulseProvider(mix.SampleRate, mix.Channels);
        using var wasapi = new WasapiOut(dev, AudioClientShareMode.Shared, useEventSync: false, latency: 30);
        wasapi.Init(provider);
        wasapi.Play();
        await Task.Delay(120, ct).ConfigureAwait(false);
        wasapi.Stop();
    }

    private static int FindImpulseOnset(float[] samples, int start, int end, float threshold)
    {
        if (start < 0 || end <= start)
        {
            return -1;
        }

        // Find maximum peak in search window first.
        float maxVal = 0f;
        int maxIdx = -1;
        for (int i = start; i < end; i++)
        {
            float a = MathF.Abs(samples[i]);
            if (a > maxVal)
            {
                maxVal = a;
                maxIdx = i;
            }
        }

        if (maxIdx < 0 || maxVal < threshold)
        {
            return -1;
        }

        // Walk backward to leading edge (25% of peak) for sub-millisecond onset accuracy.
        float onsetLevel = Math.Max(threshold, maxVal * 0.25f);
        int onset = maxIdx;
        int walkLimit = Math.Max(start, maxIdx - 600);
        for (int i = maxIdx; i >= walkLimit; i--)
        {
            if (MathF.Abs(samples[i]) >= onsetLevel)
            {
                onset = i;
            }
        }

        return onset;
    }

    private void CleanupClickLocked()
    {
        _isClickRunning = false;
        try { _clickOut?.Stop(); } catch { }
        try { _clickOut?.Dispose(); } catch { }
        _clickOut = null;
        try { _clickDevice?.Dispose(); } catch { }
        _clickDevice = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            CleanupClickLocked();
        }
    }

    private sealed class MetronomeClickSampleProvider : ISampleProvider
    {
        private readonly int _channels;
        private readonly int _intervalFrames;
        private readonly int _pulseFrames;
        private readonly float[] _pulse;
        private int _frameCounter;

        public MetronomeClickSampleProvider(int sampleRate, int channels, int intervalMs)
        {
            _channels = Math.Max(1, channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, _channels);
            _intervalFrames = Math.Max(sampleRate / 4, (int)(sampleRate * (intervalMs / 1000.0)));
            _pulseFrames = Math.Max(48, (int)(sampleRate * 0.008)); // Crisp 8 ms damped 1.8 kHz click
            _pulse = new float[_pulseFrames];

            for (int i = 0; i < _pulseFrames; i++)
            {
                double t = i / (double)sampleRate;
                double env = Math.Exp(-t * 420.0);
                _pulse[i] = (float)(Math.Sin(2.0 * Math.PI * 1800.0 * t) * env * 0.65);
            }
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / _channels;
            int idx = offset;

            for (int f = 0; f < frames; f++)
            {
                int pos = _frameCounter % _intervalFrames;
                float s = pos < _pulseFrames ? _pulse[pos] : 0.0f;
                for (int ch = 0; ch < _channels; ch++)
                {
                    buffer[idx++] = s;
                }

                _frameCounter++;
                if (_frameCounter >= _intervalFrames)
                {
                    _frameCounter = 0;
                }
            }

            return frames * _channels;
        }
    }

    private sealed class SingleImpulseProvider : ISampleProvider
    {
        private readonly int _channels;
        private readonly float[] _pulse;
        private int _framePos;

        public SingleImpulseProvider(int sampleRate, int channels)
        {
            _channels = Math.Max(1, channels);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, _channels);
            int pulseFrames = Math.Max(64, (int)(sampleRate * 0.015)); // 15 ms crisp chirp
            _pulse = new float[pulseFrames];
            for (int i = 0; i < pulseFrames; i++)
            {
                double t = i / (double)sampleRate;
                double freq = 1200.0 + (2200.0 * (i / (double)pulseFrames));
                double env = Math.Sin(Math.PI * i / pulseFrames);
                _pulse[i] = (float)(Math.Sin(2.0 * Math.PI * freq * t) * env * 0.85);
            }
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / _channels;
            int idx = offset;
            for (int f = 0; f < frames; f++)
            {
                float s = _framePos < _pulse.Length ? _pulse[_framePos] : 0.0f;
                _framePos++;
                for (int ch = 0; ch < _channels; ch++)
                {
                    buffer[idx++] = s;
                }
            }

            return frames * _channels;
        }
    }
}
