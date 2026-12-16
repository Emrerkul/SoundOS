using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Wraps the Windows Core Audio <c>IPolicyConfig</c> COM interface to switch the
/// system default playback device programmatically for Console and Multimedia roles.
/// </summary>
public static class AudioPolicyConfig
{
    public static bool TrySetDefaultPlaybackDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        IPolicyConfig? policyConfig = null;
        try
        {
            policyConfig = (IPolicyConfig)new PolicyConfigClient();
            int hrConsole = policyConfig.SetDefaultEndpoint(deviceId, Role.Console);
            int hrMultimedia = policyConfig.SetDefaultEndpoint(deviceId, Role.Multimedia);
            // Also update Communications playback role so voice/chat apps (Discord, Teams, etc.)
            // follow the selected multi-output source instead of remaining stranded on an older endpoint.
            _ = policyConfig.SetDefaultEndpoint(deviceId, Role.Communications);
            return hrConsole == 0 && hrMultimedia == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (policyConfig is not null && Marshal.IsComObject(policyConfig))
            {
                Marshal.ReleaseComObject(policyConfig);
            }
        }
    }

    [ComImport]
    [Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient
    {
    }

    [ComImport]
    [Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig]
        int GetMixFormat(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            IntPtr ppFormat);

        [PreserveSig]
        int GetDeviceFormat(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            [MarshalAs(UnmanagedType.Bool)] bool bDefault,
            IntPtr ppFormat);

        [PreserveSig]
        int ResetDeviceFormat(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);

        [PreserveSig]
        int SetDeviceFormat(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            IntPtr pEndpointFormat,
            IntPtr mixFormat);

        [PreserveSig]
        int GetProcessingPeriod(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            [MarshalAs(UnmanagedType.Bool)] bool bDefault,
            IntPtr pmftDefaultPeriod,
            IntPtr pmftMinimumPeriod);

        [PreserveSig]
        int SetProcessingPeriod(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            IntPtr pmftPeriod);

        [PreserveSig]
        int GetShareMode(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            IntPtr pMode);

        [PreserveSig]
        int SetShareMode(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            IntPtr mode);

        [PreserveSig]
        int GetPropertyValue(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            [MarshalAs(UnmanagedType.Bool)] bool bFxStore,
            IntPtr key,
            IntPtr pv);

        [PreserveSig]
        int SetPropertyValue(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName,
            [MarshalAs(UnmanagedType.Bool)] bool bFxStore,
            IntPtr key,
            IntPtr pv);

        [PreserveSig]
        int SetDefaultEndpoint(
            [MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId,
            Role eRole);

        [PreserveSig]
        int SetEndpointVisibility(
            [MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId,
            [MarshalAs(UnmanagedType.Bool)] bool bVisible);
    }
}
