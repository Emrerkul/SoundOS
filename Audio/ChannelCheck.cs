using NAudio.Wave;

namespace MultiAudioRouter.Audio;

internal enum CheckSide { Left, Right, Both }

// Finite, low-level stereo probe. The envelope prevents discontinuities on either edge.
internal sealed class ChannelCheck : ISampleProvider
{
    private readonly CheckSide _side;
    private readonly float _amplitude;
    private int _sample;
    private float _peak;
    public WaveFormat WaveFormat { get; }
    public float Peak => Volatile.Read(ref _peak);

    internal ChannelCheck(int rate, CheckSide side, float gain)
    {
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        _side = side;
        _amplitude = float.IsFinite(gain) ? 0.04f * Math.Clamp(gain, 0, 1) : 0;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int rate = WaveFormat.SampleRate;
        int frames = rate * 3 / 4;
        int read = Math.Min(count, frames * 2 - _sample);
        float peak = 0;
        for (int i = 0; i < read; i++, _sample++)
        {
            int frame = _sample / 2;
            bool right = (_sample & 1) != 0;
            float edge = Math.Min(frame, frames - 1 - frame) / (0.04f * rate);
            float value = _side == (right ? CheckSide.Left : CheckSide.Right) ? 0 :
                _amplitude * Math.Min(1, edge) * MathF.Sin(2 * MathF.PI * 440 * frame / rate);
            buffer[offset+i] = value;
            peak = Math.Max(peak, Math.Abs(value));
        }
        Volatile.Write(ref _peak, peak);
        return read;
    }
}
