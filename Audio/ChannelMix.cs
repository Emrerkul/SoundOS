using NAudio.Wave;

namespace MultiAudioRouter.Audio;

// Standard Windows 3.0, quad, 5.0, 5.1, 6.1 and 7.1 speaker order.
// Keep headroom for correlated channels and leave LFE to bass management.
internal sealed class ChannelMix(ISampleProvider source, int channels) : ISampleProvider
{
    private float[] _input = Array.Empty<float>();
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, channels);

    internal static (float Left, float Right) Stereo(ReadOnlySpan<float> frame)
    {
        if (frame.Length == 1) return (frame[0], frame[0]);
        float l = frame[0], r = frame[1], weight = 1;
        const float k = 0.70710678f;
        if (frame.Length >= 3 && frame.Length != 4)
        {
            l += k * frame[2];
            r += k * frame[2];
            weight += k;
        }
        if (frame.Length == 7)
        {
            l += 0.5f * frame[4];
            r += 0.5f * frame[4];
            weight += 0.5f;
        }
        int first = frame.Length switch { 4 => 2, 5 => 3, 7 => 5, _ => 4 };
        for (int i = first; i + 1 < frame.Length; i += 2)
        {
            l += k * frame[i];
            r += k * frame[i+1];
            weight += k;
        }
        return (l / weight, r / weight);
    }

    // Speaker labels follow Windows default layouts. Fold missing speakers into their nearest pair.
    private static string Layout(int n) => n switch
    {
        3 => "LRC", 4 => "LRab", 5 => "LRCab", 6 => "LRCBab", 7 => "LRCBxst", _ => "LRCBabst"
    };

    private static void MapSurround(ReadOnlySpan<float> input, Span<float> output)
    {
        output.Clear();
        string from = Layout(input.Length), to = Layout(output.Length);
        for (int ch = 0; ch < input.Length; ch++)
        {
            char speaker = from[ch];
            int dest = to.IndexOf(speaker);
            if (dest >= 0) { output[dest] += input[ch]; continue; }
            if (speaker == 'B') continue;
            if (speaker is 'C' or 'x')
            {
                int start = speaker == 'x' && to.Contains('a') ? to.IndexOf('a') : 0;
                output[start] += input[ch] * 0.7071f;
                output[start+1] += input[ch] * 0.7071f;
                continue;
            }
            bool right = speaker is 'b' or 't';
            int pair = to.IndexOf('a');
            if (pair < 0) pair = to.IndexOf('s');
            output[Math.Max(0,pair) + (right ? 1 : 0)] += input[ch] * 0.7071f;
        }
        float peak = 1;
        foreach (float x in output) peak = Math.Max(peak, Math.Abs(x));
        if (peak > 1) for (int i = 0; i < output.Length; i++) output[i] /= peak;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = source.WaveFormat.Channels;
        int needed = count / channels * n;
        if (_input.Length < needed) _input = new float[needed];
        int frames = source.Read(_input, 0, needed) / n;
        for (int i = 0; i < frames; i++)
        {
            int pos = offset + i*channels;
            var input = _input.AsSpan(i*n,n);
            if (n >= 3 && channels >= 3 && n <= 8 && channels <= 8)
            {
                MapSurround(input, buffer.AsSpan(pos,channels));
                continue;
            }
            var (l,r) = Stereo(input);
            buffer[pos] = channels == 1 ? (l+r)*0.5f : l;
            if (channels > 1) buffer[pos+1] = r;
            for (int ch = 2; ch < channels; ch++) buffer[pos+ch] = 0f;
        }
        return frames*channels;
    }
}
