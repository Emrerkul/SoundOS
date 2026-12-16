using System.Runtime.InteropServices;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Requests 1 ms Windows multimedia timer resolution while audio routing is active
/// so sleep-based WASAPI capture/playback polling does not suffer 15.6 ms OS tick jitter.
/// Restores normal system timer resolution immediately upon disposal.
/// </summary>
public sealed class MultimediaTimerScope : IDisposable
{
    private const uint TargetPeriodMs = 1;
    private int _disposed;
    private readonly bool _acquired;

    public MultimediaTimerScope()
    {
        try
        {
            _acquired = TimeBeginPeriod(TargetPeriodMs) == 0;
        }
        catch
        {
            _acquired = false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_acquired)
        {
            try
            {
                _ = TimeEndPeriod(TargetPeriodMs);
            }
            catch
            {
                // Ignore timer cleanup failure during shutdown.
            }
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod", ExactSpelling = true)]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod", ExactSpelling = true)]
    private static extern uint TimeEndPeriod(uint period);
}
