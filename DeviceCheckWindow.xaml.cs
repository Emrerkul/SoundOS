using System.Windows;
using System.Windows.Threading;
using MultiAudioRouter.Audio;
using MultiAudioRouter.Localization;
using MultiAudioRouter.ViewModels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MultiAudioRouter;

public partial class DeviceCheckWindow : Window
{
    private readonly MainViewModel _main;
    private readonly string _id;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _endpoint;
    private WasapiOut? _player;
    private ChannelCheck? _probe;
    private static LocalizationService Texts => LocalizationService.Instance;

    public DeviceCheckWindow(MainViewModel main, OutputDeviceViewModel device)
    {
        _main = main;
        _id = device.Id;
        InitializeComponent();
        DataContext = Texts;
        DeviceTitle.Text = device.Name;
        _timer.Tick += UpdateMeter;
    }

    private void PlayLeft(object sender, RoutedEventArgs e) => Start(CheckSide.Left, "audio.left");
    private void PlayRight(object sender, RoutedEventArgs e) => Start(CheckSide.Right, "audio.right");
    private void PlayBoth(object sender, RoutedEventArgs e) => Start(CheckSide.Both, "check.both");
    private void StopCheck(object sender, RoutedEventArgs e) => Finish("");

    private OutputDeviceViewModel? Current => _main.OutputDevices.FirstOrDefault(d =>
        StringComparer.OrdinalIgnoreCase.Equals(d.Id, _id));

    private void Start(CheckSide side, string label)
    {
        if (_player != null) return;
        var device = Current;
        if (device == null) { Finish("check.failed"); return; }
        // Avoid sending a primary endpoint test to every loopback destination.
        if (_main.IsRouting && device.IsPrimarySource) { Finish("multi.stopRouting"); return; }
        float gain = _main.MasterVolume.Scale(device.IsPrimarySource ? 1 : device.VolumeScalar);
        if ((!device.IsPrimarySource && device.IsMuted) || gain <= 0) { Finish("check.muted"); return; }
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _endpoint = _enumerator.GetDevice(_id);
            if (_endpoint.State != DeviceState.Active || _endpoint.DataFlow != DataFlow.Render ||
                _endpoint.AudioEndpointVolume.Mute || _endpoint.AudioEndpointVolume.MasterVolumeLevelScalar <= 0)
            {
                Finish("check.failed");
                return;
            }
            using var client = _endpoint.AudioClient;
            var format = client.MixFormat;
            if (format.Channels < 2 && side != CheckSide.Both) { Finish("device.mono"); return; }
            var probe = new ChannelCheck(format.SampleRate, side, gain);
            var player = new WasapiOut(_endpoint, AudioClientShareMode.Shared, true, 80);
            _player = player;
            _probe = probe;
            player.PlaybackStopped += (_, args) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_player == player) Finish(args.Exception == null ? "check.done" : "check.failed");
            }));
            player.Init(probe);
            Choices.IsEnabled = false;
            StopButton.IsEnabled = true;
            State.Text = Texts[label];
            player.Play();
            _timer.Start();
        }
        catch (Exception) { Finish("check.failed"); }
    }

    private void UpdateMeter(object? sender, EventArgs e)
    {
        var device = Current;
        if (device == null || (device.IsPrimarySource && _main.IsRouting)) { Finish("check.failed"); return; }
        if (_main.MasterVolume.IsMuted || _main.MasterVolume.Percent == 0 ||
            (!device.IsPrimarySource && (device.IsMuted || device.VolumePercent == 0)))
        {
            Finish("check.muted");
            return;
        }
        Meter.Value = _probe?.Peak ?? 0;
    }

    private void Finish(string key)
    {
        _timer.Stop();
        var player = _player;
        _player = null;
        _probe = null;
        try { player?.Dispose(); } catch (Exception) { key = "check.failed"; }
        _endpoint?.Dispose();
        _endpoint = null;
        _enumerator?.Dispose();
        _enumerator = null;
        Meter.Value = 0;
        Choices.IsEnabled = true;
        StopButton.IsEnabled = false;
        State.Text = key == "" ? "" : Texts[key];
    }

    private void OnClosedCheck(object? sender, EventArgs e)
    {
        _timer.Tick -= UpdateMeter;
        Finish("");
    }
}
