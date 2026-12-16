using System.Runtime.InteropServices;

namespace MultiAudioRouter.Services;

/// <summary>
/// Enforces a single running instance per Windows user session and signals
/// the existing instance to restore its window when launched a second time.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    private const string MutexName = @"Local\SoundOS_SingleInstance_Mutex_v1";
    private const string ActivateEventName = @"Local\SoundOS_Activate_Event_v1";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _activateEvent;
    private readonly CancellationTokenSource? _cts;
    private readonly Thread? _listenerThread;
    private bool _disposed;

    public bool IsPrimaryInstance { get; }

    public event Action? ActivationRequested;

    public SingleInstanceService()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        IsPrimaryInstance = createdNew;

        if (createdNew)
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _cts = new CancellationTokenSource();
            _listenerThread = new Thread(ListenForActivation)
            {
                IsBackground = true,
                Name = "SingleInstanceActivationListener"
            };
            _listenerThread.Start();
        }
    }

    public static void SignalPrimaryInstance()
    {
        try
        {
            using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
            existingEvent.Set();
        }
        catch
        {
            // Existing instance may be starting up or shutting down.
        }
    }

    private void ListenForActivation()
    {
        if (_activateEvent is null || _cts is null)
        {
            return;
        }

        try
        {
            WaitHandle[] handles = { _activateEvent, _cts.Token.WaitHandle };

            while (!_cts.IsCancellationRequested)
            {
                int signaledIndex = WaitHandle.WaitAny(handles);
                if (signaledIndex == 0 && !_cts.IsCancellationRequested)
                {
                    try
                    {
                        ActivationRequested?.Invoke();
                    }
                    catch
                    {
                        // Ignore activation callback failures during shutdown.
                    }
                }
                else
                {
                    break;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Expected during shutdown teardown.
        }
        catch (InvalidOperationException)
        {
            // Ignore shutdown races.
        }
        catch
        {
            // Never allow background listener exceptions to crash the process.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_cts is not null)
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (Exception)
            {
            }

            try
            {
                _listenerThread?.Join(TimeSpan.FromMilliseconds(200));
            }
            catch (Exception)
            {
            }

            try
            {
                _cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception)
            {
            }
        }

        try
        {
            _activateEvent?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
        }

        if (IsPrimaryInstance)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Ignore if mutex was already released or not owned by this thread.
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (COMException)
            {
            }
            catch (Exception)
            {
            }
        }

        try
        {
            _mutex.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (COMException)
        {
        }
        catch (Exception)
        {
        }
    }
}
