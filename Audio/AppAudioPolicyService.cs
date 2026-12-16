using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Manages per-application default audio output routing on Windows 10 (1803+) and Windows 11
/// using the WinRT <c>Windows.Media.Internal.AudioPolicyConfig</c> activation factory
/// (<c>IAudioPolicyConfigFactory</c>).
/// </summary>
public sealed class AppAudioPolicyService : IDisposable
{
    private const string RuntimeClassName = "Windows.Media.Internal.AudioPolicyConfig";
    private const string DevInterfaceAudioRender = "{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const string EndpointPrefix = @"\\?\SWD#MMDEVAPI#";

    // Windows 11 / 21H2+ IID followed by Windows 10 downlevel IID.
    private static readonly Guid IidWin11 = new("AB3D4648-E242-459F-B02F-541C70306324");
    private static readonly Guid IidWin10 = new("2A59116D-6C4F-45E0-A74F-707E3FEF9258");

    // VTable slot offsets: IUnknown (3) + IInspectable (3) = 6 base slots.
    // Windows 11 (21H2+) has 19 placeholder methods before SetPersistedDefaultAudioEndpoint (slot 25).
    // Windows 10 (downlevel) has 20 placeholder methods before SetPersistedDefaultAudioEndpoint (slot 26).
    private const int BaseInspectableSlots = 6;
    private const int Win11SetSlot = BaseInspectableSlots + 19;  // 25
    private const int Win10SetSlot = BaseInspectableSlots + 20;  // 26

    private readonly object _comLock = new();
    private IntPtr _factoryPtr;
    private SetPersistedEndpointDelegate? _setPersistedEndpoint;
    private GetPersistedEndpointDelegate? _getPersistedEndpoint;
    private ClearAllPersistedEndpointsDelegate? _clearAllPersistedEndpoints;
    private bool _disposed;

    public bool IsSupported { get; private set; }

    public string? UnavailableReason { get; private set; }

    public AppAudioPolicyService()
    {
        InitializeFactory();
    }

    private void InitializeFactory()
    {
        IntPtr classHString = IntPtr.Zero;
        try
        {
            int hrStr = WindowsCreateString(RuntimeClassName, RuntimeClassName.Length, out classHString);
            if (hrStr != 0 || classHString == IntPtr.Zero)
            {
                UnavailableReason = $"Unable to initialize WinRT string (0x{hrStr:X8}).";
                return;
            }

            int setSlot;
            Guid iid = IidWin11;
            int hr = RoGetActivationFactory(classHString, ref iid, out IntPtr ptr);
            if (hr == 0 && ptr != IntPtr.Zero)
            {
                setSlot = Win11SetSlot;
            }
            else
            {
                iid = IidWin10;
                hr = RoGetActivationFactory(classHString, ref iid, out ptr);
                setSlot = Win10SetSlot;
            }

            if (hr != 0 || ptr == IntPtr.Zero)
            {
                UnavailableReason = $"Windows per-app audio policy interface unavailable (0x{hr:X8}).";
                return;
            }

            _factoryPtr = ptr;
            IntPtr vtable = Marshal.ReadIntPtr(_factoryPtr);
            if (vtable == IntPtr.Zero)
            {
                UnavailableReason = "Windows audio policy vtable unavailable.";
                ReleaseFactory();
                return;
            }

            IntPtr fnSet = Marshal.ReadIntPtr(vtable, setSlot * IntPtr.Size);
            IntPtr fnGet = Marshal.ReadIntPtr(vtable, (setSlot + 1) * IntPtr.Size);
            IntPtr fnClear = Marshal.ReadIntPtr(vtable, (setSlot + 2) * IntPtr.Size);
            if (fnSet == IntPtr.Zero || fnGet == IntPtr.Zero || fnClear == IntPtr.Zero)
            {
                UnavailableReason = "Windows audio policy entry points unavailable on this OS build.";
                ReleaseFactory();
                return;
            }

            _setPersistedEndpoint = Marshal.GetDelegateForFunctionPointer<SetPersistedEndpointDelegate>(fnSet);
            _getPersistedEndpoint = Marshal.GetDelegateForFunctionPointer<GetPersistedEndpointDelegate>(fnGet);
            _clearAllPersistedEndpoints = Marshal.GetDelegateForFunctionPointer<ClearAllPersistedEndpointsDelegate>(fnClear);

            IsSupported = true;
        }
        catch (Exception ex)
        {
            UnavailableReason = $"Per-app audio routing initialization failed: {ex.Message}";
            ReleaseFactory();
        }
        finally
        {
            if (classHString != IntPtr.Zero)
            {
                _ = WindowsDeleteString(classHString);
            }
        }
    }

    /// <summary>
    /// Gets the persisted playback device ID (matching <see cref="MMDevice.ID"/>) for a process,
    /// or <c>null</c> if the app uses the Windows System Default device.
    /// </summary>
    public string? GetPersistedPlaybackDeviceId(uint processId)
    {
        if (!IsSupported || processId == 0)
        {
            return null;
        }

        lock (_comLock)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero || _getPersistedEndpoint is null)
            {
                return null;
            }

            string? raw = TryGetRawEndpointLocked(processId, Role.Multimedia)
                ?? TryGetRawEndpointLocked(processId, Role.Console);

            return ExtractMmDeviceId(raw);
        }
    }

    /// <summary>
    /// Sets the persisted playback device for a process (both Console and Multimedia roles).
    /// Pass <c>null</c> or empty string to reset the app back to System Default.
    /// </summary>
    public bool TrySetPersistedPlaybackDevice(uint processId, string? mmDeviceId, out string? errorMessage)
    {
        errorMessage = null;

        if (!IsSupported)
        {
            errorMessage = UnavailableReason ?? "Per-app audio routing is not supported on this version of Windows.";
            return false;
        }

        if (processId == 0)
        {
            errorMessage = "Cannot route system idle process.";
            return false;
        }

        lock (_comLock)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero || _setPersistedEndpoint is null)
            {
                errorMessage = "Audio policy service is no longer active.";
                return false;
            }

            IntPtr deviceHString = IntPtr.Zero;
            try
            {
                if (!string.IsNullOrWhiteSpace(mmDeviceId))
                {
                    string formatted = FormatSwdEndpointId(mmDeviceId);
                    int hrStr = WindowsCreateString(formatted, formatted.Length, out deviceHString);
                    if (hrStr != 0)
                    {
                        errorMessage = $"Failed to create endpoint string (0x{hrStr:X8}).";
                        return false;
                    }
                }

                int hrConsole = _setPersistedEndpoint(_factoryPtr, processId, DataFlow.Render, Role.Console, deviceHString);
                int hrMultimedia = _setPersistedEndpoint(_factoryPtr, processId, DataFlow.Render, Role.Multimedia, deviceHString);

                if (hrConsole == 0 && hrMultimedia == 0)
                {
                    return true;
                }

                int failingHr = hrMultimedia != 0 ? hrMultimedia : hrConsole;
                errorMessage = failingHr == unchecked((int)0x80070005)
                    ? "Windows denied access to modify this protected process."
                    : $"Could not assign output device (HRESULT 0x{failingHr:X8}).";
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = $"Error assigning output device: {ex.Message}";
                return false;
            }
            finally
            {
                if (deviceHString != IntPtr.Zero)
                {
                    _ = WindowsDeleteString(deviceHString);
                }
            }
        }
    }

    /// <summary>
    /// Clears all persisted per-application default audio endpoints across Windows.
    /// </summary>
    public bool TryClearAllPersistedEndpoints(out string? errorMessage)
    {
        errorMessage = null;

        if (!IsSupported)
        {
            errorMessage = UnavailableReason ?? "Per-app audio routing is not supported on this version of Windows.";
            return false;
        }

        lock (_comLock)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero || _clearAllPersistedEndpoints is null)
            {
                errorMessage = "Audio policy service is no longer active.";
                return false;
            }

            try
            {
                int hr = _clearAllPersistedEndpoints(_factoryPtr);
                if (hr == 0)
                {
                    return true;
                }

                errorMessage = $"Failed to reset persisted app routes (HRESULT 0x{hr:X8}).";
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = $"Error resetting persisted app routes: {ex.Message}";
                return false;
            }
        }
    }

    private string? TryGetRawEndpointLocked(uint processId, Role role)
    {
        if (_getPersistedEndpoint is null)
        {
            return null;
        }

        IntPtr hstring = IntPtr.Zero;
        try
        {
            int hr = _getPersistedEndpoint(_factoryPtr, processId, DataFlow.Render, role, out hstring);
            if (hr != 0 || hstring == IntPtr.Zero)
            {
                return null;
            }

            IntPtr rawBuffer = WindowsGetStringRawBuffer(hstring, out uint length);
            if (rawBuffer == IntPtr.Zero || length == 0)
            {
                return null;
            }

            return Marshal.PtrToStringUni(rawBuffer, (int)length);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hstring != IntPtr.Zero)
            {
                _ = WindowsDeleteString(hstring);
            }
        }
    }

    private static string FormatSwdEndpointId(string mmDeviceId)
    {
        if (mmDeviceId.StartsWith(EndpointPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return mmDeviceId;
        }

        return $"{EndpointPrefix}{mmDeviceId}#{DevInterfaceAudioRender}";
    }

    /// <summary>
    /// Inspects Windows persisted per-application playback overrides
    /// (<c>HKCU\Software\Microsoft\Multimedia\Audio\DefaultEndpoint</c>) and returns the
    /// distinct friendly names of applications pinned to a playback device different from
    /// <paramref name="targetSourceDeviceId"/>.
    /// </summary>
    public IReadOnlyList<string> GetAppsPinnedToOtherDevices(string? targetSourceDeviceId)
    {
        if (string.IsNullOrWhiteSpace(targetSourceDeviceId))
        {
            return Array.Empty<string>();
        }

        var conflictingApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using RegistryKey? root = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Multimedia\Audio\DefaultEndpoint",
                writable: false);
            if (root is null)
            {
                return Array.Empty<string>();
            }

            foreach (string subKeyName in root.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? appKey = root.OpenSubKey(subKeyName, writable: false);
                    if (appKey is null)
                    {
                        continue;
                    }

                    // Render endpoint overrides: 000_000 = Console/Render, 001_000 = Multimedia/Render.
                    string? rawEndpoint = appKey.GetValue("001_000") as string
                        ?? appKey.GetValue("000_000") as string;

                    string? pinnedDeviceId = ExtractMmDeviceId(rawEndpoint);
                    if (string.IsNullOrWhiteSpace(pinnedDeviceId))
                    {
                        continue;
                    }

                    if (!string.Equals(pinnedDeviceId, targetSourceDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        string? rawAppId = appKey.GetValue(null) as string;
                        string friendly = FormatRegistryAppName(rawAppId);
                        if (!string.IsNullOrWhiteSpace(friendly))
                        {
                            conflictingApps.Add(friendly);
                        }
                    }
                }
                catch
                {
                    // Skip unreadable registry subkeys.
                }
            }
        }
        catch
        {
            // Registry query is best-effort.
        }

        var result = conflictingApps.ToList();
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    private static string FormatRegistryAppName(string? rawAppId)
    {
        if (string.IsNullOrWhiteSpace(rawAppId))
        {
            return string.Empty;
        }

        string trimmed = rawAppId.Trim();
        int bangIndex = trimmed.IndexOf('!');
        if (bangIndex >= 0 && bangIndex + 1 < trimmed.Length)
        {
            trimmed = trimmed[(bangIndex + 1)..];
        }

        int slashIndex = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        if (slashIndex >= 0 && slashIndex + 1 < trimmed.Length)
        {
            trimmed = trimmed[(slashIndex + 1)..];
        }

        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = Path.GetFileNameWithoutExtension(trimmed);
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        return char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
    }

    internal static string? ExtractMmDeviceId(string? swdId)
    {
        if (string.IsNullOrWhiteSpace(swdId))
        {
            return null;
        }

        int prefixIndex = swdId.IndexOf("MMDEVAPI#", StringComparison.OrdinalIgnoreCase);
        if (prefixIndex < 0)
        {
            return swdId;
        }

        int start = prefixIndex + "MMDEVAPI#".Length;
        int end = swdId.IndexOf('#', start);
        if (end <= start)
        {
            return swdId[start..];
        }

        return swdId[start..end];
    }

    private void ReleaseFactory()
    {
        if (_factoryPtr != IntPtr.Zero)
        {
            IntPtr ptr = _factoryPtr;
            _factoryPtr = IntPtr.Zero;
            try
            {
                Marshal.Release(ptr);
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

        _setPersistedEndpoint = null;
        _getPersistedEndpoint = null;
        _clearAllPersistedEndpoints = null;
        IsSupported = false;
    }

    public void Dispose()
    {
        lock (_comLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseFactory();
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetPersistedEndpointDelegate(
        IntPtr thisPtr,
        uint processId,
        DataFlow flow,
        Role role,
        IntPtr deviceIdHString);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPersistedEndpointDelegate(
        IntPtr thisPtr,
        uint processId,
        DataFlow flow,
        Role role,
        out IntPtr deviceIdHString);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ClearAllPersistedEndpointsDelegate(IntPtr thisPtr);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId,
        ref Guid iid,
        out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(
        string sourceString,
        int length,
        out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
