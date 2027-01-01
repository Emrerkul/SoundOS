using NAudio.Wave;

namespace MultiAudioRouter.Audio;

// Run only for a newly installed update. Never open a device or play the probe.
internal static class AudioSelfTest
{
    internal static bool Run()
    {
        var input = new AdaptiveJitterBufferProvider(new WaveFormat(48000, 16, 2), 40, 35, 180, 400, 8);
        var pcm = new byte[4800 * 4];
        for (int i = 0; i < pcm.Length; i += 4)
        {
            pcm[i + 1] = 0x40;
            pcm[i + 3] = 0xC0;
        }
        input.AddBytes(pcm, 0, pcm.Length);
        var eq = new EqualizerSampleProvider(input);
        var gain = new GainSampleProvider(new DelaySampleProvider(eq), eq) { Volume = 0.5f };
        var samples = new float[2048];
        // Skip the jitter buffer's 3 ms startup ramp and evaluate steady-state stereo.
        return gain.Read(samples, 0, samples.Length) == samples.Length && Valid(samples.AsSpan(480));
    }

    internal static bool Valid(ReadOnlySpan<float> samples)
    {
        if (samples.Length < 2 || samples.Length % 2 != 0) return false;
        for (int i = 0; i < samples.Length; i += 2)
            if (!(samples[i] is > 0.24f and < 0.26f && samples[i + 1] is > -0.26f and < -0.24f))
                return false;
        return true;
    }
}
