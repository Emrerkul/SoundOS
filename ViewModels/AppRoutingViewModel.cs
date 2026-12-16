using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Models;

namespace MultiAudioRouter.ViewModels;

public sealed class AppRoutingViewModel : ObservableObject, IDisposable
{
    private readonly AudioRouterEngine _routerEngine;
    private readonly AppAudioPolicyService _policyService;
    private readonly AppAudioSessionService _sessionService;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _autoRefreshTimer;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _policyOpGate = new(1, 1);
    private readonly ConcurrentDictionary<uint, float> _pendingVolumeUpdates = new();

    private string _statusMessage = string.Empty;
    private bool _isDefaultStatus = true;
    private bool _hasStatusError;
    private bool _isTabActive;
    private bool _isWindowVisible = true;
    private bool _devicesDirty = true;
    private int _volumeFlushRunning;
    private volatile bool _disposed;

    public AppRoutingViewModel(
        AudioRouterEngine routerEngine,
        AppAudioPolicyService policyService,
        AppAudioSessionService sessionService,
        Dispatcher dispatcher)
    {
        _routerEngine = routerEngine ?? throw new ArgumentNullException(nameof(routerEngine));
        _policyService = policyService ?? throw new ArgumentNullException(nameof(policyService));
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        AvailableOutputs = new ObservableCollection<AppOutputOption>();
        AppSessions = new ObservableCollection<AppAudioItemViewModel>();

        RefreshCommand = new RelayCommand(() => _ = RefreshSessionsAsync(forceDeviceReload: true));
        ResetAllCommand = new RelayCommand(() => _ = ResetAllToDefaultAsync(), () => _policyService.IsSupported);

        if (!_policyService.IsSupported)
        {
            _statusMessage = _policyService.UnavailableReason ?? LocalizationService.Instance["appRouting.unavailableOs"];
            _isDefaultStatus = false;
            HasStatusError = true;
        }
        else
        {
            _statusMessage = LocalizationService.Instance["appRouting.defaultStatus"];
            _isDefaultStatus = true;
        }

        _autoRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _autoRefreshTimer.Tick += OnAutoRefreshTick;
    }

    public ObservableCollection<AppOutputOption> AvailableOutputs { get; }

    public event Action<uint?, string?>? AppMultiOutputShareToggled;

    public bool IsProcessLoopbackSupported => ProcessLoopbackCapture.IsSupported;

    public void SetInfoStatus(string message, bool isError = false)
    {
        _isDefaultStatus = false;
        HasStatusError = isError;
        StatusMessage = message;
    }

    public void UpdateSharedProcessIndicator(uint? sharedPid)
    {
        foreach (AppAudioItemViewModel app in AppSessions)
        {
            app.IsMultiOutputShared = sharedPid.HasValue && app.ProcessId == sharedPid.Value;
        }
    }

    private void OnToggleAppMultiOutputShare(AppAudioItemViewModel item)
    {
        if (_disposed)
        {
            return;
        }

        if (item.IsMultiOutputShared)
        {
            AppMultiOutputShareToggled?.Invoke(null, null);
        }
        else
        {
            AppMultiOutputShareToggled?.Invoke(item.ProcessId, item.AppName);
        }
    }

    public ObservableCollection<AppAudioItemViewModel> AppSessions { get; }

    public ICommand RefreshCommand { get; }

    public RelayCommand ResetAllCommand { get; }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool HasStatusError
    {
        get => _hasStatusError;
        private set => SetProperty(ref _hasStatusError, value);
    }

    public bool HasNoSessions => AppSessions.Count == 0;

    public string AppCountSummary => AppSessions.Count switch
    {
        0 => LocalizationService.Instance["appRouting.countZero"],
        1 => LocalizationService.Instance["appRouting.countOne"],
        _ => LocalizationService.Instance.Format("appRouting.countMany", AppSessions.Count)
    };

    public void RefreshLocalizedProperties()
    {
        foreach (AppOutputOption option in AvailableOutputs)
        {
            option.RefreshLocalizedProperties();
        }

        foreach (AppAudioItemViewModel app in AppSessions)
        {
            app.RefreshLocalizedProperties();
        }

        if (_isDefaultStatus)
        {
            StatusMessage = LocalizationService.Instance["appRouting.defaultStatus"];
        }
        else if (!_policyService.IsSupported && string.IsNullOrWhiteSpace(_policyService.UnavailableReason))
        {
            StatusMessage = LocalizationService.Instance["appRouting.unavailableOs"];
        }

        OnPropertyChanged(nameof(AppCountSummary));
    }

    public bool IsTabActive
    {
        get => _isTabActive;
        set
        {
            if (SetProperty(ref _isTabActive, value))
            {
                UpdatePollingState();
            }
        }
    }

    public bool IsWindowVisible
    {
        get => _isWindowVisible;
        set
        {
            if (SetProperty(ref _isWindowVisible, value))
            {
                UpdatePollingState();
            }
        }
    }

    private void UpdatePollingState()
    {
        if (_disposed)
        {
            _autoRefreshTimer.Stop();
            return;
        }

        bool shouldPoll = _isTabActive && _isWindowVisible;
        if (shouldPoll)
        {
            bool reloadDevices = _devicesDirty || AvailableOutputs.Count == 0;
            _devicesDirty = false;
            _ = RefreshSessionsAsync(forceDeviceReload: reloadDevices);
            if (!_autoRefreshTimer.IsEnabled)
            {
                _autoRefreshTimer.Start();
            }
        }
        else
        {
            if (_autoRefreshTimer.IsEnabled)
            {
                _autoRefreshTimer.Stop();
            }
        }
    }

    public void OnDevicesTopologyChanged()
    {
        if (_disposed)
        {
            return;
        }

        if (_isTabActive && _isWindowVisible)
        {
            _devicesDirty = false;
            _ = RefreshSessionsAsync(forceDeviceReload: true);
        }
        else
        {
            _devicesDirty = true;
        }
    }

    public void RefreshSessions(bool forceDeviceReload)
    {
        _ = RefreshSessionsAsync(forceDeviceReload);
    }

    private async Task RefreshSessionsAsync(bool forceDeviceReload)
    {
        if (_disposed)
        {
            return;
        }

        // Non-overlapping guard: skip tick if a previous refresh is still running.
        if (!_refreshGate.Wait(0))
        {
            return;
        }

        try
        {
            bool anyInteracting = AppSessions.Any(a => a.IsInteracting);
            if (anyInteracting && !forceDeviceReload)
            {
                return;
            }

            bool shouldLoadDevices = forceDeviceReload || AvailableOutputs.Count == 0;

            (IReadOnlyList<AudioDeviceInfo>? devices, IReadOnlyList<AppAudioSessionSnapshot> snapshots) = await Task.Run(() =>
            {
                if (_disposed)
                {
                    return ((IReadOnlyList<AudioDeviceInfo>?)null, (IReadOnlyList<AppAudioSessionSnapshot>)Array.Empty<AppAudioSessionSnapshot>());
                }

                IReadOnlyList<AudioDeviceInfo>? loadedDevices = shouldLoadDevices
                    ? _routerEngine.GetActivePlaybackDevices()
                    : null;

                IReadOnlyList<AppAudioSessionSnapshot> loadedSnapshots = _sessionService.GetActiveAppSessions();
                return (loadedDevices, loadedSnapshots);
            }).ConfigureAwait(false);

            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (devices is not null)
                {
                    RebuildAvailableOutputs(devices);
                }

                if (AvailableOutputs.Count == 0)
                {
                    AvailableOutputs.Add(new AppOutputOption
                    {
                        DeviceId = null,
                        DisplayName = LocalizationService.Instance["appRouting.systemDefault"]
                    });
                }

                var seenPids = new HashSet<uint>();

                foreach (AppAudioSessionSnapshot snap in snapshots)
                {
                    seenPids.Add(snap.ProcessId);
                    AppOutputOption matchedOutput = FindMatchingOutputOption(snap.PersistedDeviceId);

                    AppAudioItemViewModel? existing = AppSessions.FirstOrDefault(a => a.ProcessId == snap.ProcessId);
                    if (existing is not null)
                    {
                        existing.UpdateFromSnapshot(snap, matchedOutput);
                    }
                    else
                    {
                        var item = new AppAudioItemViewModel(
                            snap,
                            matchedOutput,
                            OnAppVolumeChanged,
                            OnAppMuteChanged,
                            OnAppOutputDeviceChanged,
                            OnToggleAppMultiOutputShare)
                        {
                            IsMultiOutputShared = _routerEngine.CaptureProcessId == snap.ProcessId
                        };
                        AppSessions.Add(item);
                    }
                }

                // Remove exited processes that no longer have audio sessions.
                for (int i = AppSessions.Count - 1; i >= 0; i--)
                {
                    if (!seenPids.Contains(AppSessions[i].ProcessId) && !AppSessions[i].IsInteracting)
                    {
                        AppSessions.RemoveAt(i);
                    }
                }

                OnPropertyChanged(nameof(HasNoSessions));
                OnPropertyChanged(nameof(AppCountSummary));
            });
        }
        catch (TaskCanceledException)
        {
        }
        catch (Exception)
        {
            // Suppress transient COM/dispatcher errors during device changes or shutdown.
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private void RebuildAvailableOutputs(IReadOnlyList<AudioDeviceInfo> devices)
    {
        // Preserve current selections by device ID across list updates.
        var currentSelections = AppSessions.ToDictionary(
            a => a.ProcessId,
            a => a.SelectedOutputDevice?.DeviceId);

        AvailableOutputs.Clear();
        AvailableOutputs.Add(new AppOutputOption
        {
            DeviceId = null,
            DisplayName = LocalizationService.Instance["appRouting.systemDefault"]
        });

        foreach (AudioDeviceInfo dev in devices)
        {
            AvailableOutputs.Add(new AppOutputOption
            {
                DeviceId = dev.Id,
                DisplayName = dev.FriendlyName
            });
        }

        foreach (AppAudioItemViewModel app in AppSessions)
        {
            if (currentSelections.TryGetValue(app.ProcessId, out string? prevId))
            {
                app.SetOutputDeviceSilently(FindMatchingOutputOption(prevId));
            }
        }
    }

    private AppOutputOption FindMatchingOutputOption(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            AppOutputOption? match = AvailableOutputs.FirstOrDefault(
                o => string.Equals(o.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return AvailableOutputs[0];
    }

    private void OnAppVolumeChanged(AppAudioItemViewModel item)
    {
        if (_disposed)
        {
            return;
        }

        _pendingVolumeUpdates[item.ProcessId] = item.VolumeScalar;
        if (Interlocked.Exchange(ref _volumeFlushRunning, 1) == 0)
        {
            _ = Task.Run(FlushPendingVolumeUpdates);
        }
    }

    private void FlushPendingVolumeUpdates()
    {
        try
        {
            while (!_disposed)
            {
                bool anyProcessed = false;
                foreach (uint pid in _pendingVolumeUpdates.Keys)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (_pendingVolumeUpdates.TryRemove(pid, out float volume))
                    {
                        anyProcessed = true;
                        _sessionService.SetProcessVolume(pid, volume);
                    }
                }

                if (!anyProcessed)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _volumeFlushRunning, 0);

            if (!_disposed && !_pendingVolumeUpdates.IsEmpty &&
                Interlocked.Exchange(ref _volumeFlushRunning, 1) == 0)
            {
                _ = Task.Run(FlushPendingVolumeUpdates);
            }
        }
    }

    private void OnAppMuteChanged(AppAudioItemViewModel item)
    {
        if (_disposed)
        {
            return;
        }

        uint processId = item.ProcessId;
        bool isMuted = item.IsMuted;

        _ = Task.Run(() =>
        {
            if (!_disposed)
            {
                _sessionService.SetProcessMute(processId, isMuted);
            }
        });
    }

    private void OnAppOutputDeviceChanged(AppAudioItemViewModel item, AppOutputOption? selected)
    {
        if (_disposed)
        {
            return;
        }

        uint processId = item.ProcessId;
        string appName = item.AppName;
        string? targetDeviceId = selected?.DeviceId;
        string? displayName = selected?.DisplayName;

        _ = ApplyAppOutputDeviceAsync(item, processId, appName, targetDeviceId, displayName);
    }

    private async Task ApplyAppOutputDeviceAsync(
        AppAudioItemViewModel item,
        uint processId,
        string appName,
        string? targetDeviceId,
        string? displayName)
    {
        await _policyOpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            (bool ok, string? error, string? actualDeviceId) = await Task.Run(() =>
            {
                bool succeeded = _policyService.TrySetPersistedPlaybackDevice(processId, targetDeviceId, out string? err);
                string? actualId = succeeded ? null : _policyService.GetPersistedPlaybackDeviceId(processId);
                return (succeeded, err, actualId);
            }).ConfigureAwait(false);

            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (ok)
                {
                    item.ErrorText = null;
                    HasStatusError = false;
                    _isDefaultStatus = false;
                    StatusMessage = targetDeviceId is null
                        ? LocalizationService.Instance.Format("appRouting.resetAppSuccess", appName)
                        : LocalizationService.Instance.Format("appRouting.routedAppSuccess", appName, displayName ?? string.Empty);
                }
                else
                {
                    item.ErrorText = error;
                    HasStatusError = true;
                    _isDefaultStatus = false;
                    StatusMessage = error ?? LocalizationService.Instance.Format("appRouting.updateOutputError", appName);

                    // Revert ComboBox selection to the actual persisted endpoint.
                    item.SetOutputDeviceSilently(FindMatchingOutputOption(actualDeviceId));
                }
            });
        }
        catch (TaskCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            _policyOpGate.Release();
        }
    }

    private async Task ResetAllToDefaultAsync()
    {
        await _policyOpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            (bool ok, string? error) = await Task.Run(() =>
            {
                bool succeeded = _policyService.TryClearAllPersistedEndpoints(out string? err);
                return (succeeded, err);
            }).ConfigureAwait(false);

            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (ok)
                {
                    AppOutputOption systemDefault = AvailableOutputs.FirstOrDefault()
                        ?? new AppOutputOption { DeviceId = null, DisplayName = LocalizationService.Instance["appRouting.systemDefault"] };

                    foreach (AppAudioItemViewModel app in AppSessions)
                    {
                        app.ErrorText = null;
                        app.SetOutputDeviceSilently(systemDefault);
                    }

                    HasStatusError = false;
                    _isDefaultStatus = false;
                    StatusMessage = LocalizationService.Instance["appRouting.resetAllSuccess"];
                }
                else
                {
                    HasStatusError = true;
                    _isDefaultStatus = false;
                    StatusMessage = error ?? LocalizationService.Instance["appRouting.resetAllError"];
                }
            });
        }
        catch (TaskCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            _policyOpGate.Release();
        }
    }

    private void OnAutoRefreshTick(object? sender, EventArgs e)
    {
        if (!_disposed && _isTabActive && _isWindowVisible)
        {
            _ = RefreshSessionsAsync(forceDeviceReload: false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _autoRefreshTimer.Stop();
        _autoRefreshTimer.Tick -= OnAutoRefreshTick;
    }
}
