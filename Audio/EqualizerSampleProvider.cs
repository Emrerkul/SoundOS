using NAudio.Wave;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Zero-allocation 10-band Peaking Biquad Equalizer (31 Hz to 16 kHz, ±12 dB per band).
/// Automatically bypasses all DSP math (0% CPU cost) when disabled or when all bands are flat (0 dB).
/// </summary>
public sealed class EqualizerSampleProvider : ISampleProvider
{
    public const int BandCount = 10;
    public const float MinGainDb = -12.0f;
    public const float MaxGainDb = 12.0f;
    private const double BandQ = 1.41;

    public static readonly double[] CenterFrequencies =
    {
        31.0, 62.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0
    };

    public static readonly string[] BandLabels =
    {
        "31", "62", "125", "250", "500", "1K", "2K", "4K", "8K", "16K"
    };

    private readonly object _coeffLock = new();
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;

    // Biquad coefficients per band (Direct Form II Transposed)
    private readonly float[] _b0 = new float[BandCount];
    private readonly float[] _b1 = new float[BandCount];
    private readonly float[] _b2 = new float[BandCount];
    private readonly float[] _a1 = new float[BandCount];
    private readonly float[] _a2 = new float[BandCount];
    private readonly bool[] _bandActive = new bool[BandCount];
    private readonly float[] _gainsDb = new float[BandCount];

    // Filter state per [band * channels + ch]
    private readonly float[] _z1;
    private readonly float[] _z2;

    private volatile bool _isEnabled;
    private volatile bool _hasAnyActiveBand;

    public EqualizerSampleProvider(ISampleProvider source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = source.WaveFormat;
        _channels = Math.Max(1, WaveFormat.Channels);
        _sampleRate = Math.Max(8000, WaveFormat.SampleRate);
        _z1 = new float[BandCount * _channels];
        _z2 = new float[BandCount * _channels];

        for (int b = 0; b < BandCount; b++)
        {
            _b0[b] = 1.0f;
        }
    }

    public WaveFormat WaveFormat { get; }

    internal bool IsProcessing => _isEnabled && _hasAnyActiveBand;

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public void SetBandGain(int bandIndex, float gainDb)
    {
        if ((uint)bandIndex >= BandCount)
        {
            return;
        }

        float clamped = Math.Clamp(gainDb, MinGainDb, MaxGainDb);
        lock (_coeffLock)
        {
            if (Math.Abs(_gainsDb[bandIndex] - clamped) < 0.01f)
            {
                return;
            }

            _gainsDb[bandIndex] = clamped;
            RecomputeBandLocked(bandIndex, clamped);
            RefreshActiveFlagLocked();
        }
    }

    public void SetAllBands(bool enabled, float[]? gainsDb)
    {
        lock (_coeffLock)
        {
            _isEnabled = enabled;
            for (int b = 0; b < BandCount; b++)
            {
                float g = gainsDb is not null && b < gainsDb.Length
                    ? Math.Clamp(gainsDb[b], MinGainDb, MaxGainDb)
                    : 0.0f;
                if (Math.Abs(_gainsDb[b] - g) >= 0.01f)
                {
                    _gainsDb[b] = g;
                    RecomputeBandLocked(b, g);
                }
            }

            RefreshActiveFlagLocked();
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead <= 0 || !_isEnabled || !_hasAnyActiveBand)
        {
            return samplesRead;
        }

        int channels = _channels;
        int frames = samplesRead / channels;
        if (frames <= 0)
        {
            return samplesRead;
        }

        lock (_coeffLock)
        {
            for (int b = 0; b < BandCount; b++)
            {
                if (!_bandActive[b])
                {
                    continue;
                }

                float b0 = _b0[b];
                float b1 = _b1[b];
                float b2 = _b2[b];
                float a1 = _a1[b];
                float a2 = _a2[b];
                int stateBase = b * channels;

                for (int ch = 0; ch < channels; ch++)
                {
                    float z1 = _z1[stateBase + ch];
                    float z2 = _z2[stateBase + ch];
                    int idx = offset + ch;

                    for (int f = 0; f < frames; f++)
                    {
                        float x = buffer[idx];
                        float y = (b0 * x) + z1;
                        z1 = (b1 * x) - (a1 * y) + z2;
                        z2 = (b2 * x) - (a2 * y);
                        buffer[idx] = y;
                        idx += channels;
                    }

                    // Prevent denormal float slowdowns on quiet tails.
                    _z1[stateBase + ch] = MathF.Abs(z1) < 1e-20f ? 0.0f : z1;
                    _z2[stateBase + ch] = MathF.Abs(z2) < 1e-20f ? 0.0f : z2;
                }
            }
        }

        return samplesRead;
    }

    private void RecomputeBandLocked(int b, float gainDb)
    {
        double freq = CenterFrequencies[b];
        // Skip bands near or above Nyquist (e.g., 16 kHz on a 16 kHz HFP Bluetooth headset).
        if (Math.Abs(gainDb) < 0.05f || freq >= _sampleRate * 0.46)
        {
            _b0[b] = 1.0f;
            _b1[b] = 0.0f;
            _b2[b] = 0.0f;
            _a1[b] = 0.0f;
            _a2[b] = 0.0f;
            _bandActive[b] = false;
            return;
        }

        // RBJ Audio EQ Cookbook Peaking EQ
        double a = Math.Pow(10.0, gainDb / 40.0);
        double omega = 2.0 * Math.PI * freq / _sampleRate;
        double sinW = Math.Sin(omega);
        double cosW = Math.Cos(omega);
        double alpha = sinW / (2.0 * BandQ);

        double a0 = 1.0 + (alpha / a);
        double invA0 = 1.0 / a0;

        _b0[b] = (float)((1.0 + (alpha * a)) * invA0);
        _b1[b] = (float)((-2.0 * cosW) * invA0);
        _b2[b] = (float)((1.0 - (alpha * a)) * invA0);
        _a1[b] = (float)((-2.0 * cosW) * invA0);
        _a2[b] = (float)((1.0 - (alpha / a)) * invA0);
        _bandActive[b] = true;
    }

    private void RefreshActiveFlagLocked()
    {
        bool any = false;
        for (int b = 0; b < BandCount; b++)
        {
            if (_bandActive[b])
            {
                any = true;
                break;
            }
        }

        _hasAnyActiveBand = any;
    }

    public static float[] GetPresetBands(string presetName)
    {
        return presetName switch
        {
            "BassBoost" => new float[] { 6, 5, 3.5f, 1.5f, 0, 0, 0, 0, 0, 0 },
            "Vocal" => new float[] { -2, -1, 0, 1.5f, 3.5f, 4, 3, 1.5f, 0, -1 },
            "Cinema" => new float[] { 4, 3, 1.5f, 0, -1, 1.5f, 2.5f, 3, 2, 1.5f },
            "Treble" => new float[] { 0, 0, 0, 0, 0, 1, 2.5f, 4, 5, 5.5f },
            "LateNight" => new float[] { -4, -3, -1, 1, 2.5f, 3, 2, 0.5f, -1, -2 },
            _ => new float[BandCount]
        };
    }
}
