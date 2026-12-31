using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using MultiAudioRouter.Localization;
using MultiAudioRouter.Services;

namespace MultiAudioRouter.ViewModels;

public sealed class UpdateViewModel : ObservableObject, IDisposable
{
    private static readonly HttpClient Client=new(new HttpClientHandler { UseCookies=false })
        {Timeout=Timeout.InfiniteTimeSpan};
    private readonly UpdateFeed _feed=new(Client,UpdateKey.Public);
    private readonly UpdateFiles _files=UpdateFiles.Local;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _timer;
    private readonly Func<bool> _audioBusy;
    private CancellationTokenSource? _operation;
    private UpdateOffer? _offer;
    private bool _ready, _disposed, _later;
    private string _status="idle";
    private int _progress;
    internal event Action? Restart;

    internal UpdateViewModel(AppSettings settings,Dispatcher dispatcher,Func<bool> audioBusy)
    {
        _settings=settings;
        _audioBusy=audioBusy;
        _timer=new DispatcherTimer(DispatcherPriority.Background,dispatcher){Interval=TimeSpan.FromMinutes(15)};
        _timer.Tick+=Scheduled;
        Check=new RelayCommand(()=>_=Run(true,false),()=>!Busy);
        Download=new RelayCommand(()=>_=Run(false,true),()=>!Busy && HasOffer && !Ready);
        Install=new RelayCommand(()=>_=Run(false,false),()=>!Busy && Ready);
        Cancel=new RelayCommand(()=>_operation?.Cancel());
        Later=new RelayCommand(()=>{_later=true; State("later");});
        History=new RelayCommand(()=>{
            try {Process.Start(new ProcessStartInfo(UpdateFeed.History){UseShellExecute=true});}
            catch(Exception){State("error");}
        });
        LocalizationService.Instance.LanguageChanged+=Refresh;
    }

    internal async void Start()
    {
        try
        {
            if (UpdateInstaller.Portable && File.Exists(_files.Result))
            {
                State("rollback");
                File.Delete(_files.Result);
                _settings.OfferedVersion=null;
                _settings.DownloadUpdates=false;
                SettingsService.SaveDebounced(_settings);
            }
            else if (_settings.OfferedVersion is string v && UpdateVersion.Newer(v,UpdateVersion.Current,Beta))
            {
                var cached=_files.Load(v);
                _offer=cached;
                State("found");
                if (File.Exists(_files.Pending) && await Task.Run(()=>UpdateFeed.ValidPayload(_files.Pending,cached.Info))
                    && _offer==cached && !_disposed && !Busy)
                {
                    _ready=true;
                    State("ready");
                }
            }
        }
        catch (Exception) {State("idle");}
        if (_disposed) return;
        _timer.Start();
        Scheduled(null,EventArgs.Empty);
    }

    private void Scheduled(object? sender,EventArgs e)
    {
        if (Daily && !Busy && !_disposed && UpdateVersion.Due(_settings.LastUpdateAttempt))
            _=Run(true,false);
    }

    public bool Daily
    {
        get=>_settings.CheckUpdatesDaily;
        set
        {
            _settings.CheckUpdatesDaily=value;
            if (!value) _settings.DownloadUpdates=false;
            Save();
            if (value) Scheduled(null,EventArgs.Empty);
        }
    }
    public bool AutoDownload
    {
        get=>_settings.DownloadUpdates;
        set { _settings.DownloadUpdates=value && Daily; Save(); }
    }
    public bool Beta
    {
        get=>_settings.IncludeBeta;
        set
        {
            if (Busy || value==Beta) return;
            _settings.IncludeBeta=value;
            _settings.OfferedVersion=null;
            _settings.LastUpdateAttempt=null;
            _settings.LastUpdateCheck=null;
            _offer=null; _ready=false; _later=false;
            State("idle"); Save();
            Scheduled(null,EventArgs.Empty);
        }
    }
    private void Save(){SettingsService.SaveDebounced(_settings);Refresh();}
    public RelayCommand Check {get;}
    public RelayCommand Download {get;}
    public RelayCommand Install {get;}
    public RelayCommand Cancel {get;}
    public RelayCommand Later {get;}
    public RelayCommand History {get;}
    public bool Busy=>_operation!=null;
    public bool Editable=>!Busy;
    public bool Ready=>_ready;
    public bool HasOffer=>_offer!=null;
    public bool ShowBadge=>HasOffer && !_later;
    public bool NeedsDownload=>HasOffer && !Ready;
    public bool IsDownloading=>_status=="downloading";
    public string Status=>LocalizationService.Instance["update."+_status]+(IsDownloading?$"  {_progress}%":"");
    public string LastCheck=>LocalizationService.Instance["update.last"]+"  "+
        (_settings.LastUpdateCheck?.ToLocalTime().ToString("g")??"—");
    public string VersionText=>_offer is null?"":$"SoundOS v{_offer.Info.Version}  ·  {_offer.Info.Size/1048576.0:N1} MiB";
    public string Notes=>_offer?.Info.Notes??"";
    private void State(string value){_status=value;Refresh();}
    private void Refresh()
    {
        OnPropertyChanged(string.Empty);
        Check.RaiseCanExecuteChanged(); Download.RaiseCanExecuteChanged(); Install.RaiseCanExecuteChanged();
    }

    private async Task Run(bool check,bool download)
    {
        if (Busy || _disposed) return;
        using var op=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _operation=op;
        try
        {
            if (check)
            {
                _settings.LastUpdateAttempt=DateTimeOffset.UtcNow;
                Save();
                State("checking");
                var next=await _feed.Check(Beta,op.Token);
                op.Token.ThrowIfCancellationRequested();
                _settings.LastUpdateCheck=DateTimeOffset.UtcNow;
                _settings.OfferedVersion=next?.Info.Version;
                _later=false;
                _offer=next; _ready=false;
                Save();
                if (next is null) {State("current"); return;}
                if (UpdateInstaller.Portable)
                {
                    _files.Store(next);
                    _ready=File.Exists(_files.Pending) && await Task.Run(()=>UpdateFeed.ValidPayload(_files.Pending,next.Info));
                }
                State(Ready?"ready":"found");
                if (!AutoDownload || Ready) return;
                download=true;
            }
            if (_offer is not {} offer) return;
            if (!UpdateInstaller.Portable) {State("portable");return;}
            if (download)
            {
                UpdateInstaller.EnsureSpace(_files,offer.Info.Size);
                op.CancelAfter(TimeSpan.FromMinutes(15));
                _progress=0;
                State("downloading");
                var progress=new Progress<int>(n=>{
                    if (_operation==op && IsDownloading) {_progress=n;OnPropertyChanged(nameof(Status));}
                });
                await Task.Run(()=>_feed.Download(offer,_files,progress,op.Token),op.Token);
                _ready=true;
                State("ready");
                return;
            }
            if (!_ready || _audioBusy()) {State("paused");return;}
            State("verifying");
            if (!await Task.Run(()=>UpdateFeed.ValidPayload(_files.Pending,offer.Info)))
            {
                _ready=false;
                State("invalid");return;
            }
            op.Token.ThrowIfCancellationRequested();
            if (_disposed || _audioBusy()) {State("paused");return;}
            SettingsService.FlushPending();
            await UpdateInstaller.Begin(offer.Info.Version,_audioBusy,op.Token);
            Restart?.Invoke();
        }
        catch (InvalidOperationException) when (_audioBusy()) {State("paused");}
        catch (OperationCanceledException){State("cancelled");}
        catch (HttpRequestException){State("network");}
        catch (Exception ex) when (ex is InvalidDataException or System.Security.Cryptography.CryptographicException
            or System.Text.Json.JsonException){_ready=false;State("invalid");}
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException){State("storage");}
        catch (Exception){State("error");}
        finally {_operation=null;Refresh();}
    }

    public void Dispose()
    {
        _disposed=true;_timer.Stop();_timer.Tick-=Scheduled;
        LocalizationService.Instance.LanguageChanged-=Refresh;
        _operation?.Cancel();
    }
}
