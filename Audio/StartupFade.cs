using NAudio.Wave;

namespace MultiAudioRouter.Audio;

// Only new pipelines fade in. Delay/jitter prefill can be silent for several blocks.
internal sealed class StartupFade(ISampleProvider source) : ISampleProvider
{
    private readonly int _frames = Math.Max(1, source.WaveFormat.SampleRate / 4);
    private int _position;
    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int read = source.Read(buffer, offset, count);
        if (_position >= _frames) return read;
        int channels = WaveFormat.Channels;
        int end = offset + read;
        for (int i = offset; i < end && _position < _frames; i += channels)
        {
            int limit = Math.Min(i + channels, end);
            if (_position == 0)
            {
                int c = i;
                while (c < limit && Math.Abs(buffer[c]) < 0.00001f) c++;
                if (c == limit) continue;
            }
            float t = (float)_position++ / _frames;
            float level = t * t * (3 - 2 * t);
            for (int c = i; c < limit; c++) buffer[c] *= level;
        }
        return read;
    }
}
