using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NAudio.Wave;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Captures audio strictly from a single Windows application (process tree) using the native
/// Windows 10 (Build 20348+) / Windows 11 WASAPI Process Loopback API (<c>ActivateAudioInterfaceAsync</c>
/// with <c>VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK</c>).
/// Follows Microsoft's official ApplicationLoopback SDK pattern (Event-driven shared loopback,
/// explicit WAVEFORMATEX, MTA activation).
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    private const string VirtualAudioDeviceProcessLoopback = @"VAD\Process_Loopback";
    private const int AudioClientActivationTypeProcessLoopback = 1;
    private const uint ProcessLoopbackModeIncludeTargetProcessTree = 0;
    private const ushort VtBlob = 65;

    private const uint AudclntStreamflagsLoopback = 0x00020000;
    private const uint AudclntStreamflagsEventCallback = 0x00040000;
    private const int AudclntSharemodeShared = 0;
    private const int AudclntBufferFlagsSilent = 0x2;

    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    private readonly uint _targetProcessId;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _captureThread;
    private volatile bool _isRecording;
    private volatile bool _disposed;

    public ProcessLoopbackCapture(uint targetProcessId, int bufferMilliseconds = 24)
    {
        if (targetProcessId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetProcessId));
        }

        _targetProcessId = targetProcessId;
        // Process Loopback requires an explicit PCM/float format; 48 kHz Stereo IEEE Float matches Windows' mixer.
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    }

    public static bool IsSupported =>
        Environment.OSVersion.Platform == PlatformID.Win32NT &&
        (Environment.OSVersion.Version.Major > 10 ||
         (Environment.OSVersion.Version.Major == 10 && Environment.OSVersion.Version.Build >= 20348));

    public WaveFormat WaveFormat { get; }

    public uint TargetProcessId => _targetProcessId;

    public event EventHandler<WaveInEventArgs>? DataAvailable;

    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ProcessLoopbackCapture));
        }

        if (!IsSupported)
        {
            throw new PlatformNotSupportedException("Per-app multi-output capture requires Windows 10 (Build 20348+) or Windows 11.");
        }

        if (_isRecording)
        {
            return;
        }

        // Activate and run on a dedicated MTA thread (required for reliable ActivateAudioInterfaceAsync COM callbacks).
        Exception? initError = null;
        using var initReady = new ManualResetEventSlim(false);

        _isRecording = true;
        _captureThread = new Thread(() => CaptureThreadMain(initReady, ex => initError = ex))
        {
            IsBackground = true,
            Name = $"SoundOS-AppLoopback-{_targetProcessId}",
            Priority = ThreadPriority.AboveNormal
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();

        initReady.Wait(TimeSpan.FromSeconds(4));
        if (initError is not null)
        {
            _isRecording = false;
            throw initError;
        }
    }

    public void StopRecording()
    {
        if (!_isRecording)
        {
            return;
        }

        _isRecording = false;
        try { _cts.Cancel(); } catch { }
    }

    private void CaptureThreadMain(ManualResetEventSlim initReady, Action<Exception> setInitError)
    {
        IAudioClientNative? audioClient = null;
        IAudioCaptureClientNative? captureClient = null;
        EventWaitHandle? sampleReadyEvent = null;
        Exception? fatalError = null;

        try
        {
            sampleReadyEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            (audioClient, captureClient) = ActivateAndInitializeClient(sampleReadyEvent.SafeWaitHandle);
            initReady.Set();

            int bytesPerFrame = WaveFormat.BlockAlign;
            byte[] buffer = new byte[WaveFormat.AverageBytesPerSecond / 10];
            WaitHandle[] waitHandles = { sampleReadyEvent, _cts.Token.WaitHandle };

            while (_isRecording && !_cts.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(waitHandles, 50);
                if (signaled == 1 || !_isRecording || _cts.IsCancellationRequested)
                {
                    break;
                }

                // Drain all ready packets (both event-triggered and periodic fallback poll).
                while (_isRecording && !_cts.IsCancellationRequested)
                {
                    int hr = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hr < 0)
                    {
                        Marshal.ThrowExceptionForHR(hr);
                    }

                    if (packetFrames == 0)
                    {
                        break;
                    }

                    hr = captureClient.GetBuffer(
                        out IntPtr dataPtr,
                        out uint numFrames,
                        out int flags,
                        out _,
                        out _);

                    if (hr < 0)
                    {
                        Marshal.ThrowExceptionForHR(hr);
                    }

                    int byteCount = (int)(numFrames * bytesPerFrame);
                    if (byteCount > 0)
                    {
                        if (buffer.Length < byteCount)
                        {
                            buffer = new byte[byteCount];
                        }

                        if ((flags & AudclntBufferFlagsSilent) != 0 || dataPtr == IntPtr.Zero)
                        {
                            Array.Clear(buffer, 0, byteCount);
                        }
                        else
                        {
                            Marshal.Copy(dataPtr, buffer, 0, byteCount);
                        }
                    }

                    captureClient.ReleaseBuffer(numFrames);

                    if (byteCount > 0)
                    {
                        DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, byteCount));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!initReady.IsSet)
            {
                setInitError(ex);
                initReady.Set();
                return;
            }

            if (_isRecording && !_disposed)
            {
                fatalError = ex;
            }
        }
        finally
        {
            _isRecording = false;
            try { audioClient?.Stop(); } catch { }
            if (captureClient is not null)
            {
                try { if (Marshal.IsComObject(captureClient)) Marshal.ReleaseComObject(captureClient); } catch { }
            }

            if (audioClient is not null)
            {
                try { if (Marshal.IsComObject(audioClient)) Marshal.ReleaseComObject(audioClient); } catch { }
            }

            try { sampleReadyEvent?.Dispose(); } catch { }
            if (initReady.IsSet)
            {
                RecordingStopped?.Invoke(this, new StoppedEventArgs(fatalError));
            }
        }
    }

    private (IAudioClientNative Client, IAudioCaptureClientNative Capture) ActivateAndInitializeClient(SafeWaitHandle eventHandle)
    {
        var activationParams = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationTypeProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = _targetProcessId,
                ProcessLoopbackMode = ProcessLoopbackModeIncludeTargetProcessTree
            }
        };

        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
        IntPtr waveFormatPtr = IntPtr.Zero;
        IAudioClientNative? audioClient = null;
        IAudioCaptureClientNative? captureClient = null;

        try
        {
            Marshal.StructureToPtr(activationParams, paramsPtr, false);

            var propVariant = new PropVariantBlob
            {
                vt = VtBlob,
                cbSize = (uint)paramsSize,
                pBlobData = paramsPtr
            };

            var completionHandler = new ActivationCompletionHandler();
            Guid iid = IidIAudioClient;

            int hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                ref iid,
                ref propVariant,
                completionHandler,
                out IActivateAudioInterfaceAsyncOperation? operation);

            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            if (!completionHandler.Wait(TimeSpan.FromSeconds(3)))
            {
                throw new TimeoutException("Timed out activating Windows Process Loopback interface.");
            }

            if (operation is null)
            {
                throw new InvalidOperationException("Process Loopback activation returned null operation.");
            }

            try
            {
                operation.GetActivateResult(out int activateHr, out object? activatedObj);
                if (activateHr < 0)
                {
                    Marshal.ThrowExceptionForHR(activateHr);
                }

                if (activatedObj is not IAudioClientNative client)
                {
                    throw new InvalidOperationException("Failed to obtain IAudioClient from Process Loopback activation.");
                }

                audioClient = client;
            }
            finally
            {
                if (Marshal.IsComObject(operation))
                {
                    Marshal.ReleaseComObject(operation);
                }
            }

            var wfx = new WaveFormatExNative
            {
                wFormatTag = 3, // WAVE_FORMAT_IEEE_FLOAT
                nChannels = (ushort)WaveFormat.Channels,
                nSamplesPerSec = (uint)WaveFormat.SampleRate,
                wBitsPerSample = 32,
                nBlockAlign = (ushort)(WaveFormat.Channels * 4),
                nAvgBytesPerSec = (uint)(WaveFormat.SampleRate * WaveFormat.Channels * 4),
                cbSize = 0
            };

            waveFormatPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatExNative>());
            Marshal.StructureToPtr(wfx, waveFormatPtr, false);

            // Per Microsoft ApplicationLoopback sample: Shared mode + LOOPBACK | EVENTCALLBACK, duration = 0.
            uint flags = AudclntStreamflagsLoopback | AudclntStreamflagsEventCallback;
            Guid sessionGuid = Guid.Empty;

            int initHr = audioClient.Initialize(
                AudclntSharemodeShared,
                flags,
                0,
                0,
                waveFormatPtr,
                ref sessionGuid);

            if (initHr < 0)
            {
                Marshal.ThrowExceptionForHR(initHr);
            }

            int evHr = audioClient.SetEventHandle(eventHandle.DangerousGetHandle());
            if (evHr < 0)
            {
                Marshal.ThrowExceptionForHR(evHr);
            }

            Guid captureIid = IidIAudioCaptureClient;
            int svcHr = audioClient.GetService(ref captureIid, out object captureObj);
            if (svcHr < 0)
            {
                Marshal.ThrowExceptionForHR(svcHr);
            }

            captureClient = (IAudioCaptureClientNative)captureObj;

            int startHr = audioClient.Start();
            if (startHr < 0)
            {
                Marshal.ThrowExceptionForHR(startHr);
            }

            return (audioClient, captureClient);
        }
        catch
        {
            if (captureClient is not null && Marshal.IsComObject(captureClient))
            {
                try { Marshal.ReleaseComObject(captureClient); } catch { }
            }

            if (audioClient is not null && Marshal.IsComObject(audioClient))
            {
                try { Marshal.ReleaseComObject(audioClient); } catch { }
            }

            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(paramsPtr);
            if (waveFormatPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(waveFormatPtr);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopRecording();

        Thread? thread = _captureThread;
        _captureThread = null;
        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            try { thread.Join(400); } catch { }
        }

        try { _cts.Dispose(); } catch { }
    }

    #region Native Process Loopback COM Interop

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref PropVariantBlob activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation? activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public uint ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariantBlob
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(2)] public ushort wReserved1;
        [FieldOffset(4)] public ushort wReserved2;
        [FieldOffset(6)] public ushort wReserved3;
        [FieldOffset(8)] public uint cbSize;
        [FieldOffset(16)] public IntPtr pBlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExNative
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(
            out int activateResult,
            [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClientNative
    {
        [PreserveSig]
        int Initialize(
            int shareMode,
            uint streamFlags,
            long hnsBufferDuration,
            long hnsPeriodicity,
            IntPtr pFormat,
            ref Guid audioSessionGuid);

        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr deviceFormatPointer);
        [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid interfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object interfacePointer);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClientNative
    {
        [PreserveSig]
        int GetBuffer(
            out IntPtr dataBuffer,
            out uint numFramesToRead,
            out int bufferFlags,
            out ulong devicePosition,
            out ulong qpcPosition);

        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint numFramesInNextPacket);
    }

    [ComVisible(true)]
    private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly ManualResetEventSlim _completed = new(false);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            _completed.Set();
        }

        public bool Wait(TimeSpan timeout)
        {
            bool signaled = _completed.Wait(timeout);
            _completed.Dispose();
            return signaled;
        }
    }

    #endregion
}
