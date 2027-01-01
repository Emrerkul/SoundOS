namespace MultiAudioRouter.Services;

// Release ownership and check for more work under the same lock.
internal sealed class RefreshQueue
{
    private readonly object _gate = new();
    private bool _running, _again;

    internal async Task RequestAsync(Func<Task> refresh)
    {
        lock (_gate)
        {
            if (_running) { _again = true; return; }
            _running = true;
        }
        while (true)
        {
            try { await refresh().ConfigureAwait(false); }
            catch
            {
                lock (_gate) _running = _again = false;
                throw;
            }
            lock (_gate)
            {
                if (!_again) { _running = false; return; }
                _again = false;
            }
        }
    }
}
