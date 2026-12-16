using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using MultiAudioRouter.Localization;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MultiAudioRouter.Audio;

/// <summary>
/// Cross-PC LAN/Wi-Fi Audio Bridge ("DeviceConnect"):
/// - Host (Sender) mode: Captures local system audio via low-latency WASAPI loopback and streams
///   compact 16-bit PCM UDP packets over local Wi-Fi to PIN-authenticated receiver PC(s).
/// - Client (Receiver) mode: Connects to a Host PC via IP + 6-digit PIN and plays the remote PC's
///   audio into any local output device with adaptive jitter buffering, independent volume (0–200%),
///   stereo Pan (Left Ear / Center / Right Ear separation), and live VU metering.
/// Consumes 0% CPU when idle.
/// </summary>
public sealed class LanDeviceConnectService : IDisposable
{
    public const int ControlPort = 47820;
    private const uint PacketMagic = 0x56415753; // "SWAV"
    private const int HeaderBytes = 12;
    private const int MaxPayloadBytes = 1152; // Divisible by 4 (stereo 16-bit frame) and safely under Ethernet/Wi-Fi MTU

    private readonly object _hostLock = new();
    private readonly object _clientLock = new();

    // Host state
    private TcpListener? _tcpListener;
    private UdpClient? _hostUdp;
    private CancellationTokenSource? _hostCts;
    private MMDevice? _hostCaptureDevice;
    private LowLatencyLoopbackCapture? _hostCapture;
    private SilentKeepAliveStream? _hostKeepAlive;
    private readonly ConcurrentDictionary<string, IPEndPoint> _connectedClients = new();
    private byte[] _pcm16Scratch = new byte[16384];
    private readonly byte[] _udpPacketScratch = new byte[HeaderBytes + MaxPayloadBytes];
    private string _hostPin = GeneratePin();
    private uint _hostSeq;
    private int _hostSampleRate = 48000;
    private int _hostChannels = 2;
    private volatile bool _isHosting;

    // Client state
    private UdpClient? _clientUdp;
    private string? _connectedHostIp;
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

    private volatile bool _disposed;

    public event Action<bool, string>? HostStateChanged;
    public event Action<bool, string>? ClientStateChanged;

    public bool IsHosting => _isHosting;
    public bool IsReceiving => _isReceiving;
    public string HostPin => _hostPin;
    public int ConnectedClientCount => _connectedClients.Count;
    public float ReceiverPeakLevel => _clientGain?.PeakLevel ?? 0f;
    public double ReceiverBufferedMs => _clientJitter?.BufferedMs ?? 0.0;
    public long ReceivedPackets => Interlocked.Read(ref _receivedPackets);

    public static string GetLocalLanAddresses()
    {
        var addresses = new List<string>();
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

                foreach (UnicastIPAddressInformation ip in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(ip.Address))
                    {
                        string s = ip.Address.ToString();
                        if (!s.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            addresses.Add(s);
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return addresses.Count > 0 ? string.Join(", ", addresses) : "127.0.0.1";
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

                _hostUdp = new UdpClient(AddressFamily.InterNetwork);
                _tcpListener = new TcpListener(IPAddress.Any, ControlPort);
                _tcpListener.Start();

                _hostCts = new CancellationTokenSource();
                _hostSeq = 0;
                _connectedClients.Clear();
                _isHosting = true;

                _hostCapture.StartRecording();
                _ = Task.Run(() => HostAcceptLoopAsync(_tcpListener, _hostCts.Token));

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

        return await Task.Run(async () =>
        {
            UdpClient? udp = null;
            TcpClient? tcp = null;
            try
            {
                udp = new UdpClient(0, AddressFamily.InterNetwork);
                int localUdpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;

                tcp = new TcpClient();
                using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await tcp.ConnectAsync(trimmedIp, ControlPort, connectCts.Token).ConfigureAwait(false);

                using NetworkStream stream = tcp.GetStream();
                stream.ReadTimeout = 3000;
                stream.WriteTimeout = 3000;

                string hello = $"SOUNDOS1|{trimmedPin}|{localUdpPort}\n";
                byte[] helloBytes = Encoding.UTF8.GetBytes(hello);
                await stream.WriteAsync(helloBytes, connectCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(connectCts.Token).ConfigureAwait(false);

                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                string? response = await reader.ReadLineAsync(connectCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(response) || !response.StartsWith("OK|", StringComparison.Ordinal))
                {
                    udp.Dispose();
                    string err = LocalizationService.Instance["lan.invalidPin"];
                    ClientStateChanged?.Invoke(false, err);
                    return (false, err);
                }

                string[] parts = response.Split('|');
                int sampleRate = parts.Length >= 2 && int.TryParse(parts[1], out int sr) ? Math.Clamp(sr, 8000, 192000) : 48000;
                int channels = parts.Length >= 3 && int.TryParse(parts[2], out int ch) ? Math.Clamp(ch, 1, 2) : 2;

                lock (_clientLock)
                {
                    if (_disposed)
                    {
                        udp.Dispose();
                        return (false, "Service disposed.");
                    }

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

                    _clientVolume = Math.Clamp(volume, 0f, 2f);
                    _clientPan = Math.Clamp(pan, -1f, 1f);
                    _clientMono = isMono;
                    _clientGain = new GainSampleProvider(chain)
                    {
                        Volume = _clientVolume,
                        Pan = _clientPan,
                        IsMono = _clientMono
                    };

                    _clientWasapiOut = new WasapiOut(_clientOutputDevice, AudioClientShareMode.Shared, useEventSync: false, latency: 60);
                    _clientWasapiOut.Init(_clientGain);
                    _clientWasapiOut.Play();

                    _clientUdp = udp;
                    _connectedHostIp = trimmedIp;
                    udp = null;
                    _clientCts = new CancellationTokenSource();
                    Interlocked.Exchange(ref _receivedPackets, 0);
                    _isReceiving = true;

                    _ = Task.Run(() => ClientReceiveLoopAsync(_clientUdp, _clientCts.Token));
                }

                string msg = LocalizationService.Instance.Format("lan.connectedStatus", trimmedIp, $"{sampleRate / 1000.0:0.#}");
                ClientStateChanged?.Invoke(true, msg);
                return (true, msg);
            }
            catch (Exception ex)
            {
                try { udp?.Dispose(); } catch { }
                string msg = LocalizationService.Instance.Format("lan.connectFailed", ex.Message);
                ClientStateChanged?.Invoke(false, msg);
                return (false, msg);
            }
            finally
            {
                try { tcp?.Dispose(); } catch { }
            }
        });
    }

    public void StopClient()
    {
        bool wasReceiving;
        string? hostIp;
        lock (_clientLock)
        {
            wasReceiving = _isReceiving;
            hostIp = _connectedHostIp;
            CleanupClientLocked();
        }

        if (wasReceiving && !string.IsNullOrWhiteSpace(hostIp))
        {
            // Best-effort BYE notice so Host immediately decrements ConnectedClientCount.
            _ = Task.Run(() => TrySendByeNotice(hostIp));
        }

        if (wasReceiving)
        {
            ClientStateChanged?.Invoke(false, LocalizationService.Instance["lan.disconnectedStatus"]);
        }
    }

    private static void TrySendByeNotice(string hostIp)
    {
        try
        {
            using var tcp = new TcpClient();
            if (tcp.ConnectAsync(hostIp, ControlPort).Wait(500))
            {
                using NetworkStream stream = tcp.GetStream();
                byte[] bye = Encoding.UTF8.GetBytes("SOUNDOS_BYE\n");
                stream.Write(bye, 0, bye.Length);
                stream.Flush();
            }
        }
        catch
        {
        }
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

    private async Task HostAcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _isHosting)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleHostHandshakeAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        catch { }
    }

    private async Task HandleHostHandshakeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                if (string.Equals(line, "SOUNDOS_BYE", StringComparison.Ordinal))
                {
                    if (client.Client.RemoteEndPoint is IPEndPoint byeEp &&
                        _connectedClients.TryRemove(byeEp.Address.ToString(), out _))
                    {
                        string status = _connectedClients.IsEmpty
                            ? LocalizationService.Instance.Format("lan.hostingStatus", GetLocalLanAddresses(), ControlPort, _hostPin)
                            : LocalizationService.Instance.Format("lan.streamingStatus", _connectedClients.Count, _hostPin);
                        HostStateChanged?.Invoke(true, status);
                    }

                    return;
                }

                string[] parts = line.Split('|');
                if (parts.Length < 3 ||
                    (parts[0] != "SOUNDOS1" && parts[0] != "SPLITWAVE1") ||
                    !string.Equals(parts[1], _hostPin, StringComparison.Ordinal) ||
                    !int.TryParse(parts[2], out int udpPort) ||
                    udpPort is < 1024 or > 65535)
                {
                    byte[] err = Encoding.UTF8.GetBytes("ERR|Invalid PIN\n");
                    await stream.WriteAsync(err, ct).ConfigureAwait(false);
                    return;
                }

                if (client.Client.RemoteEndPoint is IPEndPoint remoteEp)
                {
                    var target = new IPEndPoint(remoteEp.Address, udpPort);
                    _connectedClients[remoteEp.Address.ToString()] = target;

                    byte[] ok = Encoding.UTF8.GetBytes($"OK|{_hostSampleRate}|{_hostChannels}\n");
                    await stream.WriteAsync(ok, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);

                    HostStateChanged?.Invoke(
                        true,
                        LocalizationService.Instance.Format("lan.streamingStatus", _connectedClients.Count, _hostPin));
                }
            }
        }
        catch
        {
        }
    }

    private void OnHostCaptureData(object? sender, WaveInEventArgs e)
    {
        if (!_isHosting || e.BytesRecorded <= 0 || _connectedClients.IsEmpty)
        {
            return;
        }

        UdpClient? udp = _hostUdp;
        LowLatencyLoopbackCapture? cap = _hostCapture;
        if (udp is null || cap is null)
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
                    for (int ch = 0; ch < dstChannels; ch++)
                    {
                        float v = Math.Clamp(floats[(f * srcChannels) + Math.Min(ch, srcChannels - 1)], -1.0f, 1.0f);
                        outShorts[(f * dstChannels) + ch] = (short)(v * 32767.0f);
                    }
                }
            }
            else if (fmt.BitsPerSample == 16 && srcChannels == dstChannels)
            {
                pcm16Bytes = e.Buffer;
                pcm16Len = e.BytesRecorded;
            }
            else
            {
                return;
            }

            // Fragment into MTU-safe UDP datagrams using pre-allocated scratch packet buffer.
            byte[] packet = _udpPacketScratch;
            int offset = 0;
            while (offset < pcm16Len)
            {
                int chunk = Math.Min(MaxPayloadBytes, pcm16Len - offset);
                int align = dstChannels * 2;
                chunk = (chunk / align) * align;
                if (chunk <= 0) break;

                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), PacketMagic);
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), _hostSeq++);
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8, 2), (ushort)Math.Clamp(_hostSampleRate, 8000, 65535));
                packet[10] = (byte)dstChannels;
                packet[11] = 0;

                Buffer.BlockCopy(pcm16Bytes, offset, packet, HeaderBytes, chunk);
                int packetLen = HeaderBytes + chunk;

                foreach (var kvp in _connectedClients)
                {
                    try
                    {
                        udp.Send(packet, packetLen, kvp.Value);
                    }
                    catch
                    {
                        if (_connectedClients.TryRemove(kvp.Key, out _))
                        {
                            NotifyHostClientCountChangedAsync();
                        }
                    }
                }

                offset += chunk;
            }
        }
        catch
        {
        }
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

    private async Task ClientReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _isReceiving)
            {
                UdpReceiveResult result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                byte[] buf = result.Buffer;
                if (buf.Length <= HeaderBytes)
                {
                    continue;
                }

                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
                if (magic != PacketMagic)
                {
                    continue;
                }

                AdaptiveJitterBufferProvider? jitter = _clientJitter;
                if (jitter is not null)
                {
                    jitter.AddBytes(buf, HeaderBytes, buf.Length - HeaderBytes);
                    Interlocked.Increment(ref _receivedPackets);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        catch { }
    }

    private static ISampleProvider BuildChannelMapper(ISampleProvider source, int targetChannels)
    {
        var mux = new MultiplexingSampleProvider(new[] { source }, targetChannels);
        int srcCh = Math.Max(1, source.WaveFormat.Channels);
        for (int i = 0; i < targetChannels; i++)
        {
            mux.ConnectInputToOutput(i % srcCh, i);
        }

        return mux;
    }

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

        try { _hostUdp?.Dispose(); } catch { }
        _hostUdp = null;

        _connectedClients.Clear();
    }

    private void CleanupClientLocked()
    {
        _isReceiving = false;
        _connectedHostIp = null;
        try { _clientCts?.Cancel(); } catch { }
        try { _clientCts?.Dispose(); } catch { }
        _clientCts = null;

        try { _clientUdp?.Dispose(); } catch { }
        _clientUdp = null;

        try { _clientWasapiOut?.Stop(); } catch { }
        try { _clientWasapiOut?.Dispose(); } catch { }
        _clientWasapiOut = null;

        try { _clientOutputDevice?.Dispose(); } catch { }
        _clientOutputDevice = null;

        _clientJitter = null;
        _clientGain = null;
    }

    private static string GeneratePin() => Random.Shared.Next(100000, 999999).ToString();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_hostLock) { CleanupHostLocked(); }
        lock (_clientLock) { CleanupClientLocked(); }
    }
}
