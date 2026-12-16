using NAudio.CoreAudioApi;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Low-latency WASAPI loopback capture.
/// Unlike NAudio's default <see cref="NAudio.Wave.WasapiLoopbackCapture"/> (which hardcodes
/// a 100 ms buffer and sleeps ~50–65 ms per poll burst), this capture requests a compact
/// buffer duration so packets arrive every ~10–12 ms, matching the WASAPI engine mix period
/// and preventing secondary output buffer starvation.
/// </summary>
public sealed class LowLatencyLoopbackCapture : WasapiCapture
{
    public const int DefaultBufferMilliseconds = 24;

    public LowLatencyLoopbackCapture(
        MMDevice captureDevice,
        bool useEventSync = false,
        int audioBufferMillisecondsLength = DefaultBufferMilliseconds)
        : base(captureDevice, useEventSync, Math.Clamp(audioBufferMillisecondsLength, 10, 100))
    {
    }

    protected override AudioClientStreamFlags GetAudioClientStreamFlags()
    {
        return AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
    }
}
