using System.Runtime.InteropServices;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MultiAudioRouter.Audio;

public enum NoiseSuppressionLevel
{
    Light = 0,
    Medium = 1,
    High = 2,
    Aggressive = 3
}

/// <summary>
/// Real-time low-CPU Microphone Noise Suppressor:
/// 1. 85 Hz 2nd-order Butterworth High-Pass Filter (removes fan rumble, AC hum, desk bumps)
/// 2. 512-point Overlap-Add Spectral Wiener Suppressor with adaptive noise-floor tracking
///    and temporal gain smoothing (eliminates stationary PC fan, room hiss, keyboard hum without musical noise)
/// 3. Smooth RMS Noise Gate + Soft Limiter
/// Zero CPU when stopped; routes cleaned microphone audio to any output device (e.g., VB-Cable Input
/// for Discord/Zoom/OBS, or headphones for live monitoring).
/// </summary>
public sealed class MicNoiseSuppressorService : IDisposable
{
    private readonly object _lock = new();
    private MMDevice? _captureDevice;
    private WasapiCapture? _capture;
    private MMDevice? _outputDevice;
    private WasapiOut? _wasapiOut;
    private AdaptiveJitterBufferProvider? _jitterBuffer;
    private SpectralNoiseSuppressorProvider? _denoiser;
    private GainSampleProvider? _outputGain;
    private NoiseSuppressionLevel _level = NoiseSuppressionLevel.Medium;
    private bool _bypassDenoise;
    private float _outputVolume = 1.0f;
    private volatile bool _isRunning;
    private volatile bool _disposed;

    public event Action<bool, string>? StateChanged;

    public bool IsRunning => _isRunning;

    public float InputPeakLevel => _denoiser?.InputPeak ?? 0f;

    public float OutputPeakLevel => _outputGain?.PeakLevel ?? 0f;

    public NoiseSuppressionLevel Level
    {
        get => _level;
        set
        {
            _level = value;
            SpectralNoiseSuppressorProvider? d = _denoiser;
            if (d is not null)
            {
                d.Level = value;
            }
        }
    }

    public bool BypassDenoise
    {
        get => _bypassDenoise;
        set
        {
            _bypassDenoise = value;
            SpectralNoiseSuppressorProvider? d = _denoiser;
            if (d is not null)
            {
                d.Bypass = value;
            }
        }
    }

    public float OutputVolume
    {
        get => _outputVolume;
        set
        {
            _outputVolume = Math.Clamp(value, 0f, 2f);
            GainSampleProvider? g = _outputGain;
            if (g is not null)
            {
                g.Volume = _outputVolume;
            }
        }
    }

    public static IReadOnlyList<AudioDeviceInfo> GetActiveCaptureDevices()
    {
        var results = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using MMDevice def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                defaultId = def.ID;
            }
            catch { }

            foreach (MMDevice dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    int rate = 0;
                    int ch = 0;
                    try
                    {
                        using var client = dev.AudioClient;
                        WaveFormat wf = client.MixFormat;
                        rate = wf.SampleRate;
                        ch = wf.Channels;
                    }
                    catch { }

                    results.Add(new AudioDeviceInfo
                    {
                        Id = dev.ID,
                        FriendlyName = dev.FriendlyName,
                        IsDefault = string.Equals(dev.ID, defaultId, StringComparison.OrdinalIgnoreCase),
                        SampleRate = rate,
                        Channels = ch,
                        DeviceType = AudioRouterEngine.DetectDeviceType(dev, dev.FriendlyName)
                    });
                }
                catch { }
                finally
                {
                    dev.Dispose();
                }
            }
        }
        catch
        {
        }

        results.Sort((a, b) =>
        {
            int cmp = b.IsDefault.CompareTo(a.IsDefault);
            return cmp != 0 ? cmp : string.Compare(a.FriendlyName, b.FriendlyName, StringComparison.OrdinalIgnoreCase);
        });
        return results;
    }

    public bool Start(string? captureDeviceId, string? outputDeviceId, out string message)
    {
        if (_disposed)
        {
            message = "Service disposed.";
            return false;
        }

        Stop();

        lock (_lock)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                _captureDevice = string.IsNullOrWhiteSpace(captureDeviceId)
                    ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                    : enumerator.GetDevice(captureDeviceId);

                if (_captureDevice.State != DeviceState.Active)
                {
                    throw new InvalidOperationException("Selected microphone is not active.");
                }

                _outputDevice = string.IsNullOrWhiteSpace(outputDeviceId)
                    ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                    : enumerator.GetDevice(outputDeviceId);

                if (_outputDevice.State != DeviceState.Active)
                {
                    throw new InvalidOperationException("Selected target output device is not active.");
                }

                _capture = new WasapiCapture(_captureDevice, useEventSync: false, audioBufferMillisecondsLength: 20);
                WaveFormat capFormat = _capture.WaveFormat;

                _jitterBuffer = new AdaptiveJitterBufferProvider(
                    capFormat,
                    targetFillMs: 25,
                    preBufferMs: 20,
                    maxFillMs: 120,
                    capacityMs: 300,
                    deadbandMs: 8);

                ISampleProvider chain = _jitterBuffer;

                // Mix capture down to mono if stereo mic, process denoising in mono for half the CPU.
                if (chain.WaveFormat.Channels > 1)
                {
                    chain = new StereoToMonoSampleProvider(chain);
                }

                _denoiser = new SpectralNoiseSuppressorProvider(chain)
                {
                    Level = _level,
                    Bypass = _bypassDenoise
                };
                chain = _denoiser;

                WaveFormat outFormat = _outputDevice.AudioClient.MixFormat;
                if (chain.WaveFormat.Channels != outFormat.Channels)
                {
                    if (chain.WaveFormat.Channels == 1 && outFormat.Channels == 2)
                    {
                        chain = new MonoToStereoSampleProvider(chain);
                    }
                    else
                    {
                        var mux = new MultiplexingSampleProvider(new[] { chain }, outFormat.Channels);
                        for (int i = 0; i < outFormat.Channels; i++)
                        {
                            mux.ConnectInputToOutput(0, i);
                        }

                        chain = mux;
                    }
                }

                if (chain.WaveFormat.SampleRate != outFormat.SampleRate)
                {
                    chain = new WdlResamplingSampleProvider(chain, outFormat.SampleRate);
                }

                _outputGain = new GainSampleProvider(chain)
                {
                    Volume = _outputVolume
                };

                _wasapiOut = new WasapiOut(_outputDevice, AudioClientShareMode.Shared, useEventSync: false, latency: 40);
                _wasapiOut.Init(_outputGain);

                _capture.DataAvailable += OnMicDataAvailable;
                _capture.RecordingStopped += OnMicRecordingStopped;

                _capture.StartRecording();
                _wasapiOut.Play();
                _isRunning = true;

                message = LocalizationService.Instance.Format("mic.activeStatus", _captureDevice.FriendlyName, _outputDevice.FriendlyName);
            }
            catch (Exception ex)
            {
                CleanupLocked();
                message = LocalizationService.Instance.Format("mic.failedStatus", ex.Message);
                StateChanged?.Invoke(false, message);
                return false;
            }
        }

        StateChanged?.Invoke(true, message);
        return true;
    }

    public void Stop()
    {
        bool wasRunning;
        lock (_lock)
        {
            wasRunning = _isRunning;
            CleanupLocked();
        }

        if (wasRunning)
        {
            StateChanged?.Invoke(false, LocalizationService.Instance["mic.stoppedStatus"]);
        }
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_isRunning || e.BytesRecorded <= 0)
        {
            return;
        }

        _jitterBuffer?.AddBytes(e.Buffer, 0, e.BytesRecorded);
    }

    private void OnMicRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (!_disposed && e.Exception is not null)
        {
            Stop();
            StateChanged?.Invoke(false, LocalizationService.Instance.Format("mic.interruptedStatus", e.Exception.Message));
        }
    }

    private void CleanupLocked()
    {
        _isRunning = false;
        if (_capture is not null)
        {
            _capture.DataAvailable -= OnMicDataAvailable;
            _capture.RecordingStopped -= OnMicRecordingStopped;
            try { _capture.StopRecording(); } catch { }
            try { _capture.Dispose(); } catch { }
            _capture = null;
        }

        try { _wasapiOut?.Stop(); } catch { }
        try { _wasapiOut?.Dispose(); } catch { }
        _wasapiOut = null;

        try { _captureDevice?.Dispose(); } catch { }
        _captureDevice = null;

        try { _outputDevice?.Dispose(); } catch { }
        _outputDevice = null;

        _jitterBuffer = null;
        _denoiser = null;
        _outputGain = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            CleanupLocked();
        }
    }

    /// <summary>
    /// Zero-allocation 512-point Overlap-Add (50% hop) Spectral Wiener Noise Suppressor
    /// + 85 Hz Butterworth High-Pass Filter + Smooth RMS Noise Gate.
    /// </summary>
    private sealed class SpectralNoiseSuppressorProvider : ISampleProvider
    {
        private const int FftSize = 512;
        private const int HopSize = FftSize / 2;
        private const int HalfBins = (FftSize / 2) + 1;

        private readonly ISampleProvider _source;
        private readonly float[] _window = new float[FftSize];
        private readonly float[] _inFifo = new float[FftSize];
        private readonly float[] _outFifo = new float[HopSize];
        private readonly float[] _overlap = new float[HopSize];
        private readonly float[] _fftReal = new float[FftSize];
        private readonly float[] _fftImag = new float[FftSize];
        private readonly float[] _noisePsd = new float[HalfBins];
        private readonly float[] _prevGain = new float[HalfBins];
        private readonly float[] _rawScratch = new float[4096];

        // 85 Hz 2nd-order Butterworth High-Pass coefficients & state
        private readonly float _hpB0, _hpB1, _hpB2, _hpA1, _hpA2;
        private float _hpZ1, _hpZ2;

        private int _inFill = HopSize;
        private int _outPos;
        private int _frameCount;
        private float _gateEnvelope = 1.0f;
        private float _inputPeak;
        private volatile int _level = (int)NoiseSuppressionLevel.Medium;
        private volatile bool _bypass;

        public SpectralNoiseSuppressorProvider(ISampleProvider source)
        {
            _source = source;
            WaveFormat = source.WaveFormat;

            // Hann analysis/synthesis window (COLA at 50% overlap when using sqrt-Hann on both sides)
            for (int i = 0; i < FftSize; i++)
            {
                double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / FftSize));
                _window[i] = (float)Math.Sqrt(hann);
            }

            for (int k = 0; k < HalfBins; k++)
            {
                _noisePsd[k] = 1e-6f;
                _prevGain[k] = 1.0f;
            }

            // Compute 85 Hz 2nd-order Butterworth HPF
            double fs = Math.Max(8000, WaveFormat.SampleRate);
            double w0 = 2.0 * Math.PI * 85.0 / fs;
            double cosW = Math.Cos(w0);
            double sinW = Math.Sin(w0);
            double alpha = sinW / Math.Sqrt(2.0);
            double a0 = 1.0 + alpha;
            _hpB0 = (float)((1.0 + cosW) * 0.5 / a0);
            _hpB1 = (float)(-(1.0 + cosW) / a0);
            _hpB2 = _hpB0;
            _hpA1 = (float)(-2.0 * cosW / a0);
            _hpA2 = (float)((1.0 - alpha) / a0);
        }

        public WaveFormat WaveFormat { get; }

        public float InputPeak => Volatile.Read(ref _inputPeak);

        public NoiseSuppressionLevel Level
        {
            get => (NoiseSuppressionLevel)_level;
            set => _level = (int)value;
        }

        public bool Bypass
        {
            get => _bypass;
            set => _bypass = value;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int samplesToRead = Math.Min(count, _rawScratch.Length);
            int read = _source.Read(_rawScratch, 0, samplesToRead);
            if (read <= 0)
            {
                return read;
            }

            float rawPeak = 0f;
            for (int i = 0; i < read; i++)
            {
                float a = MathF.Abs(_rawScratch[i]);
                if (a > rawPeak) rawPeak = a;
            }

            float prevPeak = Volatile.Read(ref _inputPeak);
            float nextPeak = rawPeak >= prevPeak ? rawPeak : (prevPeak * 0.80f) + (rawPeak * 0.20f);
            Volatile.Write(ref _inputPeak, Math.Clamp(nextPeak, 0f, 1f));

            if (_bypass)
            {
                Array.Copy(_rawScratch, 0, buffer, offset, read);
                return read;
            }

            for (int i = 0; i < read; i++)
            {
                // Stage 1: High-Pass Filter (85 Hz)
                float x = _rawScratch[i];
                float hp = (_hpB0 * x) + _hpZ1;
                _hpZ1 = (_hpB1 * x) - (_hpA1 * hp) + _hpZ2;
                _hpZ2 = (_hpB2 * x) - (_hpA2 * hp);
                if (MathF.Abs(_hpZ1) < 1e-20f) _hpZ1 = 0f;
                if (MathF.Abs(_hpZ2) < 1e-20f) _hpZ2 = 0f;

                _inFifo[_inFill++] = hp;
                buffer[offset + i] = _outFifo[_outPos++];

                if (_inFill >= FftSize)
                {
                    ProcessFrame();
                    // Shift input FIFO left by HopSize
                    Array.Copy(_inFifo, HopSize, _inFifo, 0, HopSize);
                    _inFill = HopSize;
                    _outPos = 0;
                }
            }

            return read;
        }

        private void ProcessFrame()
        {
            for (int i = 0; i < FftSize; i++)
            {
                _fftReal[i] = _inFifo[i] * _window[i];
                _fftImag[i] = 0f;
            }

            Radix2Fft(_fftReal, _fftImag, inverse: false);

            var level = (NoiseSuppressionLevel)_level;
            (float overSub, float spectralFloor, float gateThresh) = level switch
            {
                NoiseSuppressionLevel.Light => (1.35f, 0.18f, 0.004f),
                NoiseSuppressionLevel.Medium => (2.10f, 0.09f, 0.008f),
                NoiseSuppressionLevel.High => (3.00f, 0.045f, 0.013f),
                _ => (4.00f, 0.02f, 0.020f)
            };

            _frameCount++;
            bool calibrating = _frameCount <= 20; // First ~100 ms calibrates ambient noise quickly

            float speechEnergy = 0f;
            float noiseEnergy = 0f;

            for (int k = 0; k < HalfBins; k++)
            {
                float re = _fftReal[k];
                float im = _fftImag[k];
                float psd = (re * re) + (im * im);

                // Adaptive noise-floor estimator: drops quickly when quieter, rises very slowly when louder
                float nPsd = _noisePsd[k];
                if (calibrating)
                {
                    nPsd = (nPsd * 0.85f) + (psd * 0.15f);
                }
                else if (psd < nPsd * 1.35f)
                {
                    nPsd = (nPsd * 0.94f) + (psd * 0.06f);
                }
                else
                {
                    nPsd = (nPsd * 0.9985f) + (psd * 0.0015f);
                }

                _noisePsd[k] = MathF.Max(nPsd, 1e-10f);

                // Wiener-style spectral gain with over-subtraction + floor
                float cleanEst = psd - (overSub * nPsd);
                float rawGain = cleanEst <= 0f
                    ? spectralFloor
                    : MathF.Max(spectralFloor, cleanEst / (psd + 1e-10f));

                // Smooth gain across time to prevent "musical noise" warble
                float smoothedGain = (_prevGain[k] * 0.65f) + (rawGain * 0.35f);
                _prevGain[k] = smoothedGain;

                // Focus speech energy metric in voice band (bins 3..90 ~ 280 Hz .. 8.4 kHz)
                if (k >= 3 && k <= 90)
                {
                    speechEnergy += psd * smoothedGain;
                    noiseEnergy += nPsd;
                }

                _fftReal[k] = re * smoothedGain;
                _fftImag[k] = im * smoothedGain;

                if (k > 0 && k < FftSize / 2)
                {
                    int mirror = FftSize - k;
                    _fftReal[mirror] = _fftReal[k];
                    _fftImag[mirror] = -_fftImag[k];
                }
            }

            Radix2Fft(_fftReal, _fftImag, inverse: true);

            // Smooth RMS noise gate envelope for whisper-quiet pauses
            float frameRms = MathF.Sqrt(speechEnergy / (FftSize * 88f));
            bool voicePresent = frameRms > gateThresh || speechEnergy > (noiseEnergy * 2.4f);
            float targetGate = voicePresent ? 1.0f : spectralFloor;
            float gateAlpha = targetGate > _gateEnvelope ? 0.55f : 0.12f; // Fast attack, smooth release
            _gateEnvelope += gateAlpha * (targetGate - _gateEnvelope);

            // Overlap-add synthesis
            for (int i = 0; i < HopSize; i++)
            {
                float s = (_fftReal[i] * _window[i]) + _overlap[i];
                _outFifo[i] = Math.Clamp(s * _gateEnvelope, -1.0f, 1.0f);
                _overlap[i] = _fftReal[i + HopSize] * _window[i + HopSize];
            }
        }

        private static void Radix2Fft(float[] real, float[] imag, bool inverse)
        {
            int n = real.Length;
            int j = 0;
            for (int i = 1; i < n; i++)
            {
                int bit = n >> 1;
                while ((j & bit) != 0)
                {
                    j ^= bit;
                    bit >>= 1;
                }

                j ^= bit;
                if (i < j)
                {
                    (real[i], real[j]) = (real[j], real[i]);
                    (imag[i], imag[j]) = (imag[j], imag[i]);
                }
            }

            float dir = inverse ? 1.0f : -1.0f;
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = dir * 2.0 * Math.PI / len;
                float wLenR = (float)Math.Cos(ang);
                float wLenI = (float)Math.Sin(ang);
                int half = len >> 1;

                for (int i = 0; i < n; i += len)
                {
                    float wR = 1.0f;
                    float wI = 0.0f;
                    for (int k = 0; k < half; k++)
                    {
                        int u = i + k;
                        int v = u + half;
                        float vR = (real[v] * wR) - (imag[v] * wI);
                        float vI = (real[v] * wI) + (imag[v] * wR);

                        real[v] = real[u] - vR;
                        imag[v] = imag[u] - vI;
                        real[u] += vR;
                        imag[u] += vI;

                        float nextR = (wR * wLenR) - (wI * wLenI);
                        wI = (wR * wLenI) + (wI * wLenR);
                        wR = nextR;
                    }
                }
            }

            if (inverse)
            {
                float invN = 1.0f / n;
                for (int i = 0; i < n; i++)
                {
                    real[i] *= invN;
                    imag[i] *= invN;
                }
            }
        }
    }
}
