using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MultiAudioRouter.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Configuration snapshot for a secondary output stream including DSP settings.
/// </summary>
public readonly record struct OutputDeviceSettings(
    float Volume,
    bool IsMuted,
    int DelayMs,
    float Pan = 0.0f,
    bool IsMono = false,
    bool EqEnabled = false,
    float[]? EqBands = null);

/// <summary>
/// Core audio routing engine: captures system audio via low-latency WASAPI Loopback from a chosen
/// source playback device and fans it out to any number of secondary WASAPI outputs with
/// adaptive jitter buffering, clock-drift compensation, silence keep-alive, and transient recovery.
/// </summary>
public sealed class AudioRouterEngine : IDisposable
{
    private const int DeviceNotificationDebounceMs = 280;
    private const int TransientRecoveryDelayMs = 400;
    private const int MaxConsecutiveSourceRecoveries = 2;
    private const int MaxConsecutiveOutputRecoveries = 3;
    private static readonly TimeSpan RecoveryCounterResetWindow = TimeSpan.FromSeconds(15);

    // Windows Core Audio PKEY_Device_EnumeratorName ({a45c254e-df1c-4efd-8020-67d146a850e0}, 24)
    private static readonly PropertyKey PkeyDeviceEnumeratorName = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

    private readonly object _stateLock = new();
    private readonly object _debounceLock = new();
    private readonly MMDeviceEnumerator _deviceEnumerator;
    private readonly DeviceNotificationClient _notificationClient;
    private readonly System.Threading.Timer _deviceChangeDebounceTimer;
    private readonly Dictionary<string, OutputStreamPipeline> _pipelines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, OutputDeviceSettings> _desiredOutputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Count, DateTime LastAttemptUtc)> _outputRecoveryCounts = new(StringComparer.OrdinalIgnoreCase);

    private volatile OutputStreamPipeline[] _pipelineSnapshot = Array.Empty<OutputStreamPipeline>();
    private volatile PairProbe? _pairProbe;
    private LowLatencyLoopbackCapture? _capture;
    private ProcessLoopbackCapture? _processCapture;
    private MMDevice? _captureDevice;
    private SilentKeepAliveStream? _keepAliveStream;
    private MultimediaTimerScope? _timerScope;
    private WaveFormat? _captureFormat;
    private string? _sourceDeviceId;
    private uint? _captureProcessId;
    private string? _captureProcessName;
    private bool _isRouting;
    private long _routingGeneration;
    private int _sourceRecoveryCount;
    private DateTime _lastSourceRecoveryUtc = DateTime.MinValue;
    private volatile bool _disposed;
    private int _disposeStarted;

    public AudioRouterEngine()
    {
        _deviceEnumerator = new MMDeviceEnumerator();
        _notificationClient = new DeviceNotificationClient();
        _deviceChangeDebounceTimer = new System.Threading.Timer(
            OnDeviceChangeDebounceElapsed,
            null,
            Timeout.Infinite,
            Timeout.Infinite);

        _notificationClient.DeviceAdded += OnDeviceTopologyChanged;
        _notificationClient.DeviceRemoved += OnDeviceRemoved;
        _notificationClient.DeviceStateChanged += OnDeviceStateChanged;
        _notificationClient.DefaultDeviceChanged += OnDefaultDeviceChanged;

        _deviceEnumerator.RegisterEndpointNotificationCallback(_notificationClient);
    }

    public event Action? DevicesChanged;
    public event Action<bool, string>? RoutingStateChanged;
    public event Action<string, string>? OutputDeviceError;
    public event Action<string>? BluetoothDeviceActivated;

    public uint? CaptureProcessId
    {
        get
        {
            lock (_stateLock)
            {
                return _captureProcessId;
            }
        }
    }

    public string? CaptureProcessName
    {
        get
        {
            lock (_stateLock)
            {
                return _captureProcessName;
            }
        }
    }

    public bool IsRouting
    {
        get
        {
            lock (_stateLock)
            {
                return _isRouting;
            }
        }
    }

    public string? SourceDeviceId
    {
        get
        {
            lock (_stateLock)
            {
                return _sourceDeviceId;
            }
        }
    }

    public int ActiveOutputCount => _pipelineSnapshot.Length;

    // Null means the snapshot is unreliable. Only a successful empty scan means no devices.
    public IReadOnlyList<AudioDeviceInfo>? GetActivePlaybackDevices()
    {
        var results = new List<AudioDeviceInfo>();
        if (_disposed)
        {
            return null;
        }

        string? defaultId = TryGetDefaultPlaybackDeviceId();

        try
        {
            MMDeviceCollection devices = _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (MMDevice device in devices)
            {
                try
                {
                    int sampleRate = 0;
                    int channels = 0;
                    try
                    {
                        using var client = device.AudioClient;
                        WaveFormat mixFormat = client.MixFormat;
                        sampleRate = mixFormat.SampleRate;
                        channels = mixFormat.Channels;
                    }
                    catch
                    {
                        // Some transitional devices temporarily fail MixFormat queries.
                    }

                    string friendlyName = device.FriendlyName;
                    AudioDeviceType deviceType = DetectDeviceType(device, friendlyName);

                    results.Add(new AudioDeviceInfo
                    {
                        Id = device.ID,
                        FriendlyName = friendlyName,
                        IsDefault = string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase),
                        SampleRate = sampleRate,
                        Channels = channels,
                        DeviceType = deviceType
                    });
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            // A partial snapshot could incorrectly remove the active source.
            System.Diagnostics.Trace.TraceError("Playback enumeration: {0} ({1:X8})", ex.GetType().Name, ex.HResult);
            return null;
        }

        results.Sort((a, b) =>
        {
            int defaultCompare = b.IsDefault.CompareTo(a.IsDefault);
            return defaultCompare != 0
                ? defaultCompare
                : string.Compare(a.FriendlyName, b.FriendlyName, StringComparison.OrdinalIgnoreCase);
        });

        return results;
    }

    public string? TryGetDefaultPlaybackDeviceId()
    {
        if (_disposed)
        {
            return null;
        }

        try
        {
            using MMDevice defaultDevice = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return defaultDevice.ID;
        }
        catch
        {
            return null;
        }
    }

    public bool SetSourceDevice(string? deviceId, bool setAsWindowsDefault = false)
    {
        if (_disposed)
        {
            return false;
        }

        bool defaultChanged = false;
        if (setAsWindowsDefault && !string.IsNullOrEmpty(deviceId))
        {
            defaultChanged = AudioPolicyConfig.TrySetDefaultPlaybackDevice(deviceId);
        }

        bool notifyState = false;
        bool isRoutingNow = false;
        string statusMessage = string.Empty;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return defaultChanged;
            }

            if (string.Equals(_sourceDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                return defaultChanged;
            }

            _sourceDeviceId = deviceId;
            _sourceRecoveryCount = 0;

            // Feedback loop prevention: never allow the source device to also be a secondary output
            // in full-device loopback mode (Process Loopback captures only a single app, so all outputs are allowed).
            if (_captureProcessId is null && !string.IsNullOrEmpty(deviceId))
            {
                _desiredOutputs.TryRemove(deviceId, out _);
                RemovePipelineLocked(deviceId);
            }

            // Seamlessly restart loopback capture and active output pipelines if routing is active.
            if (_isRouting)
            {
                CleanupCaptureAndPipelinesLocked();

                if (!string.IsNullOrEmpty(deviceId))
                {
                    isRoutingNow = StartCaptureAndPipelinesLocked(deviceId, out statusMessage);
                }
                else
                {
                    isRoutingNow = false;
                    statusMessage = "Routing stopped – no source device selected";
                }

                notifyState = true;
            }
        }

        if (notifyState && !_disposed)
        {
            RoutingStateChanged?.Invoke(isRoutingNow, statusMessage);
        }

        return defaultChanged;
    }

    public bool EnableOutput(string deviceId, OutputDeviceSettings settings)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            // Prevent feedback loop by blocking the active source device (only in system loopback mode).
            if (_captureProcessId is null &&
                string.Equals(deviceId, _sourceDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _desiredOutputs[deviceId] = settings;

            if (_isRouting && _captureFormat is not null)
            {
                // CRITICAL: If a healthy pipeline for this device is already running, update its
                // live parameters in-place instead of tearing down and restarting WasapiOut
                // (which previously caused audible Bluetooth dropouts on every device refresh).
                if (_pipelines.TryGetValue(deviceId, out OutputStreamPipeline? existing))
                {
                    existing.ApplySettings(settings);
                    return true;
                }

                _outputRecoveryCounts.Remove(deviceId);
                return TryStartOutputPipelineLocked(deviceId, settings);
            }

            return true;
        }
    }

    public void DisableOutput(string deviceId)
    {
        lock (_stateLock)
        {
            _desiredOutputs.TryRemove(deviceId, out _);
            _outputRecoveryCounts.Remove(deviceId);
            RemovePipelineLocked(deviceId);
        }
    }

    public void UpdateOutputVolume(string deviceId, float volume)
    {
        while (_desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings existing))
        {
            if (_desiredOutputs.TryUpdate(deviceId, existing with { Volume = volume }, existing)) break;
        }

        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (string.Equals(snapshot[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                snapshot[i].SetVolume(volume);
                break;
            }
        }
    }

    public void UpdateOutputMute(string deviceId, bool isMuted)
    {
        while (_desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings existing))
        {
            if (_desiredOutputs.TryUpdate(deviceId, existing with { IsMuted = isMuted }, existing)) break;
        }

        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (string.Equals(snapshot[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                snapshot[i].SetMuted(isMuted);
                break;
            }
        }
    }

    public void UpdateOutputDelay(string deviceId, int delayMs)
    {
        while (_desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings existing))
        {
            if (_desiredOutputs.TryUpdate(deviceId, existing with { DelayMs = delayMs }, existing)) break;
        }

        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (string.Equals(snapshot[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                snapshot[i].SetDelayMs(delayMs);
                break;
            }
        }
    }

    public void UpdateOutputPan(string deviceId, float pan)
    {
        while (_desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings existing))
        {
            if (_desiredOutputs.TryUpdate(deviceId, existing with { Pan = pan }, existing)) break;
        }

        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (string.Equals(snapshot[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                snapshot[i].SetPan(pan);
                break;
            }
        }
    }

    public void UpdateOutputMono(string deviceId, bool isMono)
    {
        while (_desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings existing))
        {
            if (_desiredOutputs.TryUpdate(deviceId, existing with { IsMono = isMono }, existing)) break;
        }

        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (string.Equals(snapshot[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                snapshot[i].SetMono(isMono);
                break;
            }
        }
    }

    public void UpdateOutputEqualizer(string deviceId, bool enabled, float[]? bands)
    {
        float[]? copy = bands is not null ? (float[])bands.Clone() : null;
        while (_desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings existing))
        {
            if (_desiredOutputs.TryUpdate(deviceId, existing with { EqEnabled = enabled, EqBands = copy }, existing)) break;
        }

        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (string.Equals(snapshot[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                snapshot[i].SetEqualizer(enabled, copy);
                break;
            }
        }
    }

    public void UpdateOutputEqualizerBand(string deviceId, int bandIndex, float gainDb)
    {
        while (_desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings existing))
        {
            float[] bands = existing.EqBands is { Length: EqualizerSampleProvider.BandCount }
                ? (float[])existing.EqBands.Clone()
                : new float[EqualizerSampleProvider.BandCount];
            if ((uint)bandIndex < EqualizerSampleProvider.BandCount)
            {
                bands[bandIndex] = gainDb;
            }

            if (_desiredOutputs.TryUpdate(deviceId, existing with { EqBands = bands }, existing)) break;
        }

        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (string.Equals(snapshot[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                snapshot[i].SetEqualizerBand(bandIndex, gainDb);
                break;
            }
        }
    }

    internal PairProbe BeginPair(string first, string second, bool keepDelay)
    {
        lock (_stateLock)
        {
            if (_pairProbe != null || !_isRouting || _captureProcessId.HasValue || _captureFormat == null ||
                !_pipelines.TryGetValue(first, out var a) || !_pipelines.TryGetValue(second, out var b) || a == b)
                throw new InvalidOperationException("Two active outputs are required.");
            var probe = new PairProbe(a,b,_captureFormat.SampleRate,_captureFormat.Channels);
            if (!keepDelay)
            {
                a.SetDelayMs(0);
                b.SetDelayMs(0);
            }
            _pairProbe = probe;
            return probe;
        }
    }

    internal bool EndPair(PairProbe probe)
    {
        lock (_stateLock)
        {
            if (_pairProbe != probe) return false;
            _pairProbe = null;
            foreach (var pipeline in new[] {probe.First, probe.Second})
                if (_desiredOutputs.TryGetValue(pipeline.DeviceId, out var settings))
                    pipeline.SetDelayMs(settings.DelayMs);
            return probe.Stable && _pipelineSnapshot.Contains(probe.First) && _pipelineSnapshot.Contains(probe.Second);
        }
    }

    // Override live DSP controls only. Never write the probe delay to a saved device profile.
    internal bool SetCalibrationTarget(string? id, int probeMs = 0)
    {
        lock (_stateLock)
        {
            if (id != null && (!_isRouting || _captureProcessId != null || !_pipelines.ContainsKey(id)))
                return false;
            foreach (var (key, pipeline) in _pipelines)
            {
                if (!_desiredOutputs.TryGetValue(key, out var settings)) continue;
                bool target = string.Equals(key, id, StringComparison.OrdinalIgnoreCase);
                pipeline.SetMuted(settings.IsMuted || (id != null && !target));
                pipeline.SetDelayMs(target ? probeMs : settings.DelayMs);
            }
            return true;
        }
    }

    public OutputPipelineMetrics GetOutputMetrics(string deviceId)
    {
        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (string.Equals(snapshot[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                return snapshot[i].GetMetrics();
            }
        }

        return default;
    }

    public float GetPrimaryPeakLevel()
    {
        if (_disposed)
        {
            return 0f;
        }

        try
        {
            MMDevice? dev = _captureDevice;
            if (dev is not null)
            {
                return Math.Clamp(dev.AudioMeterInformation.MasterPeakValue, 0f, 1f);
            }
        }
        catch
        {
        }

        return 0f;
    }

    /// <summary>
    /// Switches between full system loopback (processId == null) and single-app Process Loopback
    /// multi-output mode (Windows 10 Build 20348+ / Windows 11).
    /// </summary>
    public bool SetCaptureProcess(uint? processId, string? appName)
    {
        if (_disposed)
        {
            return false;
        }

        if (processId is not null && !ProcessLoopbackCapture.IsSupported)
        {
            return false;
        }

        bool notifyState = false;
        bool isRoutingNow = false;
        string statusMessage = string.Empty;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_captureProcessId == processId)
            {
                return true;
            }

            _captureProcessId = processId;
            _captureProcessName = processId is null ? null : appName;

            if (_isRouting)
            {
                string? src = _sourceDeviceId ?? TryGetDefaultPlaybackDeviceId();
                CleanupCaptureAndPipelinesLocked();
                if (!string.IsNullOrEmpty(src) || _captureProcessId is not null)
                {
                    isRoutingNow = StartCaptureAndPipelinesLocked(src ?? string.Empty, out statusMessage);
                }

                notifyState = true;
            }
        }

        if (notifyState && !_disposed)
        {
            RoutingStateChanged?.Invoke(isRoutingNow, statusMessage);
        }

        return true;
    }

    public bool StartRouting(bool ensureWindowsDefault = true)
    {
        string? targetSourceId;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_isRouting)
            {
                return true;
            }

            targetSourceId = _sourceDeviceId ?? TryGetDefaultPlaybackDeviceId();
        }

        // Ensure Windows routes system playback to the chosen loopback source before capture starts.
        if (ensureWindowsDefault && !string.IsNullOrEmpty(targetSourceId))
        {
            _ = AudioPolicyConfig.TrySetDefaultPlaybackDevice(targetSourceId);
        }

        string statusMessage;
        bool started;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_isRouting)
            {
                return true;
            }

            targetSourceId ??= _sourceDeviceId ?? TryGetDefaultPlaybackDeviceId();
            if (string.IsNullOrEmpty(targetSourceId))
            {
                statusMessage = "No active playback device found.";
                started = false;
                goto Notify;
            }

            _sourceDeviceId = targetSourceId;
            _sourceRecoveryCount = 0;
            _outputRecoveryCounts.Clear();
            if (_captureProcessId is null)
            {
                _desiredOutputs.TryRemove(targetSourceId, out _);
            }

            started = StartCaptureAndPipelinesLocked(targetSourceId, out statusMessage);
        }

    Notify:
        RoutingStateChanged?.Invoke(started, statusMessage);
        return started;
    }

    private bool StartCaptureAndPipelinesLocked(string targetSourceId, out string statusMessage)
    {
        try
        {
            _routingGeneration++;

            // Request 1 ms Windows multimedia timer resolution while routing is active
            // so capture/render sleep loops avoid 15.6 ms OS timer tick jitter.
            _timerScope = new MultimediaTimerScope();

            if (_captureProcessId is uint targetPid)
            {
                // Single-App Process Loopback mode: capture ONLY this app's process tree and fan out
                // to all selected outputs without mixing system notifications or other apps.
                _processCapture = new ProcessLoopbackCapture(targetPid, LowLatencyLoopbackCapture.DefaultBufferMilliseconds);
                _captureFormat = _processCapture.WaveFormat;
                _processCapture.DataAvailable += OnCaptureDataAvailable;
                _processCapture.RecordingStopped += OnCaptureRecordingStopped;
                _processCapture.StartRecording();
                _isRouting = true;

                foreach (var kvp in _desiredOutputs.ToArray())
                {
                    TryStartOutputPipelineLocked(kvp.Key, kvp.Value);
                }
            }
            else
            {
                _captureDevice = _deviceEnumerator.GetDevice(targetSourceId);
                if (_captureDevice.State != DeviceState.Active)
                {
                    throw new InvalidOperationException("Selected source device is not active.");
                }

                // Keep the source endpoint's Windows Audio Engine mix graph continuously clocked
                // during quiet gaps so loopback never stalls and Bluetooth A2DP stays awake.
                _keepAliveStream = SilentKeepAliveStream.TryStart(_deviceEnumerator, targetSourceId);

                // Event-driven loopback is supported from Windows 10 1703. Extra capacity
                // absorbs scheduling stalls without sleeping for half the buffer each poll.
                bool events = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063);
                _capture = new LowLatencyLoopbackCapture(
                    _captureDevice,
                    useEventSync: events,
                    audioBufferMillisecondsLength: events ? 80 : LowLatencyLoopbackCapture.DefaultBufferMilliseconds);
                _captureFormat = _capture.WaveFormat;
                _capture.DataAvailable += OnCaptureDataAvailable;
                _capture.RecordingStopped += OnCaptureRecordingStopped;

                // Start loopback capture before starting secondary pipelines so buffers begin filling immediately.
                _capture.StartRecording();
                _isRouting = true;

                // Start all currently selected secondary output pipelines (each pre-buffers smoothly before releasing audio).
                foreach (var kvp in _desiredOutputs.ToArray())
                {
                    if (!string.Equals(kvp.Key, _sourceDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        TryStartOutputPipelineLocked(kvp.Key, kvp.Value);
                    }
                }
            }

            statusMessage = BuildActiveStatusMessageLocked();
            return true;
        }
        catch (Exception ex)
        {
            CleanupCaptureAndPipelinesLocked();
            statusMessage = $"Failed to start routing: {ex.Message}";
            return false;
        }
    }

    public void StopRouting(string? reason = null)
    {
        bool wasRouting;
        lock (_stateLock)
        {
            wasRouting = _isRouting;
            CleanupCaptureAndPipelinesLocked();
        }

        if (wasRouting || !string.IsNullOrEmpty(reason))
        {
            RoutingStateChanged?.Invoke(false, reason ?? "Routing stopped");
        }
    }

    private bool TryStartOutputPipelineLocked(string deviceId, OutputDeviceSettings settings)
    {
        if (_captureFormat is null)
        {
            return false;
        }

        RemovePipelineLocked(deviceId);

        MMDevice? device = null;
        OutputStreamPipeline? pipeline = null;
        try
        {
            device = _deviceEnumerator.GetDevice(deviceId);
            if (device.State != DeviceState.Active)
            {
                device.Dispose();
                OutputDeviceError?.Invoke(deviceId, "Device is not active.");
                return false;
            }

            AudioDeviceType deviceType = DetectDeviceType(device, device.FriendlyName);

            pipeline = new OutputStreamPipeline(
                device,
                _captureFormat,
                deviceType,
                settings);

            // Pipeline now owns the MMDevice lifetime.
            device = null;

            pipeline.PipelineFaulted += OnPipelineFaulted;
            pipeline.Start();

            _pipelines[deviceId] = pipeline;
            RefreshSnapshotLocked();
            return true;
        }
        catch (Exception ex)
        {
            if (pipeline != null)
            {
                if (_pipelines.ContainsKey(deviceId)) RemovePipelineLocked(deviceId);
                else
                {
                    pipeline.PipelineFaulted -= OnPipelineFaulted;
                    pipeline.Dispose();
                }
            }
            device?.Dispose();
            OutputDeviceError?.Invoke(deviceId, ex.Message);
            return false;
        }
    }

    private void RemovePipelineLocked(string deviceId)
    {
        if (_pipelines.Remove(deviceId, out OutputStreamPipeline? pipeline))
        {
            RefreshSnapshotLocked();
            pipeline.PipelineFaulted -= OnPipelineFaulted;
            pipeline.Dispose();
        }
    }

    private void RefreshSnapshotLocked()
    {
        _pipelineSnapshot = _pipelines.Count == 0
            ? Array.Empty<OutputStreamPipeline>()
            : _pipelines.Values.ToArray();
    }

    private void CleanupCaptureAndPipelinesLocked()
    {
        _routingGeneration++;
        _pairProbe = null;
        _isRouting = false;
        _captureFormat = null;

        LowLatencyLoopbackCapture? capture = _capture;
        _capture = null;
        if (capture is not null)
        {
            capture.DataAvailable -= OnCaptureDataAvailable;
            capture.RecordingStopped -= OnCaptureRecordingStopped;
            try
            {
                capture.StopRecording();
            }
            catch (COMException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (Exception)
            {
                // Ignore if device or Windows Audio service was stopped.
            }

            try
            {
                capture.Dispose();
            }
            catch (COMException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (Exception)
            {
                // Ignore cleanup error.
            }
        }

        ProcessLoopbackCapture? processCapture = _processCapture;
        _processCapture = null;
        if (processCapture is not null)
        {
            processCapture.DataAvailable -= OnCaptureDataAvailable;
            processCapture.RecordingStopped -= OnCaptureRecordingStopped;
            try { processCapture.StopRecording(); } catch { }
            try { processCapture.Dispose(); } catch { }
        }

        SilentKeepAliveStream? keepAlive = _keepAliveStream;
        _keepAliveStream = null;
        if (keepAlive is not null)
        {
            try
            {
                keepAlive.Dispose();
            }
            catch (Exception)
            {
            }
        }

        MMDevice? captureDevice = _captureDevice;
        _captureDevice = null;
        if (captureDevice is not null)
        {
            try
            {
                captureDevice.Dispose();
            }
            catch (COMException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (Exception)
            {
                // Ignore cleanup error.
            }
        }

        OutputStreamPipeline[] toDispose = _pipelines.Values.ToArray();
        _pipelines.Clear();
        _pipelineSnapshot = Array.Empty<OutputStreamPipeline>();

        foreach (OutputStreamPipeline pipeline in toDispose)
        {
            pipeline.PipelineFaulted -= OnPipelineFaulted;
            try
            {
                pipeline.Dispose();
            }
            catch (COMException)
            {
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
        }

        MultimediaTimerScope? timerScope = _timerScope;
        _timerScope = null;
        timerScope?.Dispose();
    }

    private string BuildActiveStatusMessageLocked()
    {
        int count = _pipelines.Count;
        return count switch
        {
            0 => "Routing Active – 0 extra outputs",
            1 => "Routing Active – 1 extra output",
            _ => $"Routing Active – {count} extra outputs"
        };
    }

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        OutputStreamPipeline[] snapshot = _pipelineSnapshot;
        var probe = _pairProbe;
        int frames = probe == null ? 0 : e.BytesRecorded / Math.Max(1, (int)(_captureFormat?.BlockAlign ?? 1));
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (probe != null && probe.Write(snapshot[i], frames)) continue;
            snapshot[i].WriteCapturedAudio(e.Buffer, 0, e.BytesRecorded);
        }
        probe?.Advance(frames);
    }

    private void OnCaptureRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed || e.Exception is null)
        {
            return;
        }

        long failedGeneration;
        string? sourceId;
        lock (_stateLock)
        {
            if (!_isRouting)
            {
                return;
            }

            failedGeneration = _routingGeneration;
            sourceId = _sourceDeviceId;
        }

        _ = Task.Run(async () =>
        {
            if (_disposed)
            {
                return;
            }

            // Attempt automatic recovery if the source device is still Active
            // (handles transient Bluetooth A2DP profile glitches or format changes).
            await Task.Delay(TransientRecoveryDelayMs).ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            bool recovered = false;
            string statusMessage = string.Empty;

            lock (_stateLock)
            {
                if (_disposed || !_isRouting || _routingGeneration != failedGeneration || string.IsNullOrEmpty(sourceId))
                {
                    return;
                }

                DateTime now = DateTime.UtcNow;
                if (now - _lastSourceRecoveryUtc > RecoveryCounterResetWindow)
                {
                    _sourceRecoveryCount = 0;
                }

                if (_sourceRecoveryCount < MaxConsecutiveSourceRecoveries && IsDeviceActiveSafe(sourceId))
                {
                    _sourceRecoveryCount++;
                    _lastSourceRecoveryUtc = now;
                    CleanupCaptureAndPipelinesLocked();
                    recovered = StartCaptureAndPipelinesLocked(sourceId, out statusMessage);
                }
            }

            if (recovered)
            {
                RoutingStateChanged?.Invoke(true, statusMessage);
                ScheduleDebouncedDevicesChanged();
                return;
            }

            StopRouting($"Source capture interrupted: {e.Exception.Message}");
            ScheduleDebouncedDevicesChanged();
        });
    }

    private void OnPipelineFaulted(string deviceId, Exception ex)
    {
        if (_disposed)
        {
            return;
        }

        long failedGeneration;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            failedGeneration = _routingGeneration;
            RemovePipelineLocked(deviceId);
        }

        _ = Task.Run(async () =>
        {
            if (_disposed)
            {
                return;
            }

            // Wait briefly and retry automatically if the device is still Active
            // (handles transient Bluetooth wireless dropouts / stream invalidations).
            await Task.Delay(TransientRecoveryDelayMs).ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            bool recovered = false;
            string? status = null;

            lock (_stateLock)
            {
                if (_disposed || !_isRouting || _routingGeneration != failedGeneration)
                {
                    return;
                }

                if (_desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings settings) &&
                    !string.Equals(deviceId, _sourceDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    IsDeviceActiveSafe(deviceId))
                {
                    DateTime now = DateTime.UtcNow;
                    int attempts = 0;
                    if (_outputRecoveryCounts.TryGetValue(deviceId, out var prev) &&
                        now - prev.LastAttemptUtc <= RecoveryCounterResetWindow)
                    {
                        attempts = prev.Count;
                    }

                    if (attempts < MaxConsecutiveOutputRecoveries)
                    {
                        _outputRecoveryCounts[deviceId] = (attempts + 1, now);
                        recovered = TryStartOutputPipelineLocked(deviceId, settings);
                    }
                }

                if (_isRouting)
                {
                    status = BuildActiveStatusMessageLocked();
                }
            }

            if (!recovered)
            {
                OutputDeviceError?.Invoke(deviceId, $"Disconnected or stopped: {ex.Message}");
            }

            if (status is not null)
            {
                RoutingStateChanged?.Invoke(true, status);
            }

            ScheduleDebouncedDevicesChanged();
        });
    }

    private bool IsDeviceActiveSafe(string deviceId)
    {
        try
        {
            using MMDevice device = _deviceEnumerator.GetDevice(deviceId);
            return device.State == DeviceState.Active;
        }
        catch
        {
            return false;
        }
    }

    private void OnDeviceTopologyChanged(string deviceId)
    {
        // Always marshal off the Core Audio COM notification thread and debounce bursts.
        ScheduleDebouncedDevicesChanged();
    }

    private void OnDeviceRemoved(string deviceId)
    {
        if (_disposed)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ => HandleDeviceUnavailable(deviceId));
    }

    private void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (_disposed)
        {
            return;
        }

        if (newState != DeviceState.Active)
        {
            ThreadPool.QueueUserWorkItem(_ => HandleDeviceUnavailable(deviceId));
        }
        else
        {
            // If a previously selected secondary device (e.g., Bluetooth headphones) just reconnected,
            // seamlessly re-attach its output pipeline once the driver settles.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TransientRecoveryDelayMs).ConfigureAwait(false);
                if (_disposed)
                {
                    return;
                }

                string? updatedStatus = null;
                lock (_stateLock)
                {
                    if (!_disposed &&
                        _isRouting &&
                        !_pipelines.ContainsKey(deviceId) &&
                        !string.Equals(deviceId, _sourceDeviceId, StringComparison.OrdinalIgnoreCase) &&
                        _desiredOutputs.TryGetValue(deviceId, out OutputDeviceSettings settings) &&
                        IsDeviceActiveSafe(deviceId))
                    {
                        _outputRecoveryCounts.Remove(deviceId);
                        if (TryStartOutputPipelineLocked(deviceId, settings))
                        {
                            updatedStatus = BuildActiveStatusMessageLocked();
                        }
                    }
                }

                if (updatedStatus is not null && !_disposed)
                {
                    RoutingStateChanged?.Invoke(true, updatedStatus);
                }

                // Notify listeners if a Bluetooth playback device just became active (for Auto-Trigger).
                try
                {
                    using MMDevice dev = _deviceEnumerator.GetDevice(deviceId);
                    if (dev.State == DeviceState.Active &&
                        DetectDeviceType(dev, dev.FriendlyName) == AudioDeviceType.Bluetooth)
                    {
                        BluetoothDeviceActivated?.Invoke(deviceId);
                    }
                }
                catch
                {
                }
            });

            ScheduleDebouncedDevicesChanged();
        }
    }

    private void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (_disposed || flow != DataFlow.Render || role != Role.Multimedia)
        {
            return;
        }

        ScheduleDebouncedDevicesChanged();
    }

    private void ScheduleDebouncedDevicesChanged()
    {
        if (_disposed)
        {
            return;
        }

        lock (_debounceLock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                _deviceChangeDebounceTimer.Change(DeviceNotificationDebounceMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void OnDeviceChangeDebounceElapsed(object? state)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            DevicesChanged?.Invoke();
        }
        catch (Exception)
        {
            // Never let notification subscriber errors escape timer thread.
        }
    }

    private void HandleDeviceUnavailable(string deviceId)
    {
        if (_disposed)
        {
            return;
        }

        bool sourceLost = false;
        bool outputRemoved = false;
        string? updatedStatus = null;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_isRouting && string.Equals(_sourceDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                CleanupCaptureAndPipelinesLocked();
                sourceLost = true;
            }
            else if (_pipelines.ContainsKey(deviceId))
            {
                RemovePipelineLocked(deviceId);
                outputRemoved = true;
                if (_isRouting)
                {
                    updatedStatus = BuildActiveStatusMessageLocked();
                }
            }
        }

        if (_disposed)
        {
            return;
        }

        if (sourceLost)
        {
            RoutingStateChanged?.Invoke(false, "Source device disconnected – routing stopped");
        }
        else if (outputRemoved && updatedStatus is not null)
        {
            RoutingStateChanged?.Invoke(true, updatedStatus);
        }

        ScheduleDebouncedDevicesChanged();
    }

    internal static AudioDeviceType DetectDeviceType(MMDevice device, string friendlyName)
    {
        string? deviceInterfaceName = null;
        try
        {
            deviceInterfaceName = device.DeviceFriendlyName;
        }
        catch
        {
            // Optional property.
        }

        try
        {
            if (device.Properties.Contains(PkeyDeviceEnumeratorName))
            {
                string? enumeratorName = device.Properties[PkeyDeviceEnumeratorName].Value?.ToString();
                if (!string.IsNullOrEmpty(enumeratorName) &&
                    (enumeratorName.StartsWith("BTH", StringComparison.OrdinalIgnoreCase) ||
                     enumeratorName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)))
                {
                    return AudioDeviceType.Bluetooth;
                }
            }
        }
        catch
        {
            // Fall back to name heuristics below.
        }

        return InferDeviceType(friendlyName, deviceInterfaceName);
    }

    internal static AudioDeviceType InferDeviceType(string friendlyName, string? deviceInterfaceName)
    {
        string combined = $"{friendlyName} {deviceInterfaceName}".ToLowerInvariant();

        if (combined.Contains("vb-audio") || combined.Contains("cable") || combined.Contains("virtual") || combined.Contains("voicemeeter"))
        {
            return AudioDeviceType.Virtual;
        }

        if (combined.Contains("bluetooth") || combined.Contains("airpods") || combined.Contains("buds") ||
            combined.Contains("hands-free") || combined.Contains("bth") || combined.Contains("wh-1000") ||
            combined.Contains("wf-1000") || combined.Contains("bose") || combined.Contains("jbl") ||
            combined.Contains("soundcore") || combined.Contains("freebuds"))
        {
            return AudioDeviceType.Bluetooth;
        }

        if (combined.Contains("headphone") || combined.Contains("headset") || combined.Contains("earphone") ||
            combined.Contains("earbud") || combined.Contains("earpod") || combined.Contains("kulaklık") ||
            combined.Contains("kulaklik") || combined.Contains("in-ear") || combined.Contains("hyperx") ||
            combined.Contains("arctis"))
        {
            return AudioDeviceType.Headphones;
        }

        if (combined.Contains("hdmi") || combined.Contains("displayport") || combined.Contains("monitor") ||
            combined.Contains("nvidia high definition") || combined.Contains("amd high definition") ||
            combined.Contains("intel(r) display"))
        {
            return AudioDeviceType.Monitor;
        }

        return AudioDeviceType.Speakers;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        _disposed = true;

        // 1. Stop debounced notifications first.
        lock (_debounceLock)
        {
            try
            {
                _deviceChangeDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _deviceChangeDebounceTimer.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception)
            {
            }
        }

        // 2. Unregister IMMNotificationClient before stopping capture/outputs.
        _notificationClient.DeviceAdded -= OnDeviceTopologyChanged;
        _notificationClient.DeviceRemoved -= OnDeviceRemoved;
        _notificationClient.DeviceStateChanged -= OnDeviceStateChanged;
        _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged;

        try
        {
            _deviceEnumerator.UnregisterEndpointNotificationCallback(_notificationClient);
        }
        catch (COMException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception)
        {
            // Ignore COM cleanup errors during exit or when Audiosrv has already stopped.
        }

        // 3. Stop/dispose LowLatencyLoopbackCapture, keep-alive, timer scope, and all WasapiOut pipelines.
        bool lockTaken = false;
        try
        {
            Monitor.TryEnter(_stateLock, TimeSpan.FromMilliseconds(250), ref lockTaken);
            if (lockTaken)
            {
                CleanupCaptureAndPipelinesLocked();
            }
            else
            {
                // Best-effort non-blocking cleanup if another thread is blocked inside COM during shutdown.
                OutputStreamPipeline[] snapshot = _pipelineSnapshot;
                _pipelineSnapshot = Array.Empty<OutputStreamPipeline>();
                foreach (OutputStreamPipeline pipeline in snapshot)
                {
                    try
                    {
                        pipeline.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                }

                try
                {
                    _keepAliveStream?.Dispose();
                }
                catch
                {
                }

                try
                {
                    _timerScope?.Dispose();
                }
                catch
                {
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            if (lockTaken)
            {
                Monitor.Exit(_stateLock);
            }
        }

        // 4. Dispose MMDeviceEnumerator defensively.
        try
        {
            _deviceEnumerator.Dispose();
        }
        catch (COMException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception)
        {
            // Ignore COM cleanup errors during exit.
        }
    }
}
