using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows.Media;
using System.Windows.Threading;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Services;

namespace MultiAudioRouter.ViewModels;

public sealed class DiagnosticsViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly AudioRouterEngine _engine;
    private readonly LanDeviceConnectService _lan;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly Process _process=Process.GetCurrentProcess();
    private readonly ResourceHistory _resources=new();
    private readonly DiagnosticHistory _history=new();
    private readonly EndpointHistory _endpoints=new();
    private readonly Dictionary<string,BufferHistory> _buffers=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _starved=new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _clock=Stopwatch.StartNew();
    private double _lastWall, _lastCpu;
    private double? _routingStart,_hostStart,_clientStart;
    private bool _disposed,_hostError,_clientError,_topology,_scanFailed,_scanning;
    private bool? _network, _validSettings;
    private bool _logDirty=true;
    private string _saveStatus="";
    private int _attempts;
    private DateTime? _lastScan;
    private bool _refreshFailed;

    internal void RefreshResult(bool success)
    {
        if (!success && !_refreshFailed) Record(DiagnosticEvent.ScanError);
        _refreshFailed = !success;
    }
    private DiagnosticReport? _report;
    private static LocalizationService Loc=>LocalizationService.Instance;
    internal static string T(string key)=>Loc["diag."+key];
    private double Now=>_clock.Elapsed.TotalSeconds;
    private long Seconds(double? start)=>start.HasValue?(long)(Now-start.Value):0;
    private static string Duration(long seconds)=>$"{seconds/3600:00}:{seconds/60%60:00}:{seconds%60:00}";

    internal DiagnosticsViewModel(MainViewModel main,AudioRouterEngine engine,LanDeviceConnectService lan,Dispatcher dispatcher)
    {
        _main=main;
        _engine=engine;
        _lan=lan;
        _dispatcher=dispatcher;
        _timer=new DispatcherTimer(DispatcherPriority.Background,dispatcher){ Interval=TimeSpan.FromSeconds(1) };
        _timer.Tick+=Tick;
        _lan.HostStateChanged+=HostChanged;
        _lan.ClientStateChanged+=ClientChanged;
        _main.MicDenoiser.PropertyChanged+=MicChanged;
        SettingsService.SaveFailed+=SaveFailed;
        Loc.LanguageChanged+=LanguageChanged;
        Scan=new RelayCommand(()=>_=ScanAsync(),()=>!_scanning);
        Clear=new RelayCommand(()=>{_history.Clear();_logDirty=true;RefreshLog();});
        Export=new RelayCommand(ExportReport);
        if (main.IsRouting) _routingStart=Now;
    }

    public RelayCommand Scan {get;}
    public RelayCommand Clear {get;}
    public RelayCommand Export {get;}
    public bool IncludeNames {get;set;}
    public string CPU {get;private set;}="—";
    public string RAM {get;private set;}="—";
    public string Engine {get;private set;}="";
    public string Uptime {get;private set;}="";
    public string Host {get;private set;}="";
    public string Receiver {get;private set;}="";
    public string Traffic {get;private set;}="";
    public string Network {get;private set;}="";
    public string Summary {get;private set;}="";
    public string Advice {get;private set;}="";
    public string Log {get;private set;}="";
    public bool Warning {get;private set;}
    public bool HasLog=>_history.Items.Count>0;
    public string SaveStatus=>_saveStatus==""?"":T(_saveStatus);
    public string ScanStatus=>_scanning?T("scanning"):_scanFailed?T("scanFail"):
        _lastScan is DateTime time ? T("checked")+" "+time.ToString("T"):T("passive");
    public PointCollection CpuGraph {get;private set;}=new();
    public PointCollection MemoryGraph {get;private set;}=new();
    public DeviceRow[] Rows {get;private set;}=[];

    public sealed class DeviceRow : ObservableObject
    {
        public OutputDeviceViewModel Device {get;}
        public string State {get;private set;}="";
        public string Detail {get;private set;}="";
        public string Info {get;private set;}="";
        public bool Warning {get;private set;}
        internal DeviceRow(OutputDeviceViewModel device)=>Device=device;
        internal void Update(DiagnosticDevice d)
        {
            var state=T(d.Error?"fault":d.Source?"source":d.Active?"active":d.Selected?"selected":"standby");
            var info=$"{(d.Type=="Bluetooth"?"Bluetooth  ·  ":"")}{(d.RateHz>0?d.RateHz+" Hz":"—")}  ·  {T("delay")} {d.DelayMs} ms  ·  {T("returns")} {d.Returns}";
            var detail=d.BufferMs is double ms
                ? $"{T("buffer")} {ms:0.#} ms  ·  {T("under")} {d.Underruns}  ·  {T("recent")} {d.Recent}"
                : "";
            if (d.Muted && !d.Source) state+=" · "+T("muted");
            bool warn=d.Error || d.Recent>=3;
            if (State==state && Info==info && Detail==detail && Warning==warn) return;
            State=state;Info=info;Detail=detail;Warning=warn;
            OnPropertyChanged(string.Empty);
        }
    }

    internal void Visible(bool show)
    {
        if (_disposed || show==_timer.IsEnabled) return;
        if (show)
        {
            _lastWall=-1;
            _timer.Start();
            Sample();
        }
        else
        {
            _timer.Stop();
            _buffers.Clear();_starved.Clear();_resources.Clear();
            IncludeNames=false;
            _saveStatus="";
            _report=null;
            Rows=[];
            OnPropertyChanged(nameof(Rows));
            OnPropertyChanged(nameof(IncludeNames));
        }
    }

    private void LanguageChanged()
    {
        _logDirty=true;
        if (_timer.IsEnabled) Sample();
    }

    internal void Record(DiagnosticEvent kind)
    {
        if (_disposed) return;
        _history.Add(kind);
        _logDirty=true;
    }
    internal void TopologyChanged()
    {
        _endpoints.Refresh(_main.OutputDevices.Select(d=>d.Id),Record);
        _topology=false;
        _buffers.Clear();_starved.Clear();
    }
    internal void RoutingChanged(bool active,bool error)
    {
        if (active && _routingStart==null) {_routingStart=Now;Record(DiagnosticEvent.Started);}
        if (!active)
        {
            if (_routingStart!=null || error) Record(error?DiagnosticEvent.EngineError:DiagnosticEvent.Stopped);
            _routingStart=null;
            _buffers.Clear();_starved.Clear();
        }
    }
    private void Post(Action action)
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(new Action(()=>{if (!_disposed) action();}));
    }
    private void SaveFailed(string ignored)=>Post(()=>Record(DiagnosticEvent.SaveError));
    private void MicChanged(object? sender,System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName==nameof(_main.MicDenoiser.HasError) && _main.MicDenoiser.HasError)
            Post(()=>Record(DiagnosticEvent.MicError));
    }
    private void HostChanged(bool hosting,string message)
    {
        bool error=!hosting && message!=Loc["lan.hostStopped"];
        Post(()=>{
            _hostError=error;
            if (hosting && _hostStart!=null) return;
            _hostStart=hosting?Now:null;
            Record(hosting?DiagnosticEvent.HostOn:error?DiagnosticEvent.HostError:DiagnosticEvent.HostOff);
        });
    }
    private void ClientChanged(bool connected,string message)
    {
        bool retry=_lan.IsReconnecting;
        bool error=!connected && !retry && message!=Loc["lan.disconnectedStatus"];
        Post(()=>{
            _clientStart=connected?Now:null;
            _clientError=error;
            if (retry) _attempts++;
            Record(retry?DiagnosticEvent.Retry:connected?DiagnosticEvent.ClientOn:
                error?DiagnosticEvent.ClientError:DiagnosticEvent.ClientOff);
        });
    }
    private void RefreshLog()
    {
        if (!_logDirty) return;
        _logDirty=false;
        Log=HasLog?string.Join("\n",_history.Items.Reverse().Select(x=>$"{x.At:HH:mm:ss}    {T(x.Event==DiagnosticEvent.ScanError?"scanFail":"event."+x.Event)}")):T("empty");
        OnPropertyChanged(nameof(Log));OnPropertyChanged(nameof(HasLog));
    }

    private static bool? NetworkAvailable()
    {
        try {return NetworkInterface.GetIsNetworkAvailable();}
        catch (NetworkInformationException){return null;}
    }
    private async Task ScanAsync()
    {
        if (_disposed || _scanning) return;
        _scanning=true; _scanFailed=false;
        Scan.RaiseCanExecuteChanged();OnPropertyChanged(nameof(ScanStatus));
        // Enumeration is read-only. The normal refresh path may auto-select a device.
        IReadOnlyList<Models.AudioDeviceInfo>? endpoints=null;
        try { endpoints=await Task.Run(_engine.GetActivePlaybackDevices).ConfigureAwait(false); }
        catch (Exception) { /* A failed scan must not be reported as no devices. */ }
        if (_dispatcher.HasShutdownStarted || _disposed) return;
        _ = _dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed) return;
            _scanning=false;
            _scanFailed=endpoints is null;
            if (_scanFailed) Record(DiagnosticEvent.ScanError);
            if (endpoints!=null)
            {
                _topology=endpoints.Count!=_main.SourceDevices.Count ||
                    endpoints.Any(x=>!_main.SourceDevices.Any(d=>d.Id==x.Id && d.SampleRate==x.SampleRate && d.Channels==x.Channels));
                _validSettings=_main.DiagnosticSettingsValid();
                Record(DiagnosticEvent.Scan);
                _lastScan=DateTime.Now;
            }
            Scan.RaiseCanExecuteChanged();
            if (_timer.IsEnabled) Sample();
        }));
    }

    private void Tick(object? sender,EventArgs e)
    {
        if (!_disposed && _timer.IsEnabled) Sample();
    }

    private PointCollection Graph(bool cpu)
    {
        var points=new PointCollection();
        if (_resources.Items.Count==0) return points;
        double end=_resources.Items.Last().At;
        double max=cpu?100:Math.Max(64,_resources.Items.Max(s=>s.Ram)*1.1);
        foreach(var item in _resources.Items)
            points.Add(new System.Windows.Point(Math.Max(0,240-(end-item.At)*4),39-37*(cpu?item.Cpu:item.Ram)/max));
        points.Freeze();
        return points;
    }

    private DiagnosticDevice Device(OutputDeviceViewModel d,int index,bool running)
    {
        var info=_main.SourceDevices.FirstOrDefault(x=>x.Id==d.Id);
        var metrics=running && d.IsSelected?_engine.GetOutputMetrics(d.Id):default;
        bool active=metrics.DriftRate>0;
        long recent=0;
        if (active)
        {
            if (!_buffers.TryGetValue(d.Id,out var history)) _buffers[d.Id]=history=new BufferHistory();
            recent=history.Observe(Now,metrics.UnderrunCount);
            if (recent>=3 && _starved.Add(d.Id)) Record(DiagnosticEvent.Buffer);
            if (recent==0 && _starved.Remove(d.Id)) Record(DiagnosticEvent.Recovered);
        }
        else { _buffers.Remove(d.Id);_starved.Remove(d.Id); }
        return new(index+1,d.DeviceType.ToString(),info?.SampleRate??0,info?.Channels??0,d.IsSelected,
            d.IsPrimarySource,active,!d.IsPrimarySource && (d.IsMuted || d.VolumePercent<=0),d.DelayMs,
            active?Math.Round(metrics.BufferedMs,1):null,active?metrics.UnderrunCount:null,recent,
            _endpoints.Returns(d.Id),!string.IsNullOrEmpty(d.ErrorText),d.Name);
    }

    private void Sample()
    {
        _process.Refresh();
        double at=Now;
        double cpuTime=_process.TotalProcessorTime.TotalSeconds;
        double ram=Math.Round(_process.WorkingSet64/1048576d,1);
        if (_lastWall<0 || at-_lastWall>=0.75)
        {
            if (_lastWall>=0)
                _resources.Add(at,DiagnosticRules.Cpu(cpuTime-_lastCpu,at-_lastWall,Environment.ProcessorCount),ram);
            _lastWall=at;_lastCpu=cpuTime;
            CpuGraph=Graph(true);MemoryGraph=Graph(false);
        }
        double? cpu=_resources.Items.Count>0?Math.Round(_resources.Items.Last().Cpu,1):null;
        bool running=_main.IsRouting;
        var devices=_main.OutputDevices.Select((d,i)=>Device(d,i,running)).ToArray();
        if (Rows.Length!=devices.Length || Rows.Where((r,i)=>r.Device!=_main.OutputDevices[i]).Any())
            Rows=_main.OutputDevices.Select(d=>new DeviceRow(d)).ToArray();
        for(int i=0;i<Rows.Length;i++) Rows[i].Update(devices[i]);

        var lan=new DiagnosticLan(_lan.IsHosting,_lan.IsReceiving,_lan.IsReconnecting,_lan.ConnectedClientCount,
            _lan.IsReceiving?_lan.ReceivedPackets:0,_lan.IsReceiving?Math.Round(_lan.ReceiverBufferedMs,1):null,
            _lan.ReceivedBytes,_lan.SentBytes,_attempts,Seconds(_clientStart),Seconds(_hostStart),
            _clientError || _main.LanMixer.HasClientError,_hostError);
        _network=NetworkAvailable();
        var report=new DiagnosticReport(UpdateVersion.Current,Environment.OSVersion.VersionString,cpu,ram,running,
            _engine.ActiveOutputCount,Seconds(_routingStart),_main.IsSourceMissing || _main.SelectedSourceDevice==null,
            _main.MasterVolume.IsMuted || _main.MasterVolume.Percent<=0,_main.HasStatusError,_main.MicDenoiser.HasError,
            devices,lan,_network,_resources.Growing,_resources.HighCpu,_history.Items.ToArray(),[],_topology,_main.MicDenoiser.IsRunning,_validSettings,_scanFailed || _refreshFailed);
        var issues=DiagnosticRules.Analyze(report);
        _report=report with {Findings=issues.ToArray()};
        CPU=cpu is null?"—":$"{cpu:0.0}%";
        RAM=$"{ram:0.#} MiB";
        Engine=T(running?"active":"idle");
        Uptime=$"{Duration(report.RoutingSeconds)}   ·   {report.ActiveOutputs} {T("outputs")}";
        Host=T("host")+"   "+(lan.Hosting?$"{Duration(lan.HostSeconds)}  ·  {lan.Clients} {T("clients")}":T("off"));
        Receiver=T("receiver")+"   "+(lan.Retry?T("retrying"):lan.Receiving?
            $"{Duration(lan.ReceiverSeconds)}  ·  {lan.Blocks:N0} {T("blocks")}  ·  {lan.BufferMs:0.#} ms":T("off"));
        Traffic=$"↓ {lan.ReceivedBytes/1048576d:0.00} MiB    ↑ {lan.SentBytes/1048576d:0.00} MiB    ·    {T("retries")} {lan.Attempts}";
        Network=T(_network switch {true=>"online",false=>"offline",_=>"unknown"});
        Warning=issues.Any(x=>x!=Finding.Delay && x!=Finding.Network);
        Summary=T(Warning?"attention":running?"healthy":"idleSummary");
        Advice=issues.Count==0?T("noIssues"):string.Join("\n",issues.Select(x=>"• "+T(x==Finding.ScanError?"scanFail":"issue."+x)));
        RefreshLog();
        OnPropertyChanged(string.Empty);
    }

    private void ExportReport()
    {
        if (_disposed || !_timer.IsEnabled) return;
        Sample();
        var snapshot=_report!;
        bool names=IncludeNames;
        var dialog=new Microsoft.Win32.SaveFileDialog {
            Title=T("export"),FileName="SoundOS-"+DateTime.Now.ToString("yyyyMMdd-HHmmss"),
            Filter="TXT (*.txt)|*.txt|JSON (*.json)|*.json",AddExtension=true,OverwritePrompt=true
        };
        try
        {
            if (dialog.ShowDialog(System.Windows.Application.Current.MainWindow)!=true) return;
            string ext=Path.GetExtension(dialog.FileName);
            bool json=ext.Equals(".json",StringComparison.OrdinalIgnoreCase);
            if (!json && !ext.Equals(".txt",StringComparison.OrdinalIgnoreCase)) throw new IOException();
            File.WriteAllText(dialog.FileName,DiagnosticExport.Render(snapshot,names,json));
            _saveStatus="saved";
            IncludeNames=false;
            OnPropertyChanged(nameof(IncludeNames));
        }
        catch (Exception) {_saveStatus="failed";}
        OnPropertyChanged(nameof(SaveStatus));
    }

    public void Dispose()
    {
        _disposed=true;
        _timer.Stop();_timer.Tick-=Tick;
        _lan.HostStateChanged-=HostChanged;
        _lan.ClientStateChanged-=ClientChanged;
        _main.MicDenoiser.PropertyChanged-=MicChanged;
        SettingsService.SaveFailed-=SaveFailed;
        Loc.LanguageChanged-=LanguageChanged;
        _process.Dispose();
    }
}
