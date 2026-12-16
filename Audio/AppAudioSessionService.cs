using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MultiAudioRouter.Audio;

public sealed class AppAudioSessionSnapshot
{
    public required uint ProcessId { get; init; }
    public required string AppName { get; init; }
    public required string ProcessName { get; init; }
    public required ImageSource? Icon { get; init; }
    public required float Volume { get; init; }
    public required bool IsMuted { get; init; }
    public required bool IsPlaying { get; init; }
    public required string? PersistedDeviceId { get; init; }
}

/// <summary>
/// Discovers active per-application audio sessions across all Windows playback devices,
/// groups sessions by Process ID, extracts app icons, and applies live SimpleAudioVolume changes.
/// </summary>
public sealed class AppAudioSessionService : IDisposable
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly object _enumeratorLock = new();
    private readonly MMDeviceEnumerator _deviceEnumerator = new();
    private readonly AppAudioPolicyService _policyService;
    private readonly ConcurrentDictionary<string, ImageSource?> _iconByPathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<uint, ImageSource?> _iconByPidCache = new();
    private readonly ConcurrentDictionary<string, string?> _friendlyNameByPathCache = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    public AppAudioSessionService(AppAudioPolicyService policyService)
    {
        _policyService = policyService ?? throw new ArgumentNullException(nameof(policyService));
    }

    public IReadOnlyList<AppAudioSessionSnapshot> GetActiveAppSessions()
    {
        if (_disposed)
        {
            return Array.Empty<AppAudioSessionSnapshot>();
        }

        var grouped = new Dictionary<uint, SessionAccumulator>();

        try
        {
            lock (_enumeratorLock)
            {
                if (_disposed)
                {
                    return Array.Empty<AppAudioSessionSnapshot>();
                }

                MMDeviceCollection devices = _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                foreach (MMDevice device in devices)
                {
                    try
                    {
                        SessionCollection sessions = device.AudioSessionManager.Sessions;
                        int count = sessions.Count;

                        for (int i = 0; i < count; i++)
                        {
                            AudioSessionControl? session = null;
                            try
                            {
                                session = sessions[i];
                                if (session.State == AudioSessionState.AudioSessionStateExpired)
                                {
                                    continue;
                                }

                                if (session.IsSystemSoundsSession)
                                {
                                    continue;
                                }

                                uint pid = session.GetProcessID;
                                if (pid == 0 || pid == (uint)Environment.ProcessId)
                                {
                                    continue;
                                }

                                bool isActive = session.State == AudioSessionState.AudioSessionStateActive;
                                float volume = Math.Clamp(session.SimpleAudioVolume.Volume, 0f, 1f);
                                bool isMuted = session.SimpleAudioVolume.Mute;

                                if (!grouped.TryGetValue(pid, out SessionAccumulator? acc))
                                {
                                    acc = new SessionAccumulator(pid, session.DisplayName, volume, isMuted, isActive);
                                    grouped[pid] = acc;
                                }
                                else
                                {
                                    // Prefer active session state/volume if an app has multiple sessions.
                                    if (isActive && !acc.IsPlaying)
                                    {
                                        acc.IsPlaying = true;
                                        acc.Volume = volume;
                                        acc.IsMuted = isMuted;
                                    }
                                }
                            }
                            catch
                            {
                                // Session may have expired mid-enumeration.
                            }
                            finally
                            {
                                session?.Dispose();
                            }
                        }
                    }
                    catch
                    {
                        // Skip transitional devices.
                    }
                    finally
                    {
                        device.Dispose();
                    }
                }
            }
        }
        catch
        {
            // Return whatever sessions were collected.
        }

        var results = new List<AppAudioSessionSnapshot>(grouped.Count);
        foreach (SessionAccumulator acc in grouped.Values)
        {
            if (_disposed)
            {
                break;
            }

            (string friendlyName, string processName, string? exePath) = ResolveProcessInfo(acc.ProcessId, acc.SessionDisplayName);
            ImageSource? icon = GetOrExtractIcon(acc.ProcessId, exePath);
            string? persistedDeviceId = _policyService.GetPersistedPlaybackDeviceId(acc.ProcessId);

            results.Add(new AppAudioSessionSnapshot
            {
                ProcessId = acc.ProcessId,
                AppName = friendlyName,
                ProcessName = processName,
                Icon = icon,
                Volume = acc.Volume,
                IsMuted = acc.IsMuted,
                IsPlaying = acc.IsPlaying,
                PersistedDeviceId = persistedDeviceId
            });
        }

        results.Sort((a, b) =>
        {
            int activeCompare = b.IsPlaying.CompareTo(a.IsPlaying);
            return activeCompare != 0
                ? activeCompare
                : string.Compare(a.AppName, b.AppName, StringComparison.OrdinalIgnoreCase);
        });

        return results;
    }

    public void SetProcessVolume(uint processId, float volume)
    {
        float clamped = Math.Clamp(volume, 0f, 1f);
        ForEachProcessSession(processId, session => session.SimpleAudioVolume.Volume = clamped);
    }

    public void SetProcessMute(uint processId, bool isMuted)
    {
        ForEachProcessSession(processId, session => session.SimpleAudioVolume.Mute = isMuted);
    }

    private void ForEachProcessSession(uint processId, Action<AudioSessionControl> action)
    {
        if (_disposed || processId == 0)
        {
            return;
        }

        try
        {
            lock (_enumeratorLock)
            {
                if (_disposed)
                {
                    return;
                }

                MMDeviceCollection devices = _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                foreach (MMDevice device in devices)
                {
                    try
                    {
                        SessionCollection sessions = device.AudioSessionManager.Sessions;
                        int count = sessions.Count;
                        for (int i = 0; i < count; i++)
                        {
                            AudioSessionControl? session = null;
                            try
                            {
                                session = sessions[i];
                                if (session.GetProcessID == processId && session.State != AudioSessionState.AudioSessionStateExpired)
                                {
                                    action(session);
                                }
                            }
                            catch
                            {
                                // Ignore individual expired sessions.
                            }
                            finally
                            {
                                session?.Dispose();
                            }
                        }
                    }
                    catch
                    {
                        // Skip unavailable devices.
                    }
                    finally
                    {
                        device.Dispose();
                    }
                }
            }
        }
        catch
        {
            // Ignore enumeration failure.
        }
    }

    private (string FriendlyName, string ProcessName, string? ExePath) ResolveProcessInfo(uint pid, string? sessionDisplayName)
    {
        string? exePath = TryGetProcessExecutablePath(pid);
        string processName = $"PID {pid}";
        string? friendlyName = null;

        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            processName = proc.ProcessName;

            if (string.IsNullOrWhiteSpace(exePath))
            {
                try
                {
                    exePath = proc.MainModule?.FileName;
                }
                catch
                {
                    // Access denied for elevated/protected processes.
                }
            }
        }
        catch
        {
            // Process may have exited.
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            friendlyName = _friendlyNameByPathCache.GetOrAdd(exePath, static path =>
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                try
                {
                    FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                    if (!string.IsNullOrWhiteSpace(info.FileDescription))
                    {
                        return info.FileDescription.Trim();
                    }

                    if (!string.IsNullOrWhiteSpace(info.ProductName))
                    {
                        return info.ProductName.Trim();
                    }
                }
                catch
                {
                    // Ignore metadata read errors.
                }

                return null;
            });
        }

        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            if (!string.IsNullOrWhiteSpace(sessionDisplayName) && !sessionDisplayName.StartsWith('@'))
            {
                friendlyName = sessionDisplayName.Trim();
            }
            else
            {
                friendlyName = FormatProcessName(processName);
            }
        }

        return (friendlyName, processName, exePath);
    }

    private static string FormatProcessName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return "Unknown App";
        }

        return char.ToUpperInvariant(processName[0]) + processName[1..];
    }

    private ImageSource? GetOrExtractIcon(uint processId, string? exePath)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            ImageSource? icon = _iconByPathCache.GetOrAdd(exePath, ExtractFrozenIcon);
            _iconByPidCache[processId] = icon;
            return icon;
        }

        if (_iconByPidCache.TryGetValue(processId, out ImageSource? cachedByPid))
        {
            return cachedByPid;
        }

        _iconByPidCache[processId] = null;
        return null;
    }

    private static ImageSource? ExtractFrozenIcon(string exePath)
    {
        if (!File.Exists(exePath))
        {
            return null;
        }

        try
        {
            using Icon? icon = Icon.ExtractAssociatedIcon(exePath);
            if (icon is not null)
            {
                BitmapSource bitmap = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return bitmap;
            }
        }
        catch
        {
            // Ignore icon extraction errors.
        }

        return null;
    }

    private static string? TryGetProcessExecutablePath(uint pid)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageName(handle, 0, sb, ref size) && size > 0)
            {
                return sb.ToString();
            }

            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        bool lockTaken = false;
        try
        {
            Monitor.TryEnter(_enumeratorLock, TimeSpan.FromMilliseconds(200), ref lockTaken);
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
        }
        finally
        {
            if (lockTaken)
            {
                Monitor.Exit(_enumeratorLock);
            }
        }
    }

    private sealed class SessionAccumulator
    {
        public SessionAccumulator(uint pid, string? displayName, float volume, bool isMuted, bool isPlaying)
        {
            ProcessId = pid;
            SessionDisplayName = displayName;
            Volume = volume;
            IsMuted = isMuted;
            IsPlaying = isPlaying;
        }

        public uint ProcessId { get; }
        public string? SessionDisplayName { get; }
        public float Volume { get; set; }
        public bool IsMuted { get; set; }
        public bool IsPlaying { get; set; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
