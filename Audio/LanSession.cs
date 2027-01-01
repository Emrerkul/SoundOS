using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;

namespace MultiAudioRouter.Audio;

internal sealed class LanSession : IDisposable
{
    // A slow peer must never block the capture callback. Bound the backlog to eight blocks.
    private readonly Channel<(byte[] Data, int Count)> _queue =
        Channel.CreateBounded<(byte[] Data, int Count)>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        }, block => ArrayPool<byte>.Shared.Return(block.Data, clearArray: true));

    internal static TimeSpan? RetryDelay(int attempt) =>
        attempt is >= 0 and < 5 ? TimeSpan.FromSeconds(1 << attempt) : null;

    // Reuse one timer per stream. Silence is valid PCM, a partial block is not progress.
    internal static ValueTask ReadBlockAsync(Stream stream, Memory<byte> block,
        CancellationTokenSource idle, int timeoutMs = 5000)
    {
        idle.CancelAfter(timeoutMs);
        return stream.ReadExactlyAsync(block, idle.Token);
    }

    public static X509Certificate2 CreateIdentity()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=SoundOS", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
        // Schannel needs a Windows key container. Do not persist it after disposal.
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        try { return new X509Certificate2(pfx); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    public static string Code(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256)[..32];

    public static async Task<(int Rate,int Channels)> ConnectAsync(SslStream tls, string code, string pin, CancellationToken ct)
    {
        code = code.Trim().Replace("-", "").Replace(" ", "");
        if (code.Length != 32 || pin.Length != 6 || !pin.All(char.IsAsciiDigit))
            throw new AuthenticationException("Check the TLS code and PIN.");
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "SoundOS",
            AllowTlsResume = false,
            RemoteCertificateValidationCallback = (_, cert, _, _) =>
                cert != null && string.Equals(Code(cert), code, StringComparison.OrdinalIgnoreCase)
        }, ct).ConfigureAwait(false);
        await tls.WriteAsync(Encoding.ASCII.GetBytes(pin), ct).ConfigureAwait(false);
        byte[] response = new byte[5];
        await tls.ReadExactlyAsync(response, ct).ConfigureAwait(false);
        int rate = BinaryPrimitives.ReadInt32LittleEndian(response);
        if (rate is < 8000 or > 192000 || response[4] is < 1 or > 2)
            throw new AuthenticationException("Pairing failed.");
        return (rate, response[4]);
    }

    public static async Task<bool> AcceptAsync(SslStream tls, X509Certificate2 cert, PairingGate gate,
        string pin, int rate, int channels, CancellationToken ct)
    {
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = cert, AllowTlsResume = false
        }, ct).ConfigureAwait(false);
        byte[] entered = new byte[6];
        await tls.ReadExactlyAsync(entered, ct).ConfigureAwait(false);
        if (!gate.Accept(entered, pin)) return false;
        byte[] response = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(response, rate);
        response[4] = (byte)channels;
        await tls.WriteAsync(response, ct).ConfigureAwait(false);
        return true;
    }

    public void Enqueue(ReadOnlySpan<byte> pcm)
    {
        byte[] block = ArrayPool<byte>.Shared.Rent(pcm.Length);
        pcm.CopyTo(block);
        if (!_queue.Writer.TryWrite((block, pcm.Length)))
            ArrayPool<byte>.Shared.Return(block, clearArray: true);
    }

    public async Task SendAsync(SslStream stream, CancellationToken ct, Action<int>? sent = null)
    {
        await foreach (var block in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await stream.WriteAsync(block.Data.AsMemory(0, block.Count), ct).ConfigureAwait(false);
                sent?.Invoke(block.Count);
            }
            finally { ArrayPool<byte>.Shared.Return(block.Data, clearArray: true); }
        }
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        while (_queue.Reader.TryRead(out var block))
            ArrayPool<byte>.Shared.Return(block.Data, clearArray: true);
    }
}

internal sealed class PairingGate
{
    private readonly Queue<long> _failures = new();
    public bool Accept(byte[] entered, string pin)
    {
        lock (_failures)
        {
            long now = Environment.TickCount64;
            while (_failures.TryPeek(out long t) && now - t >= 60000) _failures.Dequeue();
            if (_failures.Count >= 5) return false;
            if (CryptographicOperations.FixedTimeEquals(entered, Encoding.ASCII.GetBytes(pin))) return true;
            _failures.Enqueue(now);
            return false;
        }
    }
}
