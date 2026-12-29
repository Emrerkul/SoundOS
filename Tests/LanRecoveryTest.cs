using System.IO;
using System.Security.Authentication;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Localization;

internal static class LanRecoveryTest
{
    // Opt-in integration test. Opens the default playback device with silent PCM only.
    internal static async Task RunAsync(Action<bool,string> check)
    {
        LocalizationService.Instance.Initialize("en");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var service = new LanDeviceConnectService(((IPEndPoint)listener.LocalEndpoint).Port);
        using var cert = LanSession.CreateIdentity();
        const string pin = "123456";
        var silence = new byte[1152];
        async Task<SslStream> Accept()
        {
            var peer = await listener.AcceptTcpClientAsync(ct);
            var tls = new SslStream(peer.GetStream());
            if (!await LanSession.AcceptAsync(tls,cert,new PairingGate(),pin,48000,2,ct))
                throw new InvalidOperationException();
            return tls;
        }
        async Task WaitFor(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(20,ct);
        }
        var start = service.StartClientAsync("127.0.0.1",pin,LanSession.Code(cert),"",0,0,false);
        using var first = await Accept();
        await first.WriteAsync(silence,ct);
        check((await start.WaitAsync(ct)).Success && service.IsReceiving,"silent WASAPI receiver started");
        await WaitFor(()=>service.IsReconnecting);
        check(!service.IsReceiving,"five-second silent network stall clears connected state");
        using var second = await Accept();
        check(!service.IsReceiving,"TLS alone does not mark audio as restored");
        await second.WriteAsync(silence,ct);
        await WaitFor(()=>service.IsReceiving);
        await second.WriteAsync(silence,ct);
        await WaitFor(()=>service.ReceivedPackets>=2);
        check(!service.IsReconnecting,"same host reconnects and block counter resumes");
        second.Dispose();
        await WaitFor(()=>service.IsReconnecting);
        service.StopClient();
        await Task.Delay(2500,ct);
        check(!listener.Pending() && !service.IsReconnecting && !service.IsReceiving,"manual stop cancels retry");

        var restart = service.StartClientAsync("127.0.0.1",pin,LanSession.Code(cert),"",0,0,false);
        using var third = await Accept();
        await third.WriteAsync(silence,ct);
        check((await restart.WaitAsync(ct)).Success,"new session after manual stop");
        using var differentIdentity = LanSession.CreateIdentity();
        third.Dispose();
        await WaitFor(()=>service.IsReconnecting);
        using var changed = await listener.AcceptTcpClientAsync(ct);
        using var alternate = new SslStream(changed.GetStream());
        bool accepted = false;
        try
        {
            accepted = await LanSession.AcceptAsync(alternate,differentIdentity,new PairingGate(),pin,48000,2,ct);
        }
        catch(Exception ex) when(ex is AuthenticationException or IOException) { }
        await WaitFor(()=>!service.IsReconnecting);
        await Task.Delay(1300,ct);
        check(!accepted && !service.IsReceiving && !listener.Pending(),"changed TLS identity stops automatic recovery");
    }
}
