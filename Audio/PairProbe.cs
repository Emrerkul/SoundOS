namespace MultiAudioRouter.Audio;

// Both timelines are indexed by the same source frames, before resampling, DSP and WASAPI.
internal sealed class PairProbe
{
    internal static readonly int[] FirstMs = { 250, 1750, 3450 };
    internal static readonly int[] SecondMs = { 950, 2650, 4250 };
    private readonly float[] _first;
    private readonly float[] _second;
    private readonly int _channels;
    private int _frame;
    internal readonly OutputStreamPipeline First;
    internal readonly OutputStreamPipeline Second;
    private readonly long _a, _b;
    internal bool Stable => First.GetMetrics().UnderrunCount == _a && Second.GetMetrics().UnderrunCount == _b;

    internal PairProbe(OutputStreamPipeline first, OutputStreamPipeline second, int rate, int channels)
    {
        First = first;
        Second = second;
        _a = first.GetMetrics().UnderrunCount;
        _b = second.GetMetrics().UnderrunCount;
        _channels = channels;
        _first = Timeline(rate, channels, false);
        _second = Timeline(rate, channels, true);
    }

    internal static float[] Timeline(int rate, int channels, bool second)
    {
        var track = new float[checked(rate * channels * 5)];
        var signal = SyncAssistantService.Chirp(rate);
        if (second) Array.Reverse(signal);
        foreach (int ms in second ? SecondMs : FirstMs)
        {
            int start = (int)Math.Round(rate * ms / 1000.0);
            for (int i = 0; i < signal.Length; i++)
                for (int ch = 0; ch < Math.Min(2, channels); ch++)
                    track[(start+i)*channels+ch] = signal[i];
        }
        return track;
    }

    internal bool Write(OutputStreamPipeline output, int frames)
    {
        if (output != First && output != Second) return false;
        var track = output == First ? _first : _second;
        int offset = _frame * _channels;
        if (offset + frames * _channels > track.Length) return false;
        output.WriteProbe(track.AsSpan(offset, frames * _channels));
        return true;
    }

    internal void Advance(int frames) => _frame = Math.Min(_first.Length / _channels, _frame + frames);
}
