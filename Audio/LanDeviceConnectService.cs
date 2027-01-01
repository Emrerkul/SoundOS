using System.Net.Security;
using System.Security.Authentication;
using MultiAudioRouter.Models;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using MultiAudioRouter.Localization;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Cross-PC LAN/Wi-Fi Audio Bridge ("DeviceConnect"):
/// - Host (Sender) mode: Captures local system audio via low-latency WASAPI loopback and streams
///   compact 16-bit PCM over authenticated TLS over local Wi-Fi to PIN-authenticated receiver PC(s).
/// - Client (Receiver) mode: Connects to a Host PC via IP + 6-digit PIN and plays the remote PC's
///   audio into any local output device with adaptive jitter buffering, independent volume (0–200%),
///   stereo Pan (Left Ear / Center / Right Ear separation), and live VU metering.
/// Consumes 0% CPU when idle.
/// </summary>
public sealed class LanDeviceConnectService : IDisposable
{
    public const int ControlPort = 47820;
    private readonly int _receiverPort;

    public LanDeviceConnectService() : this(ControlPort) { }
    internal LanDeviceConnectService(int receiverPort) => _receiverPort = receiverPort;
    private readonly SemaphoreSlim _connections = new(16);
    private X509Certificate2? _identity;
    public string HostCode { get; private set; } = string.Empty;
    private readonly object _hostLock = new();
    private readonly object _clientLock = new();

    // Host state
    private TcpListener? _tcpListener;
    private CancellationTokenSource? _hostCts;
    private MMDevice? _hostCaptureDevice;
    private LowLatencyLoopbackCapture? _hostCapture;
    private SilentKeepAliveStream? _hostKeepAlive;
    private readonly ConcurrentDictionary<LanSession, byte> _connectedClients = new();
    private byte[] _pcm16Scratch = new byte[16384];
    private string _hostPin = GeneratePin();
    private int _hostSampleRate = 48000;
    private int _hostChannels = 2;
    private volatile bool _isHosting;

    // Client state
    private TcpClient? _connection;
    private CancellationTokenSource? _clientCts;
    private MMDevice? _clientOutputDevice;
    private WasapiOut? _clientWasapiOut;
    private AdaptiveJitterBufferProvider? _clientJitter;
    private GainSampleProvider? _clientGain;
    private float _clientVolume = 1.0f;
    private float _clientPan;
    private bool _clientMono;
    private volatile bool _isReceiving;
    private long _receivedPackets;
    // Lifetime totals of completed PCM transfers only, excluding TLS and pairing.
    private long _sentBytes, _receivedBytes;
    internal long SentBytes => Interlocked.Read(ref _sentBytes);
    internal long ReceivedBytes => Interlocked.Read(ref _receivedBytes);

    private volatile bool _disposed;

    public event Action<bool, string>? HostStateChanged;
    public event Action<bool, string>? ClientStateChanged;

    public bool IsHosting => _isHosting;
    private volatile bool _reconnecting;
    public bool IsReconnecting => _reconnecting;
    public bool IsReceiving => _isReceiving;
    public string HostPin => _hostPin;
    public int ConnectedClientCount => _connectedClients.Count;
    public float ReceiverPeakLevel => _clientGain?.PeakLevel ?? 0f;
    public double ReceiverBufferedMs => _clientJitter?.BufferedMs ?? 0.0;
    public long ReceivedPackets => Interlocked.Read(ref _receivedPackets);

    public static string GetLocalLanAddresses()
    {
        var addresses = new List<(string, bool)>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var properties = ni.GetIPProperties();
                bool routed = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (UnicastIPAddressInformation ip in properties.UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(ip.Address))
                    {
                        string s = ip.Address.ToString();
                        if (!s.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            addresses.Add((s, routed));
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return FormatAddresses(addresses);
    }

    internal static string FormatAddresses(IEnumerable<(string Address, bool Routed)> addresses)
    {
        var ordered = addresses.OrderByDescending(a => a.Routed).Select(a => a.Address).Distinct();
        return string.Join(", ", ordered.DefaultIfEmpty("—"));
    }

    public string RegeneratePin()
    {
        _hostPin = GeneratePin();
        return _hostPin;
    }

    public bool StartHost(string? sourceDeviceId, out string message)
    {
        if (_disposed)
        {
            message = "Service disposed.";
            return false;
        }

        StopHost();

        lock (_hostLock)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                _hostCaptureDevice = string.IsNullOrWhiteSpace(sourceDeviceId)
                    ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                    : enumerator.GetDevice(sourceDeviceId);

                if (_hostCaptureDevice.State != DeviceState.Active)
                {
                    throw new InvalidOperationException("Selected source device is not active.");
                }

                _hostKeepAlive = SilentKeepAliveStream.TryStart(enumerator, _hostCaptureDevice.ID);
                _hostCapture = new LowLatencyLoopbackCapture(_hostCaptureDevice, useEventSync: false, audioBufferMillisecondsLength: 20);
                _hostSampleRate = _hostCapture.WaveFormat.SampleRate;
                _hostChannels = Math.Clamp(_hostCapture.WaveFormat.Channels, 1, 2);
                _hostCapture.DataAvailable += OnHostCaptureData;

                _identity = LanSession.CreateIdentity();
                HostCode = LanSession.Code(_identity);
                _tcpListener = new TcpListener(IPAddress.Any, ControlPort);
                _tcpListener.Start();

                _hostCts = new CancellationTokenSource();
                _connectedClients.Clear();
                _isHosting = true;

                _hostCapture.StartRecording();
                _ = HostAcceptLoopAsync(_tcpListener, _identity, _hostCts.Token);

                message = LocalizationService.Instance.Format("lan.hostingStatus", GetLocalLanAddresses(), ControlPort, _hostPin);
            }
            catch (Exception ex)
            {
                CleanupHostLocked();
                message = LocalizationService.Instance.Format("lan.hostFailed", ex.Message);
                HostStateChanged?.Invoke(false, message);
                return false;
            }
        }

        HostStateChanged?.Invoke(true, message);
        return true;
    }

    public void StopHost()
    {
        bool wasHosting;
        lock (_hostLock)
        {
            wasHosting = _isHosting;
            CleanupHostLocked();
        }

        if (wasHosting)
        {
            HostStateChanged?.Invoke(false, LocalizationService.Instance["lan.hostStopped"]);
        }
    }

    public async Task<(bool Success, string Message)> StartClientAsync(
        string hostIp,
        string pin,
        string hostCode,
        string outputDeviceId,
        float volume,
        float pan,
        bool isMono)
    {
        if (_disposed)
        {
            return (false, "Service disposed.");
        }

        StopClient();

        string trimmedIp = (hostIp ?? string.Empty).Trim();
        string trimmedPin = (pin ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedIp) || string.IsNullOrWhiteSpace(trimmedPin))
        {
            return (false, LocalizationService.Instance["lan.enterIpPin"]);
        }

        var first = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new CancellationTokenSource();
        lock (_clientLock)
        {
            if (_disposed || _clientCts != null)
            {
                owner.Dispose();
                return (false, "Connection cancelled.");
            }
            _clientCts = owner;
            _clientVolume = Math.Clamp(volume, 0f, 2f);
            _clientPan = Math.Clamp(pan, -1f, 1f);
            _clientMono = isMono;
        }
        _ = Task.Run(RunSessionAsync);
        return await first.Task.ConfigureAwait(false);

        async Task RunSessionAsync()
        {
            using var lifetime = owner;
            var ct = owner.Token;
            int attempt = 0;
            bool paired = false;
            var loc = LocalizationService.Instance;
            string disconnected = loc["lan.disconnectedStatus"];
            string status = disconnected;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    long started = 0;
                    bool retryable = true;
                    try
                    {
                        using var tcp = new TcpClient { NoDelay = true };
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(10));
                        await tcp.ConnectAsync(trimmedIp, _receiverPort, timeout.Token).ConfigureAwait(false);
                        using var tls = new SslStream(tcp.GetStream());
                        var (rate, channels) = await LanSession.ConnectAsync(tls, hostCode, trimmedPin, timeout.Token)
                            .ConfigureAwait(false);
                        // Confirm the stream is flowing before announcing a recovered connection.
                        byte[] block = new byte[288 * channels * sizeof(short)];
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        await tls.ReadExactlyAsync(block, timeout.Token).ConfigureAwait(false);
                        timeout.CancelAfter(Timeout.Infinite);
                        AdaptiveJitterBufferProvider jitter;
                        lock (_clientLock)
                        {
                            ct.ThrowIfCancellationRequested();
                            retryable = false;
                            jitter = OpenReceiverLocked(outputDeviceId, rate, channels);
                            jitter.AddBytes(block, 0, block.Length);
                            Interlocked.Increment(ref _receivedPackets);
                            Interlocked.Add(ref _receivedBytes, block.Length);
                            _connection = tcp;
                            _reconnecting = false;
                            _isReceiving = true;
                            paired = true;
                            retryable = true;
                            started = Environment.TickCount64;
                            string msg = loc.Format("lan.connectedStatus", trimmedIp, $"{rate / 1000.0:0.#}");
                            ClientStateChanged?.Invoke(true, msg);
                            first.TrySetResult((true, msg));
                        }
                        await ClientReceiveLoopAsync(tls, jitter, block, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested) break;
                        status = loc.Format("lan.connectFailed", ex.Message);
                        if (!paired || !retryable || ex is AuthenticationException ||
                            ex is not (IOException or SocketException or OperationCanceledException)) break;
                    }

                    if (started != 0 && Environment.TickCount64 - started >= 15000) attempt = 0;
                    var delay = LanSession.RetryDelay(attempt++);
                    if (delay == null) break;
                    lock (_clientLock)
                    {
                        if (_clientCts != owner) return;
                        ClosePlaybackLocked();
                        _reconnecting = true;
                        ClientStateChanged?.Invoke(false, $"{disconnected} · {loc["lan.connecting"]} ({attempt}/5)");
                    }
                    await Task.Delay(delay.Value, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                lock (_clientLock)
                {
                    if (_clientCts == owner)
                    {
                        _clientCts = null;
                        _reconnecting = false;
                        ClosePlaybackLocked();
                        ClientStateChanged?.Invoke(false, status);
                    }
                }
                first.TrySetResult((false, status));
            }
        }
    }

    private AdaptiveJitterBufferProvider OpenReceiverLocked(string outputDeviceId, int sampleRate, int channels)
    {
        using var enumerator = new MMDeviceEnumerator();
        _clientOutputDevice = string.IsNullOrWhiteSpace(outputDeviceId)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : enumerator.GetDevice(outputDeviceId);

        if (_clientOutputDevice.State != DeviceState.Active)
        {
            throw new InvalidOperationException("Selected local playback device is not active.");
        }

        var incomingFormat = new WaveFormat(sampleRate, 16, channels);
        _clientJitter = new AdaptiveJitterBufferProvider(
            incomingFormat,
            targetFillMs: 45,
            preBufferMs: 35,
            maxFillMs: 180,
            capacityMs: 400,
            deadbandMs: 10);

        WaveFormat targetFormat = _clientOutputDevice.AudioClient.MixFormat;
        ISampleProvider chain = _clientJitter;
        if (chain.WaveFormat.Channels != targetFormat.Channels)
        {
            chain = chain.WaveFormat.Channels == 1 && targetFormat.Channels == 2
                ? new MonoToStereoSampleProvider(chain)
                : BuildChannelMapper(chain, targetFormat.Channels);
        }

        if (chain.WaveFormat.SampleRate != targetFormat.SampleRate)
        {
            chain = new WdlResamplingSampleProvider(chain, targetFormat.SampleRate);
        }

        _clientGain = new GainSampleProvider(chain)
        {
            Volume = _clientVolume,
            Pan = _clientPan,
            IsMono = _clientMono
        };

        bool bluetooth = AudioRouterEngine.DetectDeviceType(_clientOutputDevice,
            _clientOutputDevice.FriendlyName) == AudioDeviceType.Bluetooth;
        if (bluetooth)
        {
            _clientWasapiOut = new WasapiOut(_clientOutputDevice, AudioClientShareMode.Shared,
                useEventSync: false, latency: 60);
            _clientWasapiOut.Init(_clientGain);
        }
        else
        {
            // Reduce the requested render buffer while retaining the original compatibility path.
            _clientWasapiOut = OutputStreamPipeline.CreateAndInitWasapiOut(
                _clientOutputDevice, _clientGain, primaryLatencyMs: 30, fallbackLatencyMs: 60);
        }
        _clientWasapiOut.Play();
        Interlocked.Exchange(ref _receivedPackets, 0);
        return _clientJitter;
    }

    public void StopClient()
    {
        bool wasReceiving;
        lock (_clientLock)
        {
            wasReceiving = _isReceiving || _reconnecting;
            CleanupClientLocked();
        }
        if (wasReceiving)
            ClientStateChanged?.Invoke(false, LocalizationService.Instance["lan.disconnectedStatus"]);
    }

    public void UpdateClientAudio(float volume, float pan, bool isMono)
    {
        _clientVolume = Math.Clamp(volume, 0f, 2f);
        _clientPan = Math.Clamp(pan, -1f, 1f);
        _clientMono = isMono;
        GainSampleProvider? gain = _clientGain;
        if (gain is not null)
        {
            gain.Volume = _clientVolume;
            gain.Pan = _clientPan;
            gain.IsMono = _clientMono;
        }
    }

    private async Task HostAcceptLoopAsync(TcpListener listener, X509Certificate2 identity, CancellationToken ct)
    {
        var gate = new PairingGate();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (!_connections.Wait(0)) { client.Dispose(); continue; }
                _ = ServeAsync(client, identity, gate, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (SocketException) { if (!ct.IsCancellationRequested) StopHost(); }
    }

    private async Task ServeAsync(TcpClient client, X509Certificate2 cert, PairingGate gate, CancellationToken ct)
    {
        using var session = new LanSession();
        try
        {
            client.NoDelay = true;
            using var tls = new SslStream(client.GetStream());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            if (!await LanSession.AcceptAsync(tls, cert, gate, _hostPin, _hostSampleRate, _hostChannels,
                    timeout.Token).ConfigureAwait(false)) return;
            lock (_hostLock)
            {
                if (ct.IsCancellationRequested || !_isHosting) return;
                _connectedClients.TryAdd(session, 0);
            }
            NotifyHostClientCountChangedAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task sending = session.SendAsync(tls, lifetime.Token, bytes => Interlocked.Add(ref _sentBytes, bytes));
            Task reading = tls.ReadAsync(new byte[1].AsMemory(), lifetime.Token).AsTask();
            await Task.WhenAny(sending, reading).ConfigureAwait(false);
            lifetime.Cancel();
            client.Dispose();
            await Task.WhenAll(sending, reading).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
            or ObjectDisposedException or System.Security.Authentication.AuthenticationException) { }
        finally
        {
            client.Dispose();
            if (_connectedClients.TryRemove(session, out _)) NotifyHostClientCountChangedAsync();
            _connections.Release();
        }
    }

    private void OnHostCaptureData(object? sender, WaveInEventArgs e)
    {
        if (!_isHosting || e.BytesRecorded <= 0 || _connectedClients.IsEmpty)
        {
            return;
        }

        LowLatencyLoopbackCapture? cap = _hostCapture;
        if (cap is null || !ReferenceEquals(sender, cap))
        {
            return;
        }

        try
        {
            WaveFormat fmt = cap.WaveFormat;
            int srcChannels = Math.Max(1, fmt.Channels);
            int dstChannels = _hostChannels;

            // Convert captured float32 (or pcm16) to compact PCM16 using reusable zero-alloc scratch buffers.
            byte[] pcm16Bytes;
            int pcm16Len;

            if (fmt.BitsPerSample == 32 &&
                (fmt.Encoding == WaveFormatEncoding.IeeeFloat || fmt.Encoding == WaveFormatEncoding.Extensible))
            {
                int srcSamples = e.BytesRecorded / 4;
                int frames = srcSamples / srcChannels;
                pcm16Len = frames * dstChannels * 2;
                if (_pcm16Scratch.Length < pcm16Len)
                {
                    _pcm16Scratch = new byte[pcm16Len];
                }

                pcm16Bytes = _pcm16Scratch;
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, frames * srcChannels * 4));
                Span<short> outShorts = MemoryMarshal.Cast<byte, short>(pcm16Bytes.AsSpan(0, pcm16Len));

                for (int f = 0; f < frames; f++)
                {
                    var (left, right) = ChannelMix.Stereo(floats.Slice(f * srcChannels, srcChannels));
                    outShorts[f * dstChannels] = (short)(Math.Clamp(left, -1f, 1f) * 32767f);
                    if (dstChannels == 2)
                        outShorts[f * 2 + 1] = (short)(Math.Clamp(right, -1f, 1f) * 32767f);
                }
            }
            else if (fmt.BitsPerSample == 16)
            {
                int frames = e.BytesRecorded / (srcChannels * sizeof(short));
                pcm16Len = frames * dstChannels * sizeof(short);
                pcm16Bytes = e.Buffer;
                if (srcChannels > 2)
                {
                    if (_pcm16Scratch.Length < pcm16Len) _pcm16Scratch = new byte[pcm16Len];
                    pcm16Bytes = _pcm16Scratch;
                    var input = MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, e.BytesRecorded));
                    var output = MemoryMarshal.Cast<byte, short>(pcm16Bytes.AsSpan(0, pcm16Len));
                    Span<float> frame = stackalloc float[srcChannels];
                    for (int i = 0; i < frames; i++)
                    {
                        for (int ch = 0; ch < srcChannels; ch++) frame[ch] = input[i*srcChannels+ch];
                        var (left, right) = ChannelMix.Stereo(frame);
                        output[2*i] = (short)Math.Clamp(left, short.MinValue, short.MaxValue);
                        output[2*i+1] = (short)Math.Clamp(right, short.MinValue, short.MaxValue);
                    }
                }
            }
            else
            {
                return;
            }

            if (pcm16Len > 0)
                foreach (var pair in _connectedClients)
                    pair.Key.Enqueue(pcm16Bytes.AsSpan(0, pcm16Len));
        }
        catch (ObjectDisposedException) { }
    }

    private void NotifyHostClientCountChangedAsync()
    {
        _ = Task.Run(() =>
        {
            if (!_isHosting || _disposed)
            {
                return;
            }

            string status = _connectedClients.IsEmpty
                ? LocalizationService.Instance.Format("lan.hostingStatus", GetLocalLanAddresses(), ControlPort, _hostPin)
                : LocalizationService.Instance.Format("lan.streamingStatus", _connectedClients.Count, _hostPin);
            HostStateChanged?.Invoke(true, status);
        });
    }

    private async Task ClientReceiveLoopAsync(SslStream stream, AdaptiveJitterBufferProvider jitter,
        byte[] block, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            await LanSession.ReadBlockAsync(stream, block, idle).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            jitter.AddBytes(block, 0, block.Length);
            Interlocked.Increment(ref _receivedPackets);
            Interlocked.Add(ref _receivedBytes, block.Length);
        }
    }

    private static ISampleProvider BuildChannelMapper(ISampleProvider source, int targetChannels)
        => new ChannelMix(source, targetChannels);

    private void CleanupHostLocked()
    {
        _isHosting = false;
        try { _hostCts?.Cancel(); } catch { }
        try { _hostCts?.Dispose(); } catch { }
        _hostCts = null;

        if (_hostCapture is not null)
        {
            _hostCapture.DataAvailable -= OnHostCaptureData;
            try { _hostCapture.StopRecording(); } catch { }
            try { _hostCapture.Dispose(); } catch { }
            _hostCapture = null;
        }

        try { _hostKeepAlive?.Dispose(); } catch { }
        _hostKeepAlive = null;

        try { _hostCaptureDevice?.Dispose(); } catch { }
        _hostCaptureDevice = null;

        try { _tcpListener?.Stop(); } catch { }
        _tcpListener = null;

        _identity?.Dispose();
        _identity = null;
        HostCode = string.Empty;
        _connectedClients.Clear();
    }

    private void CleanupClientLocked()
    {
        _clientCts?.Cancel();
        _clientCts = null;
        _reconnecting = false;
        ClosePlaybackLocked();
    }

    private void ClosePlaybackLocked()
    {
        _isReceiving = false;
        try { _connection?.Dispose(); } catch { }
        _connection = null;

        try { _clientWasapiOut?.Stop(); } catch { }
        try { _clientWasapiOut?.Dispose(); } catch { }
        _clientWasapiOut = null;

        try { _clientOutputDevice?.Dispose(); } catch { }
        _clientOutputDevice = null;

        _clientJitter = null;
        _clientGain = null;
    }

    private static string GeneratePin() => RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_hostLock) { CleanupHostLocked(); }
        lock (_clientLock) { CleanupClientLocked(); }
    }
}
