using System.Runtime.InteropServices;
using NAudio.Wave;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Adaptive jitter buffer and clock-drift compensator for routing captured audio between
/// independent hardware clocks (e.g., USB DAC / Realtek -> Bluetooth A2DP).
///
/// Key capabilities:
/// - Pre-buffers incoming audio to a safe cushion before playback begins so initial jitter never underruns.
/// - Continuously tracks smoothed buffer fill (EWMA) and applies an inaudible micro-resampling rate
///   adjustment (±0.5% max, outside a deadband) via fractional linear interpolation to cancel hardware clock drift.
/// - Applies short click-free fade-out / fade-in ramps if an extreme stall ever causes an underrun,
///   and smooth crossfade trimming if an extreme burst exceeds the upper latency bound.
/// </summary>
public sealed class AdaptiveJitterBufferProvider : ISampleProvider
{
    private static readonly Guid MediaSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private const double MinRate = 0.995;
    private const double MaxRate = 1.005;
    private const double RateProportionalGain = 0.00008; // per millisecond of smoothed fill error
    private const double FillEwmaAlpha = 0.04;           // smooths ~25 read cycles (~250ms) so jitter does not wobble pitch
    private const int RampMs = 3;                        // 3 ms click-free fade/crossfade ramp

    private readonly object _lock = new();
    private readonly WaveFormat _inputFormat;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly int _capacityFrames;
    private readonly int _targetFillFrames;
    private readonly int _preBufferFrames;
    private readonly int _deadbandFrames;
    private readonly int _maxFillFrames;
    private readonly int _rampFrames;

    // Channel-interleaved ring buffer of IEEE 32-bit float samples.
    private readonly float[] _ring;
    private readonly float[] _lastOutputFrame;
    private readonly float[] _crossfadeTail;

    private int _writeFrame;
    private int _readFrame;
    private int _availableFrames;
    private double _fracOffset; // fractional offset within current read frame [0, 1)

    private bool _priming = true;
    private int _fadeInRemainingFrames;
    private int _fadeOutRemainingFrames;
    private int _crossfadeRemainingFrames;
    private int _crossfadeTotalFrames;
    private int _crossfadeIndex;

    private double _smoothedFillFrames;
    private double _currentRate = 1.0;
    private long _underrunCount;
    private long _overflowTrimCount;

    public AdaptiveJitterBufferProvider(
        WaveFormat captureFormat,
        int targetFillMs,
        int preBufferMs,
        int maxFillMs,
        int capacityMs,
        int deadbandMs)
    {
        _inputFormat = captureFormat ?? throw new ArgumentNullException(nameof(captureFormat));
        _sampleRate = Math.Max(8000, captureFormat.SampleRate);
        _channels = Math.Max(1, captureFormat.Channels);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_sampleRate, _channels);

        int safeTargetMs = Math.Clamp(targetFillMs, 15, 250);
        int safePreBufferMs = Math.Clamp(preBufferMs, 10, safeTargetMs);
        int safeMaxFillMs = Math.Clamp(maxFillMs, safeTargetMs + 40, 500);
        int safeCapacityMs = Math.Max(safeMaxFillMs + 100, capacityMs);
        int safeDeadbandMs = Math.Clamp(deadbandMs, 4, 40);

        _targetFillFrames = MsToFrames(safeTargetMs);
        _preBufferFrames = MsToFrames(safePreBufferMs);
        _maxFillFrames = MsToFrames(safeMaxFillMs);
        _capacityFrames = MsToFrames(safeCapacityMs);
        _deadbandFrames = MsToFrames(safeDeadbandMs);
        _rampFrames = Math.Max(8, MsToFrames(RampMs));

        _ring = new float[_capacityFrames * _channels];
        _lastOutputFrame = new float[_channels];
        _crossfadeTail = new float[_rampFrames * _channels];
        _smoothedFillFrames = _targetFillFrames;
    }

    public WaveFormat WaveFormat { get; }

    public double BufferedMs
    {
        get
        {
            lock (_lock)
            {
                return (_availableFrames - _fracOffset) * 1000.0 / _sampleRate;
            }
        }
    }

    public double CurrentRate
    {
        get
        {
            lock (_lock)
            {
                return _currentRate;
            }
        }
    }

    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    public long OverflowTrimCount => Interlocked.Read(ref _overflowTrimCount);

    public void AddBytes(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return;
        }

        if (IsIeeeFloat32(_inputFormat))
        {
            int sampleCount = (count / 4 / _channels) * _channels;
            if (sampleCount <= 0)
            {
                return;
            }

            ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, sampleCount * 4));
            AddSamples(floats);
            return;
        }

        if (_inputFormat.BitsPerSample == 16)
        {
            int sampleCount = (count / 2 / _channels) * _channels;
            if (sampleCount <= 0)
            {
                return;
            }

            ReadOnlySpan<short> pcm16 = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(offset, sampleCount * 2));
            AddPcm16(pcm16);
            return;
        }

        if (_inputFormat.BitsPerSample == 24)
        {
            int bytesPerFrame = 3 * _channels;
            int frames = count / bytesPerFrame;
            if (frames <= 0)
            {
                return;
            }

            AddPcm24(buffer.AsSpan(offset, frames * bytesPerFrame), frames);
            return;
        }

        if (_inputFormat.BitsPerSample == 32)
        {
            int sampleCount = (count / 4 / _channels) * _channels;
            if (sampleCount <= 0)
            {
                return;
            }

            ReadOnlySpan<int> pcm32 = MemoryMarshal.Cast<byte, int>(buffer.AsSpan(offset, sampleCount * 4));
            AddPcm32(pcm32);
        }
    }

    public void AddSamples(ReadOnlySpan<float> samples)
    {
        int framesToWrite = samples.Length / _channels;
        if (framesToWrite <= 0)
        {
            return;
        }

        lock (_lock)
        {
            // If incoming chunk alone exceeds ring capacity, keep only the newest portion.
            if (framesToWrite >= _capacityFrames - 2)
            {
                int skipFrames = framesToWrite - (_capacityFrames - 2);
                samples = samples.Slice(skipFrames * _channels);
                framesToWrite = samples.Length / _channels;
                ResetToEmptyLocked();
            }

            int freeFrames = (_capacityFrames - 1) - _availableFrames;
            if (framesToWrite > freeFrames)
            {
                // Advance read cursor forward cleanly to keep the newest audio and avoid hard wrap corruption.
                int dropFrames = framesToWrite - freeFrames;
                AdvanceReadLocked(dropFrames);
                Interlocked.Increment(ref _overflowTrimCount);
            }

            WriteFramesLocked(samples, framesToWrite);

            // If extreme burst pushed latency past upper bound while playing, smoothly crossfade-trim back to target.
            if (!_priming && _availableFrames > _maxFillFrames)
            {
                TrimToTargetWithCrossfadeLocked();
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            ResetToEmptyLocked();
            _priming = true;
            _fadeInRemainingFrames = 0;
            _fadeOutRemainingFrames = 0;
            _crossfadeRemainingFrames = 0;
            Array.Clear(_lastOutputFrame);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int framesRequested = count / _channels;
        if (framesRequested <= 0)
        {
            return 0;
        }

        int totalSamples = framesRequested * _channels;

        lock (_lock)
        {
            if (_priming)
            {
                if (_availableFrames < _preBufferFrames)
                {
                    // Output silence (or finish any residual fade-out tail) while priming.
                    WritePrimingSilenceLocked(buffer, offset, framesRequested);
                    return totalSamples;
                }

                _priming = false;
                _fadeInRemainingFrames = _rampFrames;
                _fadeOutRemainingFrames = 0;
                _smoothedFillFrames = _availableFrames;
                _currentRate = 1.0;
            }

            // Update smoothed fill level and compute inaudible clock-drift rate correction.
            double currentFill = _availableFrames - _fracOffset;
            _smoothedFillFrames += FillEwmaAlpha * (currentFill - _smoothedFillFrames);
            _currentRate = ComputeAdaptiveRate(_smoothedFillFrames);

            double rate = _currentRate;
            int outIndex = offset;
            int framesProduced = 0;

            while (framesProduced < framesRequested)
            {
                // Need at least 2 frames available for linear interpolation between frame[0] and frame[1].
                if (_availableFrames < 2)
                {
                    Interlocked.Increment(ref _underrunCount);
                    _priming = true;
                    _fadeOutRemainingFrames = _rampFrames;
                    _fracOffset = 0.0;

                    int remainingFrames = framesRequested - framesProduced;
                    WritePrimingSilenceLocked(buffer, outIndex, remainingFrames);
                    break;
                }

                int frame0 = _readFrame;
                int frame1 = frame0 + 1;
                if (frame1 >= _capacityFrames)
                {
                    frame1 = 0;
                }

                int base0 = frame0 * _channels;
                int base1 = frame1 * _channels;
                float frac = (float)_fracOffset;
                float invFrac = 1.0f - frac;

                float fadeInGain = 1.0f;
                if (_fadeInRemainingFrames > 0)
                {
                    int done = _rampFrames - _fadeInRemainingFrames;
                    fadeInGain = (done + 1) / (float)_rampFrames;
                    _fadeInRemainingFrames--;
                }

                bool doCrossfade = _crossfadeRemainingFrames > 0;
                float cfNewWeight = 1.0f;
                float cfOldWeight = 0.0f;
                int cfBase = 0;
                if (doCrossfade)
                {
                    cfNewWeight = (_crossfadeIndex + 1) / (float)_crossfadeTotalFrames;
                    cfOldWeight = 1.0f - cfNewWeight;
                    cfBase = _crossfadeIndex * _channels;
                    _crossfadeIndex++;
                    _crossfadeRemainingFrames--;
                }

                for (int ch = 0; ch < _channels; ch++)
                {
                    float sample = (_ring[base0 + ch] * invFrac) + (_ring[base1 + ch] * frac);
                    if (doCrossfade)
                    {
                        sample = (sample * cfNewWeight) + (_crossfadeTail[cfBase + ch] * cfOldWeight);
                    }

                    sample *= fadeInGain;
                    buffer[outIndex + ch] = sample;
                    _lastOutputFrame[ch] = sample;
                }

                outIndex += _channels;
                framesProduced++;

                _fracOffset += rate;
                int wholeAdvance = (int)_fracOffset;
                if (wholeAdvance > 0)
                {
                    _fracOffset -= wholeAdvance;
                    AdvanceReadLocked(wholeAdvance);
                }
            }

            return totalSamples;
        }
    }

    private double ComputeAdaptiveRate(double smoothedFillFrames)
    {
        double errorFrames = smoothedFillFrames - _targetFillFrames;
        if (Math.Abs(errorFrames) <= _deadbandFrames)
        {
            return 1.0;
        }

        double excessFrames = errorFrames > 0
            ? errorFrames - _deadbandFrames
            : errorFrames + _deadbandFrames;
        double excessMs = excessFrames * 1000.0 / _sampleRate;
        double rate = 1.0 + (excessMs * RateProportionalGain);
        return Math.Clamp(rate, MinRate, MaxRate);
    }

    private void WritePrimingSilenceLocked(float[] buffer, int offset, int frames)
    {
        int outIndex = offset;
        for (int f = 0; f < frames; f++)
        {
            if (_fadeOutRemainingFrames > 0)
            {
                float gain = (_fadeOutRemainingFrames - 1) / (float)_rampFrames;
                _fadeOutRemainingFrames--;
                for (int ch = 0; ch < _channels; ch++)
                {
                    float s = _lastOutputFrame[ch] * gain;
                    buffer[outIndex + ch] = s;
                }
            }
            else
            {
                for (int ch = 0; ch < _channels; ch++)
                {
                    buffer[outIndex + ch] = 0.0f;
                    _lastOutputFrame[ch] = 0.0f;
                }
            }

            outIndex += _channels;
        }
    }

    private void TrimToTargetWithCrossfadeLocked()
    {
        int framesToSkip = _availableFrames - _targetFillFrames;
        if (framesToSkip <= _rampFrames)
        {
            return;
        }

        // Capture a short tail from the old playback position to crossfade smoothly into the new position.
        int tailFrames = Math.Min(_rampFrames, _availableFrames);
        for (int f = 0; f < tailFrames; f++)
        {
            int srcFrame = (_readFrame + f) % _capacityFrames;
            int srcBase = srcFrame * _channels;
            int dstBase = f * _channels;
            for (int ch = 0; ch < _channels; ch++)
            {
                _crossfadeTail[dstBase + ch] = _ring[srcBase + ch];
            }
        }

        AdvanceReadLocked(framesToSkip);
        _fracOffset = 0.0;
        _crossfadeTotalFrames = Math.Max(1, tailFrames);
        _crossfadeRemainingFrames = tailFrames;
        _crossfadeIndex = 0;
        _smoothedFillFrames = _availableFrames;
        Interlocked.Increment(ref _overflowTrimCount);
    }

    private void WriteFramesLocked(ReadOnlySpan<float> samples, int framesToWrite)
    {
        int firstPartFrames = Math.Min(framesToWrite, _capacityFrames - _writeFrame);
        int firstPartSamples = firstPartFrames * _channels;
        samples.Slice(0, firstPartSamples).CopyTo(_ring.AsSpan(_writeFrame * _channels, firstPartSamples));

        int remainingFrames = framesToWrite - firstPartFrames;
        if (remainingFrames > 0)
        {
            int remainingSamples = remainingFrames * _channels;
            samples.Slice(firstPartSamples, remainingSamples).CopyTo(_ring.AsSpan(0, remainingSamples));
        }

        _writeFrame += framesToWrite;
        if (_writeFrame >= _capacityFrames)
        {
            _writeFrame -= _capacityFrames;
        }

        _availableFrames += framesToWrite;
    }

    private void AdvanceReadLocked(int frames)
    {
        int actual = Math.Min(frames, _availableFrames);
        _readFrame += actual;
        if (_readFrame >= _capacityFrames)
        {
            _readFrame %= _capacityFrames;
        }

        _availableFrames -= actual;
    }

    private void ResetToEmptyLocked()
    {
        _writeFrame = 0;
        _readFrame = 0;
        _availableFrames = 0;
        _fracOffset = 0.0;
    }

    private void AddPcm16(ReadOnlySpan<short> pcm16)
    {
        const float scale = 1.0f / 32768.0f;
        float[] temp = new float[pcm16.Length];
        for (int i = 0; i < pcm16.Length; i++)
        {
            temp[i] = pcm16[i] * scale;
        }

        AddSamples(temp);
    }

    private void AddPcm24(ReadOnlySpan<byte> bytes, int frames)
    {
        const float scale = 1.0f / 8388608.0f;
        int sampleCount = frames * _channels;
        float[] temp = new float[sampleCount];
        int bi = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            int sample = bytes[bi] | (bytes[bi + 1] << 8) | ((sbyte)bytes[bi + 2] << 16);
            temp[i] = sample * scale;
            bi += 3;
        }

        AddSamples(temp);
    }

    private void AddPcm32(ReadOnlySpan<int> pcm32)
    {
        const float scale = 1.0f / 2147483648.0f;
        float[] temp = new float[pcm32.Length];
        for (int i = 0; i < pcm32.Length; i++)
        {
            temp[i] = pcm32[i] * scale;
        }

        AddSamples(temp);
    }

    private int MsToFrames(int ms) => Math.Max(1, (int)Math.Ceiling(_sampleRate * (ms / 1000.0)));

    private static bool IsIeeeFloat32(WaveFormat format)
    {
        if (format.BitsPerSample != 32)
        {
            return false;
        }

        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            return true;
        }

        if (format is WaveFormatExtensible extensible)
        {
            return extensible.SubFormat == MediaSubtypeIeeeFloat;
        }

        // WASAPI shared-mode extensible 32-bit mix format defaults to IEEE float.
        return format.Encoding == WaveFormatEncoding.Extensible;
    }
}
