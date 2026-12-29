using MultiAudioRouter.Audio;
using MultiAudioRouter.Services;
using MultiAudioRouter.ViewModels;

internal static class MasterVolumeTest
{
    public static void Run(Action<bool,string> check)
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{}")!;
        int changes = 0;
        var master = new MasterVolumeViewModel(settings.MasterVolumePercent,settings.MasterMuted,()=>changes++);
        check(master.Scale(2f)==2f && !settings.MiniPanelPinned, "legacy master defaults to unity and panel unpinned");
        master.Percent = 50;
        check(master.Scale(.8f)==.4f && master.Scale(.6f)==.3f, "relative output volumes preserved");
        check(master.Scale(2f)==1f && master.Scale(0)==0, "boost and silent endpoints scale correctly");
        master.ToggleMuteCommand.Execute(null);
        check(master.Scale(1)==0 && master.Percent==50, "mute preserves master level");
        master.Percent=75;
        check(master.Scale(2)==0, "adjusting while muted stays silent");
        master.ToggleMuteCommand.Execute(null);
        check(master.Scale(2)==1.5f && changes==4, "unmute uses latest master level");
        master.Percent = -1;
        check(master.Scale(2)==0, "master lower bound");
        master.Percent = 120;
        check(master.Scale(2)==2 && master.Percent==100, "master cannot double boost");
        var raw = new OutputDeviceSettings(1.5f,true,125,.5f,true,true,new float[10]);
        OutputDeviceSettings sent=default;
        float updated=-1;
        master.Percent=50;
        bool ok = master.Enable("A",raw,(_,s)=>{sent=s;master.Percent=20;return true;},(_,v)=>updated=v);
        check(ok && sent==raw with {Volume=.75f} && raw.Volume==1.5f,"master preserves device mute, DSP and raw levels");
        check(Math.Abs(updated-.3f)<.0001f, "level change during output startup applied");
        master.IsMuted=true;
        master.Enable("B",raw,(_,s)=>{sent=s;return true;},(_,_)=>{});
        check(sent.Volume==0, "new or reconnected output respects master mute");
        check(!master.Enable("C",raw,(_,_)=>false,(_,_)=>throw new Exception()), "failed output activation propagated");
    }
}
