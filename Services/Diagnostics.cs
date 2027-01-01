using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiAudioRouter.Services;

// Allow-list only. No endpoint IDs, exception messages, connection strings or log text.
internal enum DiagnosticEvent
{
    Started, Stopped, EngineError, OutputError, Connected, Removed, Returned, HostOn, HostOff,
    ClientOn, ClientOff, Retry, ClientError, Buffer, Recovered, Scan, MicError, SaveError, HostError, ScanError
}
internal enum Finding
{
    NoDevices, Source, Engine, Output, Muted, Format, Bluetooth, Buffer, Network, Retry, Client,
    Cpu, Memory, Mic, Topology, NoOutputs, Delay, Host, Settings, ScanError
}
internal record DiagnosticEntry(DateTimeOffset At, DiagnosticEvent Event);
internal record DiagnosticDevice(int Index,string Type,int RateHz,int Channels,bool Selected,bool Source,
    bool Active,bool Muted,int DelayMs,double? BufferMs,long? Underruns,long Recent,int Returns,bool Error,string? Name);
internal record DiagnosticLan(bool Hosting,bool Receiving,bool Retry,int Clients,long Blocks,double? BufferMs,
    long ReceivedBytes,long SentBytes,int Attempts,long ReceiverSeconds,long HostSeconds=0,bool Error=false,
    bool HostError=false);
internal record DiagnosticReport(string Version,string OS,double? CpuPercent,double WorkingSetMiB,bool Routing,
    int ActiveOutputs,long RoutingSeconds,bool SourceMissing,bool Muted,bool EngineError,bool MicError,
    DiagnosticDevice[] Devices,DiagnosticLan Lan,bool? Network,bool Growing,bool HighCpu,
    DiagnosticEntry[] Events,Finding[] Findings,bool TopologyChanged=false,bool MicActive=false,bool? ConfigurationValid=null,bool ScanFailed=false)
{
    public DateTimeOffset GeneratedAt {get;init;}=DateTimeOffset.UtcNow;
}

internal sealed class DiagnosticHistory
{
    private readonly Queue<DiagnosticEntry> _items=new();
    internal IReadOnlyCollection<DiagnosticEntry> Items=>_items;
    internal void Add(DiagnosticEvent kind)
    {
        if (_items.Count>=100) _items.Dequeue();
        _items.Enqueue(new(DateTimeOffset.Now,kind));
    }
    internal void Clear()=>_items.Clear();
}

internal sealed class EndpointHistory
{
    private HashSet<string>? _connected;
    private readonly Dictionary<string,int> _returns=new(StringComparer.OrdinalIgnoreCase);
    internal int Returns(string id)=>_returns.GetValueOrDefault(id);
    internal void Refresh(IEnumerable<string> ids,Action<DiagnosticEvent>? log=null)
    {
        var next=ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_connected!=null && _connected.Any(id=>!next.Contains(id))) log?.Invoke(DiagnosticEvent.Removed);
        foreach(var id in next)
        {
            if (_connected?.Contains(id)==true) continue;
            if (_returns.TryGetValue(id,out int count))
            {
                _returns[id]=count+1;
                log?.Invoke(DiagnosticEvent.Returned);
            }
            else
            {
                _returns[id]=0;
                if (_connected!=null) log?.Invoke(DiagnosticEvent.Connected);
            }
        }
        _connected=next;
        if (_returns.Count>256)
            foreach(var id in _returns.Keys.Where(k=>!next.Contains(k)).Take(_returns.Count-256).ToArray())
                _returns.Remove(id);
    }
}

internal sealed class BufferHistory
{
    private readonly Queue<(double Time,long Delta)> _recent=new();
    private long? _last;
    internal long Observe(double now,long count)
    {
        if (_last is long prior)
        {
            if (count<prior) _recent.Clear();
            else if (count>prior) _recent.Enqueue((now,count-prior));
        }
        _last=count;
        while (_recent.TryPeek(out var first) && first.Time<=now-60) _recent.Dequeue();
        return _recent.Sum(x=>x.Delta);
    }
}

internal sealed class ResourceHistory
{
    private readonly Queue<(double At,double Cpu,double Ram)> _samples=new();
    internal IReadOnlyCollection<(double At,double Cpu,double Ram)> Items=>_samples;
    internal void Add(double now,double cpu,double ram)
    {
        while (_samples.TryPeek(out var s) && (s.At<=now-60 || _samples.Count>=60)) _samples.Dequeue();
        _samples.Enqueue((now,cpu,ram));
    }
    internal bool Growing=>_samples.Count>=45 &&
        _samples.TakeLast(10).Average(x=>x.Ram)-_samples.Take(10).Average(x=>x.Ram)>=64;
    internal bool HighCpu=>_samples.Count>=5 && _samples.TakeLast(5).All(x=>x.Cpu>=25);
    internal void Clear()=>_samples.Clear();
}

internal static class DiagnosticRules
{
    internal static bool ConfigurationValid(AppSettings settings) =>
        settings.MasterVolumePercent is >=0 and <=100 &&
        settings.DeviceStates!=null && settings.DeviceStates.Values.All(p =>
            p is { VolumePercent: >=0 and <=200, DelayMs: >=0 and <=Audio.OutputStreamPipeline.MaxDelayMs,
                Pan: >=-1 and <=1, EqBands.Length: Audio.EqualizerSampleProvider.BandCount } &&
            p.EqBands.All(float.IsFinite));

    internal static double Cpu(double cpuMs,double wallMs,int processors)=>
        wallMs<=0 || processors<1 ? 0 : Math.Clamp(100*cpuMs/wallMs/processors,0,100);

    internal static HashSet<Finding> Analyze(DiagnosticReport r)
    {
        var issues=new HashSet<Finding>();
        if (r.ScanFailed) issues.Add(Finding.ScanError);
        else if (r.Devices.Length==0) issues.Add(Finding.NoDevices);
        else if (r.SourceMissing) issues.Add(Finding.Source);
        if (r.EngineError) issues.Add(Finding.Engine);
        if (r.TopologyChanged) issues.Add(Finding.Topology);
        if (r.ConfigurationValid==false) issues.Add(Finding.Settings);
        if (r.Muted) issues.Add(Finding.Muted);
        if (r.Routing && r.ActiveOutputs==0) issues.Add(Finding.NoOutputs);
        foreach(var d in r.Devices)
        {
            if (d.Error || (r.Routing && d.Selected && !d.Source && !d.Active)) issues.Add(Finding.Output);
            if (d.RateHz<=0 || d.Channels<=0) issues.Add(Finding.Format);
            if (d.Active && d.Muted) issues.Add(Finding.Muted);
            if (d.Recent>=3) issues.Add(d.Type=="Bluetooth"?Finding.Bluetooth:Finding.Buffer);
        }
        if (r.Devices.Count(d=>d.Active && !d.Muted)>1 && r.Devices.Any(d=>d.Active && d.DelayMs>0))
            issues.Add(Finding.Delay);
        if (r.Network==false) issues.Add(Finding.Network);
        if (r.Lan.Retry) issues.Add(Finding.Retry);
        else if (r.Lan.Error) issues.Add(Finding.Client);
        if (r.Lan.HostError) issues.Add(Finding.Host);
        if (r.HighCpu) issues.Add(Finding.Cpu);
        if (r.Growing) issues.Add(Finding.Memory);
        if (r.MicError) issues.Add(Finding.Mic);
        return issues;
    }
}

internal static class DiagnosticExport
{
    private static readonly JsonSerializerOptions Options=new()
    {
        WriteIndented=true, Converters={new JsonStringEnumConverter()}
    };

    internal static string Render(DiagnosticReport report,bool names,bool json)
    {
        var safe=report with {Devices=report.Devices.Select(d=>d with {
            Name=names && d.Name!=null ? new string(d.Name.Where(c=>!char.IsControl(c)).Take(120).ToArray()) : null
        }).ToArray()};
        if (json) return JsonSerializer.Serialize(safe,Options);
        var sb=new StringBuilder("SoundOS • Diagnostics\n");
        sb.AppendLine($"{safe.GeneratedAt:u}   v{safe.Version}   {safe.OS}");
        sb.AppendLine($"CPU (%) {safe.CpuPercent:N1}   RAM (MiB) {safe.WorkingSetMiB:N1}");
        sb.AppendLine($"Routing {safe.Routing}   Uptime (s) {safe.RoutingSeconds}   Active outputs {safe.ActiveOutputs}");
        sb.AppendLine($"Muted {safe.Muted}   Mic {safe.MicActive}   LAN adapter {safe.Network}");
        sb.AppendLine($"Configuration valid {safe.ConfigurationValid}   Source missing {safe.SourceMissing}");
        foreach(var d in safe.Devices)
        {
            sb.AppendLine($"\n#{d.Index} {d.Type} {d.Name}   {d.RateHz} Hz   {d.Channels} ch");
            sb.AppendLine($"Source {d.Source}   Selected {d.Selected}   Active {d.Active}   Muted {d.Muted}   Error {d.Error}");
            sb.AppendLine($"Delay (ms) {d.DelayMs}   Buffer (ms) {d.BufferMs:N1}   Underruns {d.Underruns}   Recent (60s observed) {d.Recent}   Returns {d.Returns}");
        }
        var l=safe.Lan;
        sb.AppendLine($"\nDeviceConnect   Host {l.Hosting} ({l.HostSeconds}s)   Clients {l.Clients}   Receiver {l.Receiving} ({l.ReceiverSeconds}s)");
        sb.AppendLine($"Blocks {l.Blocks}   Buffer (ms) {l.BufferMs:N1}   RX bytes {l.ReceivedBytes}   TX bytes {l.SentBytes}   Retries {l.Attempts}");
        sb.AppendLine("\nFindings   "+string.Join(", ",safe.Findings));
        sb.AppendLine("\nEvents");
        foreach(var e in safe.Events) sb.AppendLine($"{e.At:u}  {e.Event}");
        return sb.ToString();
    }
}
