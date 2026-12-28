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
/// 2. Measure a primary pulse and its delayed copy through the running output pipeline.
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

    internal static float[] Chirp(int rate)
    {
        int length = Math.Max(64, (int)(rate * 0.060));
        var pulse = new float[length];
        for (int i = 0; i < length; i++)
        {
            double freq = 900.0 + 1600.0 * i / length;
            pulse[i] = (float)(0.42 * Math.Sin(Math.PI * i / length) * Math.Sin(2 * Math.PI * freq * i / rate));
        }
        return pulse;
    }

    // Normalized matched filter: search for the actual waveform, independent of gain and polarity.
    private static int FindChirp(float[] audio, int start, int end, float[] template, int rate)
    {
        var hit = Match(audio,start,end,template,rate);
        return hit.Quality >= 0.20 ? hit.Position : -1;
    }

    private static (int Position, double Quality) Match(float[] audio, int start, int end, float[] template, int rate)
    {
        int step = Math.Max(1, rate / 16000);
        double reference = 0;
        for (int j = 0; j < template.Length; j += step) reference += template[j] * template[j];
        int best = -1;
        double score = 0;
        for (int i = start; i + template.Length <= end; i++)
        {
            double power = 0, dot = 0;
            for (int j = 0; j < template.Length; j += step)
            {
                float x = audio[i+j];
                power += x*x;
                dot += x*template[j];
            }
            if (power < 1e-10 * template.Length / step) continue;
            double candidate = dot * dot / (power * reference);
            if (candidate > score) { best = i; score = candidate; }
        }
        return (best, Math.Sqrt(score));
    }

    internal static int? RoutedDelta(float[] samples, int start, int rate, int probeMs)
    {
        if (start < 0 || rate is < 16000 or > 192000 || probeMs is < 500 or > 1000) return null;
        int split = start + rate * (probeMs - 180) / 1000;
        if (split <= start || split >= samples.Length) return null;
        float[] template = Chirp(rate);
        int primary = FindChirp(samples, start, split, template, rate);
        int secondary = FindChirp(samples, split, samples.Length, template, rate);
        if (primary < 0 || secondary < 0) return null;
        int delta = probeMs - (int)Math.Round((secondary-primary) * 1000.0 / rate);
        return Math.Abs(delta) <= 400 ? delta : null;
    }

    public event Action<int, double, int>? PairMeasurement;

    internal static int? PairDelta(float[] left, float[]? right, int mark, int rate, Action<int, double, int>? report = null)
    {
        if (mark < 0 || rate is < 16000 or > 192000) return null;
        var up = Chirp(rate);
        var down = up.Reverse().ToArray();
        int Detect(int ms, float[] template)
        {
            int start = mark + (int)Math.Round(rate * ms / 1000.0);
            int end = Math.Min(left.Length, start + rate * 7 / 10);
            if (start >= end) return -1;
            var hit = Match(left, start, end, template, rate);
            if (right != null)
            {
                var alternate = Match(right, start, Math.Min(right.Length, end), template, rate);
                if (alternate.Quality > hit.Quality) hit = alternate;
            }
            int lag = hit.Position < 0 ? -1 : (int)Math.Round((hit.Position-start)*1000.0/rate);
            report?.Invoke(ms, hit.Quality, lag);
            return hit.Quality >= 0.20 ? hit.Position-start : -1;
        }
        var deltas = new List<int>(3);
        for (int k = 0; k < PairProbe.FirstMs.Length; k++)
        {
            int a = Detect(PairProbe.FirstMs[k], up);
            int b = Detect(PairProbe.SecondMs[k], down);
            if (a < 0 || b < 0) continue;
            int difference = (int)Math.Round((a-b)*1000.0/rate);
            if (Math.Abs(difference) <= 450) deltas.Add(difference);
        }
        return Consensus(deltas);
    }

    internal static int? Consensus(List<int> deltas)
    {
        if (deltas.Count < 2) return null;
        deltas.Sort();
        if (deltas[^1]-deltas[0] <= 12) return (int)Math.Round(deltas.Average());
        if (deltas.Count != 3) return null;
        bool low = deltas[1]-deltas[0] <= 12;
        bool high = deltas[2]-deltas[1] <= 12;
        if (low == high) return null;
        return (int)Math.Round((deltas[1]+(low ? deltas[0] : deltas[2]))/2.0);
    }

    public Task<(bool Success, int RecommendedDelayMs, int RawDeltaMs, string Message)> MeasureRoutedAsync(
        string primaryDeviceId, int probeMs, CancellationToken cancellationToken = default)
        => MeasureAsync(primaryDeviceId, probeMs, null, null, false, cancellationToken);

    public Task<(bool Success, int RecommendedDelayMs, int RawDeltaMs, string Message)> MeasurePairAsync(
        AudioRouterEngine engine, string first, string second, bool keepDelay = false, CancellationToken cancellationToken = default)
        => MeasureAsync(first, 700, engine, second, keepDelay, cancellationToken);

    private async Task<(bool Success, int RecommendedDelayMs, int RawDeltaMs, string Message)> MeasureAsync(
        string primaryDeviceId, int probeMs, AudioRouterEngine? engine, string? second, bool keepDelay,
        CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return (false, 0, 0, "Service disposed.");
        }

        StopClickTest();

        if (probeMs is < 500 or > 1000) throw new ArgumentOutOfRangeException(nameof(probeMs));
        return await Task.Run(() =>
        {
            MMDevice? mic = null;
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

                using var input = CalibrationInput.Open(mic);
                var format = input.MixFormat;
                int rate = format.SampleRate;
                int channels = format.Channels;
                bool floating = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                    (format is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
                if (!(floating && format.BitsPerSample == 32) && format.BitsPerSample != 16)
                    throw new NotSupportedException(format.ToString());

                using var dev = engine == null ? enumerator.GetDevice(primaryDeviceId) : null;
                using var output = dev == null ? null : new WasapiOut(dev, AudioClientShareMode.Shared, false, 30);
                if (dev != null)
                {
                    var mix = dev.AudioClient.MixFormat;
                    output!.Init(new SingleImpulseProvider(mix.SampleRate, mix.Channels));
                }
                PairProbe? pair = null;
                bool stable = true;
                var reader = input.AudioCaptureClient;
                var samples = new float[rate * (engine == null ? 3 : 6)];
                var other = channels > 1 ? new float[samples.Length] : null;
                float[] block = new float[input.BufferSize * channels];
                short[] pcm = new short[block.Length];
                int count = 0, mark = -1;
                input.Start();
                try
                {
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    while (timer.ElapsedMilliseconds < (engine == null ? probeMs + 1100 : 5350) && count < samples.Length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (mark < 0 && timer.ElapsedMilliseconds >= 300)
                        {
                            mark = count;
                            if (engine == null) output!.Play();
                            else pair = engine.BeginPair(primaryDeviceId, second!, keepDelay);
                        }
                        if (reader.GetNextPacketSize() == 0) { Thread.Sleep(4); continue; }
                        IntPtr ptr = reader.GetBuffer(out int frames, out var flags);
                        try
                        {
                            int n = Math.Min(frames, samples.Length - count);
                            if ((flags & AudioClientBufferFlags.Silent) == 0)
                            {
                                if (floating) Marshal.Copy(ptr, block, 0, n * channels);
                                else Marshal.Copy(ptr, pcm, 0, n * channels);
                                for (int i = 0; i < n; i++)
                                {
                                    int pos = i * channels;
                                    samples[count+i] = floating ? block[pos] : pcm[pos] / 32768f;
                                    if (other != null)
                                        other[count+i] = floating ? block[pos+1] : pcm[pos+1] / 32768f;
                                }
                            }
                            count += n;
                        }
                        finally { reader.ReleaseBuffer(frames); }
                    }
                }
                finally
                {
                    if (pair != null) stable = engine!.EndPair(pair);
                    input.Stop();
                    output?.Stop();
                }
                if (!stable) return (false, 0, 0, LocalizationService.Instance["sync.unstable"]);
                if (mark < 0 || count < mark + rate * probeMs / 1000)
                    return (false, 0, 0, LocalizationService.Instance["sync.tooShort"]);

                cancellationToken.ThrowIfCancellationRequested();
                if (engine != null)
                {
                    int? offset = PairDelta(samples, other, mark, rate, PairMeasurement);
                    return offset is int ms
                        ? (true, Math.Abs(ms), ms, string.Empty)
                        : (false, 0, 0, LocalizationService.Instance["sync.pairFailed"]);
                }
                int? delta = RoutedDelta(samples, mark, rate, probeMs);
                if (delta == null && other != null)
                    delta = RoutedDelta(other, mark, rate, probeMs);
                if (delta is not int rawDeltaMs)
                    return (false, 0, 0, LocalizationService.Instance["sync.noPulses"]);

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
                try { mic?.Dispose(); } catch { }
            }
        }, cancellationToken);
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
            _pulse = Chirp(sampleRate);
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
