using NAudio.Wave;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Thread-safe per-output processing stage for IEEE float sample streams:
/// - Volume boost up to 200% (0.0f .. 2.0f) with smooth soft-knee limiter to prevent harsh clipping
/// - Stereo Pan / Ear Separation (-1.0f Left only .. 0.0f Center .. +1.0f Right only)
/// - Optional Mono mixdown (ideal for sharing a single pair of earbuds)
/// - Lock-free real-time Peak / VU level metering with zero heap allocations
/// </summary>
public sealed class GainSampleProvider : ISampleProvider
{
    private const float SoftKneeThreshold = 0.88f;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float _volume = 1.0f;
    private float _pan;
    private int _isMuted;
    private int _isMono;
    private float _peakLevel;

    public GainSampleProvider(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = source.WaveFormat;
        _channels = Math.Max(1, WaveFormat.Channels);
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>
    /// Linear gain multiplier: 0.0f (0%) to 2.0f (200% boost).
    /// </summary>
    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, Math.Clamp(value, 0.0f, 2.0f));
    }

    /// <summary>
    /// Stereo balance / ear separation: -1.0f (Left only), 0.0f (Center), +1.0f (Right only).
    /// </summary>
    public float Pan
    {
        get => Volatile.Read(ref _pan);
        set => Volatile.Write(ref _pan, Math.Clamp(value, -1.0f, 1.0f));
    }

    public bool IsMuted
    {
        get => Volatile.Read(ref _isMuted) != 0;
        set => Volatile.Write(ref _isMuted, value ? 1 : 0);
    }

    public bool IsMono
    {
        get => Volatile.Read(ref _isMono) != 0;
        set => Volatile.Write(ref _isMono, value ? 1 : 0);
    }

    /// <summary>
    /// Smoothed real-time peak amplitude in [0.0f, 1.0f] for lightweight UI VU metering.
    /// </summary>
    public float PeakLevel => Volatile.Read(ref _peakLevel);

    public int Read(float[] buffer, int offset, int count)
    {
        int samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead <= 0)
        {
            DecayPeak();
            return samplesRead;
        }

        if (IsMuted)
        {
            Array.Clear(buffer, offset, samplesRead);
            Volatile.Write(ref _peakLevel, 0.0f);
            return samplesRead;
        }

        float gain = Volume;
        if (gain <= 0.0001f)
        {
            Array.Clear(buffer, offset, samplesRead);
            Volatile.Write(ref _peakLevel, 0.0f);
            return samplesRead;
        }

        float pan = Pan;
        bool isMono = IsMono;
        bool hasPan = _channels >= 2 && Math.Abs(pan) > 0.005f;
        bool applyLimiter = gain > 1.001f;

        // Constant-headroom balance: Pan = -1 -> L=1, R=0; Pan = 0 -> L=1, R=1; Pan = +1 -> L=0, R=1.
        float leftGain = gain * (pan > 0f ? 1.0f - pan : 1.0f);
        float rightGain = gain * (pan < 0f ? 1.0f + pan : 1.0f);

        float blockPeak = 0.0f;

        if (_channels == 2 && (isMono || hasPan || applyLimiter || Math.Abs(gain - 1.0f) > 0.0005f))
        {
            int end = offset + (samplesRead & ~1);
            for (int i = offset; i < end; i += 2)
            {
                float l = buffer[i];
                float r = buffer[i + 1];

                if (isMono)
                {
                    float m = (l + r) * 0.5f;
                    l = m;
                    r = m;
                }

                l *= leftGain;
                r *= rightGain;

                if (applyLimiter)
                {
                    l = SoftLimit(l);
                    r = SoftLimit(r);
                }

                buffer[i] = l;
                buffer[i + 1] = r;

                float al = MathF.Abs(l);
                float ar = MathF.Abs(r);
                if (al > blockPeak) blockPeak = al;
                if (ar > blockPeak) blockPeak = ar;
            }
        }
        else if (_channels > 2 && isMono)
        {
            int frames = samplesRead / _channels;
            float invCh = 1.0f / _channels;
            int idx = offset;
            for (int f = 0; f < frames; f++)
            {
                float sum = 0.0f;
                for (int ch = 0; ch < _channels; ch++)
                {
                    sum += buffer[idx + ch];
                }

                float m = sum * invCh * gain;
                if (applyLimiter)
                {
                    m = SoftLimit(m);
                }

                float am = MathF.Abs(m);
                if (am > blockPeak) blockPeak = am;

                for (int ch = 0; ch < _channels; ch++)
                {
                    buffer[idx + ch] = m;
                }

                idx += _channels;
            }
        }
        else
        {
            bool scaleGain = Math.Abs(gain - 1.0f) > 0.0005f;
            int end = offset + samplesRead;
            for (int i = offset; i < end; i++)
            {
                float s = scaleGain ? buffer[i] * gain : buffer[i];
                if (applyLimiter)
                {
                    s = SoftLimit(s);
                }

                buffer[i] = s;
                float a = MathF.Abs(s);
                if (a > blockPeak) blockPeak = a;
            }
        }

        UpdatePeak(Math.Clamp(blockPeak, 0.0f, 1.0f));
        return samplesRead;
    }

    private void UpdatePeak(float blockPeak)
    {
        float prev = Volatile.Read(ref _peakLevel);
        // Fast attack, smooth ballistics decay for clean VU meter motion.
        float next = blockPeak >= prev ? blockPeak : (prev * 0.82f) + (blockPeak * 0.18f);
        if (next < 0.001f)
        {
            next = 0.0f;
        }

        Volatile.Write(ref _peakLevel, next);
    }

    private void DecayPeak()
    {
        float prev = Volatile.Read(ref _peakLevel);
        float next = prev * 0.75f;
        Volatile.Write(ref _peakLevel, next < 0.001f ? 0.0f : next);
    }

    /// <summary>
    /// Smooth soft-knee limiter: unity below 0.88, asymptotic ceiling at 0.995 via rational tanh approximation.
    /// Zero allocations, branch-friendly, eliminates digital harsh clipping during >100% Volume Boost.
    /// </summary>
    private static float SoftLimit(float x)
    {
        float ax = MathF.Abs(x);
        if (ax <= SoftKneeThreshold)
        {
            return x;
        }

        float excess = ax - SoftKneeThreshold;
        const float headroom = 0.995f - SoftKneeThreshold;
        float compressed = SoftKneeThreshold + (headroom * (excess / (excess + headroom)));
        return x >= 0.0f ? compressed : -compressed;
    }
}
