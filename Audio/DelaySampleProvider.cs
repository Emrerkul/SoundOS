using NAudio.Wave;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Applies configurable per-stream latency compensation (0 ms to <see cref="MaxDelayMs"/>)
/// using a channel-aligned circular ring buffer with click-free linear crossfading
/// whenever <see cref="DelayMs"/> is adjusted live.
/// </summary>
public sealed class DelaySampleProvider : ISampleProvider
{
    private const int CrossfadeMs = 8;

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly float[] _ringBuffer;
    private readonly int _bufferLength;
    private readonly int _crossfadeFrames;
    private int _writePos;
    private int _delayMs;
    private int _targetDelaySamples;
    private int _activeDelaySamples;
    private int _previousDelaySamples;
    private int _crossfadeFramesRemaining;
    private bool _initialized;

    public DelaySampleProvider(ISampleProvider source, int maxDelayMs = 1000)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        if (maxDelayMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelayMs), "Maximum delay must be non-negative.");
        }

        MaxDelayMs = maxDelayMs;
        WaveFormat = source.WaveFormat;
        _channels = Math.Max(1, WaveFormat.Channels);
        _sampleRate = Math.Max(1, WaveFormat.SampleRate);

        int maxDelayFrames = (int)Math.Ceiling(_sampleRate * (maxDelayMs / 1000.0)) + 2;
        _bufferLength = Math.Max(_channels * 2, maxDelayFrames * _channels);
        _ringBuffer = new float[_bufferLength];
        _crossfadeFrames = Math.Max(16, (int)Math.Ceiling(_sampleRate * (CrossfadeMs / 1000.0)));
    }

    public WaveFormat WaveFormat { get; }

    public int MaxDelayMs { get; }

    public int DelayMs
    {
        get => Volatile.Read(ref _delayMs);
        set
        {
            int clamped = Math.Clamp(value, 0, MaxDelayMs);
            int frames = (int)Math.Round(_sampleRate * (clamped / 1000.0));
            int maxFrames = (_bufferLength / _channels) - 1;
            int clampedFrames = Math.Clamp(frames, 0, Math.Max(0, maxFrames));

            Volatile.Write(ref _delayMs, clamped);
            Volatile.Write(ref _targetDelaySamples, clampedFrames * _channels);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead <= 0)
        {
            return samplesRead;
        }

        int targetDelay = Volatile.Read(ref _targetDelaySamples);
        if (!_initialized)
        {
            _initialized = true;
            _activeDelaySamples = targetDelay;
            _previousDelaySamples = targetDelay;
            _crossfadeFramesRemaining = 0;
        }
        else if (targetDelay != _activeDelaySamples)
        {
            _previousDelaySamples = _activeDelaySamples;
            _activeDelaySamples = targetDelay;
            _crossfadeFramesRemaining = _crossfadeFrames;
        }

        int bufferLength = _bufferLength;
        int writePos = _writePos;
        float[] ring = _ringBuffer;
        int activeDelay = _activeDelaySamples;

        if (_crossfadeFramesRemaining <= 0)
        {
            // Fast path: steady delay, zero branching per channel.
            if (activeDelay == 0)
            {
                // Still populate ring buffer so future delay increases have valid audio history.
                for (int i = 0; i < samplesRead; i++)
                {
                    ring[writePos] = buffer[offset + i];
                    writePos++;
                    if (writePos >= bufferLength)
                    {
                        writePos = 0;
                    }
                }
            }
            else
            {
                for (int i = 0; i < samplesRead; i++)
                {
                    ring[writePos] = buffer[offset + i];

                    int readPos = writePos - activeDelay;
                    if (readPos < 0)
                    {
                        readPos += bufferLength;
                    }

                    buffer[offset + i] = ring[readPos];

                    writePos++;
                    if (writePos >= bufferLength)
                    {
                        writePos = 0;
                    }
                }
            }

            _writePos = writePos;
            return samplesRead;
        }

        // Smooth crossfade path when DelayMs was adjusted live (eliminates audible clicks/pops).
        int prevDelay = _previousDelaySamples;
        int channels = _channels;
        int totalXfade = _crossfadeFrames;
        int frames = samplesRead / channels;
        int idx = offset;

        for (int f = 0; f < frames; f++)
        {
            bool blending = _crossfadeFramesRemaining > 0;
            float newWeight = 1.0f;
            float oldWeight = 0.0f;
            if (blending)
            {
                int done = totalXfade - _crossfadeFramesRemaining;
                newWeight = (done + 1) / (float)totalXfade;
                oldWeight = 1.0f - newWeight;
                _crossfadeFramesRemaining--;
            }

            for (int ch = 0; ch < channels; ch++)
            {
                ring[writePos] = buffer[idx];

                int newRead = writePos - activeDelay;
                if (newRead < 0)
                {
                    newRead += bufferLength;
                }

                float sample = ring[newRead];
                if (blending)
                {
                    int oldRead = writePos - prevDelay;
                    if (oldRead < 0)
                    {
                        oldRead += bufferLength;
                    }

                    sample = (sample * newWeight) + (ring[oldRead] * oldWeight);
                }

                buffer[idx] = sample;
                idx++;
                writePos++;
                if (writePos >= bufferLength)
                {
                    writePos = 0;
                }
            }
        }

        _writePos = writePos;
        return samplesRead;
    }
}
