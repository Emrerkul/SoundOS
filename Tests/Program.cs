using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Services;
using NAudio.Wave;

int failures = 0;
if (args.Contains("--lan-output"))
{
    await LanRecoveryTest.RunAsync(Check);
    return failures;
}
void Check(bool ok, string name)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}
await StabilityTest.Run(Check);
DeviceMemoryTest.Run(Check);
MasterVolumeTest.Run(Check);
DeviceSafetyTest.Run(Check);
AuditTest.Run(Check);
DiagnosticsTest.Run(Check);
SettingsRecoveryTest.Run(Check);
await UpdateTest.Run(Check);
float[] Map(Type type, string method, float[] frame, int channels)
{
    var adapter = type.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!;
    var provider = (ISampleProvider)adapter.Invoke(null, new object[]{new Signal(frame), channels})!;
    float[] result = new float[channels];
    provider.Read(result, 0, channels);
    return result;
}
var local = typeof(OutputStreamPipeline);
var lan = typeof(LanDeviceConnectService);
foreach (int ch in new[]{0,1,2,4,5})
{
    var input = new float[6];
    input[ch] = 0.5f;
    var output = Map(local, "BuildChannelAdapter", input, 2);
    Check(ch == 2 ? output.All(x => x > 0) : output[ch % 2] > 0, $"5.1 to stereo channel {ch}");
}
Check(Map(lan,"BuildChannelMapper",new[]{0f,0.5f},1)[0] == 0.25f,"LAN mono includes right");
foreach(int n in new[]{2,6,8})
foreach(int pan in new[]{-1,1})
{
    float[] frame = Enumerable.Repeat(0.5f,n).ToArray();
    var g = new GainSampleProvider(new Signal(frame)){Pan = pan};
    g.Read(frame,0,n);
    Check(frame[pan<0?1:0]==0 && frame[pan<0?0:1]==0.5f && (n==2 || frame[pan<0?5:4]==0),$"{n}ch pan {pan}");
}
foreach(int db in new[]{0,12})
foreach(float volume in new[]{0.8f,1f,1.1f})
{
    var eq = new EqualizerSampleProvider(new Tone());
    var gains = new float[10]; gains[5]=db;
    eq.SetAllBands(true,gains);
    var gain = new GainSampleProvider(new DelaySampleProvider(eq), eq){Volume=volume};
    var samples = new float[9600];
    gain.Read(samples,0,samples.Length);
    gain.Read(samples,0,samples.Length);
    float peak=samples.Max(x=>Math.Abs(x));
    Check(peak<=1 && peak>0.3f && (db!=0 || Math.Abs(peak-0.5*volume)<0.001),$"EQ {db}dB volume {volume} peak {peak}");
}
foreach(int bits in new[]{16,24,32})
{
    var j = new AdaptiveJitterBufferProvider(new WaveFormat(48000,bits,2),45,35,180,400,10);
    var b = new byte[576*bits/8];
    var f = new float[576];
    for(int i=0;i<100;i++){ j.AddBytes(b,0,b.Length); j.Read(f,0,f.Length); }
    long start=GC.GetAllocatedBytesForCurrentThread();
    for(int i=0;i<10000;i++){ j.AddBytes(b,0,b.Length); j.Read(f,0,f.Length); }
    long bytes=GC.GetAllocatedBytesForCurrentThread()-start;
    Check(bytes==0,$"PCM{bits} allocations over 10000 blocks = {bytes}");
}
var flat = new EqualizerSampleProvider(new Signal(new[]{0.98f, -0.98f}));
flat.SetAllBands(true, new float[10]);
var unchanged = new float[2];
new GainSampleProvider(flat, flat).Read(unchanged,0,2);
Check(unchanged.SequenceEqual(new[]{0.98f,-0.98f}),"flat EQ bypass at unity gain");
float[] center = Map(local,"BuildChannelAdapter",new[]{0f,0f,0.5f,0f,0f,0f},8);
Check(center[2] == 0.5f && center[0] == 0,"5.1 center retained on 7.1");
var mute = new GainSampleProvider(new Signal(new[]{0.5f,0.25f})){IsMuted=true};
var guarded = new float[]{1,1,1,1};
mute.Read(guarded,1,2);
Check(guarded.SequenceEqual(new float[]{1,0,0,1}),"mute respects offset");
// NAudio's WASAPI bridge aliases a byte array as floats via WaveBuffer.
foreach (bool muted in new[]{true,false})
{
    var bridge = new GainSampleProvider(new Signal(new[]{0.25f,0.5f})){IsMuted=muted, Volume=muted?1:0}.ToWaveProvider();
    byte[] bytes = Enumerable.Repeat((byte)255, 8192).ToArray();
    int read = bridge.Read(bytes,0,bytes.Length);
    Check(read == bytes.Length && bytes.All(b=>b==0),$"NAudio byte bridge silence muted={muted}");
}
var delay = new DelaySampleProvider(new Signal(new[]{0.4f,-0.4f})){DelayMs=700};
float[] delayed = new float[67202];
delay.Read(delayed,0,delayed.Length);
Check(delayed.Take(67200).All(x=>x==0) && delayed[67200]==0.4f && delayed[67201]==-0.4f,"700ms probe delay alignment");
string temp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
Directory.CreateDirectory(temp);
string path = Path.Combine(temp, "settings.json");
string? error = null;
SettingsService.SaveFailed += reason => error = reason;
SettingsService.WriteFile(new AppSettings{LanguageCode="tr"},path);
Check(error == null && File.ReadAllText(path).Contains("tr"),"settings write");
SettingsService.WriteFile(new AppSettings(),Path.Combine(path,"blocked.json"));
Check(!string.IsNullOrWhiteSpace(error) && File.ReadAllText(path).Contains("tr"),"settings failure reported, previous file preserved");
File.Delete(path);
Directory.Delete(temp);
foreach (int rate in new[]{44100,48000,96000})
foreach (int probe in new[]{700,950})
foreach (int delta in new[]{-140,0,155})
{
    float[] mic = new float[2*rate];
    var pulse = SyncAssistantService.Chirp(rate);
    pulse.CopyTo(mic,rate/10);
    Check(SyncAssistantService.RoutedDelta(mic,0,rate,probe)==null,"missing pulse rejected");
    pulse.CopyTo(mic,rate/10+rate*(probe-delta)/1000);
    Check(SyncAssistantService.RoutedDelta(mic,0,rate,probe)==delta,$"routed {rate}Hz {probe}ms delta {delta}");
}
foreach (int rate in new[]{44100,48000,96000})
{
    var recording = new float[rate*2];
    var rng = new Random(4);
    for (int i=0;i<recording.Length;i++) recording[i]=(float)(rng.NextDouble()-0.5)*0.0002f;
    recording[2000] = 0.5f;
    recording[rate] = 0.25f;
    Check(SyncAssistantService.RoutedDelta(recording,0,rate,950)==null,"unrelated transients rejected");
    int len=(int)(rate*0.060);
    for(int i=0;i<len;i++)
    {
        float chirp=(float)(Math.Sin(Math.PI*i/len)*Math.Sin(2*Math.PI*(900+1600.0*i/len)*i/rate));
        recording[rate/5+i]+=0.001f*chirp;
        recording[rate+i+rate/10]-=0.002f*chirp;
    }
    Check(SyncAssistantService.RoutedDelta(recording,0,rate,950)==50,"quiet chirps with unrelated transients");
}
var rightMic = new float[96000];
var leftMic = new float[96000];
var waveform = SyncAssistantService.Chirp(48000);
waveform.CopyTo(rightMic, 4800);
waveform.CopyTo(rightMic, 33600);
Check(SyncAssistantService.RoutedDelta(rightMic,0,48000,700)==100,"second microphone has both pulses");
Check(SyncAssistantService.RoutedDelta(leftMic,0,48000,700)==null,"silence rejected");
Check(SyncAssistantService.RoutedDelta(rightMic,0,48000,200)==null,"invalid probe rejected");
Check(SyncAssistantService.RoutedDelta(rightMic,0,48000,700)==100 && rightMic[0]==0,"measurement is repeatable");
foreach(int seed in Enumerable.Range(1,10))
{
    var random = new Random(seed);
    for (int i=0;i<leftMic.Length;i++) leftMic[i]=(float)(0.02*(random.NextDouble()-0.5)+0.04*Math.Sin(2*Math.PI*440*i/48000));
    Check(SyncAssistantService.RoutedDelta(leftMic,0,48000,950)==null,$"ambient noise rejected {seed}");
}
Check(typeof(SyncAssistantService).GetMethod("MeasurePairAsync") != null, "independent Bluetooth pair calibration available");
Check(SyncAssistantService.Consensus(new(){-70})==null,"reject single match");
Check(SyncAssistantService.Consensus(new(){0,-332})==null,"reject inconsistent measurements");
Check(SyncAssistantService.Consensus(new(){-70,-74,250})==-72,"discard outlier");
Check(SyncAssistantService.Consensus(new(){0,10,20})==null,"reject ambiguous clusters");
foreach (int sampleRate in new[]{44100,48000})
{
    int mark = sampleRate/5;
    var first = PairProbe.Timeline(sampleRate,1,false);
    var second = PairProbe.Timeline(sampleRate,1,true);
    var x = new float[6*sampleRate];
    var y = new float[6*sampleRate];
    first.CopyTo(x,mark+sampleRate/4);
    second.CopyTo(y,mark+sampleRate/5);
    Check(SyncAssistantService.PairDelta(x,y,mark,sampleRate)==50,"separate microphones and positive delay");
    Check(SyncAssistantService.PairDelta(x,null,mark,sampleRate)==null,"missing headset rejected");
    Array.Clear(x);
    first.CopyTo(x,mark+sampleRate/10);
    for(int i=0;i<x.Length;i++) x[i]+=y[i]*0.1f;
    Check(SyncAssistantService.PairDelta(x,null,mark,sampleRate)==-100,"one mic, weaker second headset and negative delay");
}
var gate = new PairingGate();
for(int i=0;i<5;i++) Check(!gate.Accept("000000"u8.ToArray(),"123456"),"invalid pairing declined");
Check(!gate.Accept("123456"u8.ToArray(),"123456"),"temporary pairing limit");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var ct = timeout.Token;
using var cert = LanSession.CreateIdentity();
using var listener = new TcpListener(IPAddress.Loopback,0);
listener.Start();
using var client = new TcpClient();
await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint,ct);
using var host = await listener.AcceptTcpClientAsync(ct);
using var server = new SslStream(host.GetStream());
using var receiver = new SslStream(client.GetStream());
var handshake = LanSession.AcceptAsync(server,cert,new PairingGate(),"123456",48000,2,ct);
var format = await LanSession.ConnectAsync(receiver,LanSession.Code(cert),"123456",ct);
Check(await handshake && format == (48000,2) && receiver.IsEncrypted && server.IsEncrypted,"TLS loopback + format");
using var session = new LanSession();
long sentBytes = 0;
var sending = session.SendAsync(server,ct,bytes => Interlocked.Add(ref sentBytes,bytes));
byte[] expected = new byte[5760];
new Random(42).NextBytes(expected);
for(int i=0;i<3;i++) session.Enqueue(expected.AsSpan(i*1920,1920));
byte[] actual = new byte[expected.Length];
for(int i=0;i<5;i++) await receiver.ReadExactlyAsync(actual.AsMemory(i*1152,1152),ct);
Check(actual.SequenceEqual(expected),"PCM preserved across TLS record boundaries");
session.Dispose();
await sending;
Check(sentBytes==expected.Length,"diagnostics count only sent PCM bytes");
using var bounded = new LanSession();
for (byte i=0; i<12; i++) bounded.Enqueue(new byte[]{i});
var draining = bounded.SendAsync(server,ct);
byte[] recent = new byte[8];
await receiver.ReadExactlyAsync(recent,ct);
Check(recent.SequenceEqual(new byte[]{4,5,6,7,8,9,10,11}),"slow LAN receiver keeps newest eight blocks in order");
bounded.Dispose();
await draining;
Check(LanDeviceConnectService.FormatAddresses(new[] {
    ("192.168.56.1",false), ("10.0.0.3",true), ("10.0.0.3",true)
}) == "10.0.0.3, 192.168.56.1","active gateway first, no duplicates");
Check(LanDeviceConnectService.FormatAddresses(new[] {("192.168.56.1",false)})=="192.168.56.1",
    "direct LAN without a gateway");
Check(LanDeviceConnectService.FormatAddresses(Array.Empty<(string,bool)>())=="—","no misleading loopback address");
Check(LanSession.RetryDelay(0)==TimeSpan.FromSeconds(1) && LanSession.RetryDelay(5)==null,
    "bounded LAN recovery");
using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
await server.WriteAsync(new byte[8],ct);
await LanSession.ReadBlockAsync(receiver,recent,idle,500);
Check(recent.All(x=>x==0),"silent PCM counts as progress");
await server.WriteAsync(new byte[1],ct);
try
{
    await LanSession.ReadBlockAsync(receiver,recent,idle,300);
    Check(false,"incomplete PCM block timeout");
}
catch(OperationCanceledException)
{
    Check(idle.IsCancellationRequested && !ct.IsCancellationRequested,"stalled TLS stream times out independently");
}
return failures;

class Signal(float[] frame):ISampleProvider
{
    public WaveFormat WaveFormat{get;}=WaveFormat.CreateIeeeFloatWaveFormat(48000,frame.Length);
    public int Read(float[] b,int o,int c){for(int i=0;i<c;i++) b[o+i]=frame[i%frame.Length];return c;}
}
class Tone:ISampleProvider
{
    public WaveFormat WaveFormat{get;}=WaveFormat.CreateIeeeFloatWaveFormat(48000,2);
    public int Read(float[] b,int o,int c){for(int i=0;i<c;i++)b[o+i]=0.5f*(float)Math.Sin(2*Math.PI*(i/2)/48);return c;}
}
