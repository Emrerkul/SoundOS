using System.Text.Json;
using MultiAudioRouter.Services;

internal static class DiagnosticsTest
{
    public static void Run(Action<bool,string> check)
    {
        var settings=new AppSettings();
        check(DiagnosticRules.ConfigurationValid(settings),"default diagnostic configuration");
        settings.DeviceStates["saved"]=new SavedDeviceProfile{Pan=5};
        check(!DiagnosticRules.ConfigurationValid(settings),"out of range profile detected");
        settings.DeviceStates.Clear();
        settings.MasterVolumePercent=101;
        check(!DiagnosticRules.ConfigurationValid(settings),"invalid master volume detected");
        var history=new DiagnosticHistory();
        for(int i=0;i<150;i++) history.Add(DiagnosticEvent.OutputError);
        check(history.Items.Count==100, "bounded diagnostic events");
        history.Clear();
        check(history.Items.Count==0, "clear event log");
        var tracker=new EndpointHistory();
        tracker.Refresh(["a","b"]);
        tracker.Refresh(["A","b"]);
        check(tracker.Returns("a")==0,"refresh does not count as reconnect");
        tracker.Refresh(["b"]);
        tracker.Refresh(["a","b"]);
        check(tracker.Returns("A")==1 && tracker.Returns("b")==0,"count only device returns observed this session");
        var buffer=new BufferHistory();
        check(buffer.Observe(0,22)==0,"ignore preexisting buffer underruns");
        check(buffer.Observe(2,25)==3,"detect recent underruns");
        check(buffer.Observe(62,26)==1,"expire old underruns");
        check(buffer.Observe(63,0)==0,"new stream resets underrun baseline");
        var window=new ResourceHistory();
        for(int i=0;i<90;i++)window.Add(i,10,100+i*2);
        check(window.Items.Count==60 && window.Growing,"60 second rolling RAM trend");
        window.Add(160,0,50);
        check(!window.Growing && window.Items.Count==1,"no trend after gap");
        check(DiagnosticRules.Cpu(1000,1000,4)==25 && DiagnosticRules.Cpu(100,0,1)==0,"process CPU normalized");
        var d=new DiagnosticDevice(1,"Bluetooth",48000,2,true,false,true,false,25,48,9,4,1,false,null);
        var report=new DiagnosticReport("1.3","Windows",12,54,true,1,22,false,false,false,false,
            [d],new(false,false,false,0,0,0,0,0,0,0),true,false,false,[],[]);
        var failed=DiagnosticRules.Analyze(report with { Devices=[], ScanFailed=true, SourceMissing=true });
        check(failed.Contains(Finding.ScanError) && !failed.Contains(Finding.NoDevices) &&
            !failed.Contains(Finding.Source),"failed scan cannot report disconnected devices");
        check(DiagnosticRules.Analyze(report with { Devices=[] }).Contains(Finding.NoDevices),
            "successful empty scan reports no devices");
        check(DiagnosticRules.Analyze(report).Contains(Finding.Bluetooth),"Bluetooth suggestion");
        check(!DiagnosticRules.Analyze(report with { Devices=[d with {Recent=0}] }).Contains(Finding.Bluetooth),"old underruns are not new issues");
        check(DiagnosticRules.Analyze(report with { SourceMissing=true,Muted=true,Network=false })
            .IsSupersetOf([Finding.Source,Finding.Muted,Finding.Network]),"actionable local checks");
        check(DiagnosticRules.Analyze(report with { Lan=report.Lan with { Retry=true } }).Contains(Finding.Retry),"LAN retry advice");
        var named=report with { Devices=[d with { Name="private-test-name" }] };
        foreach(bool json in new[]{true,false})
        {
            var safe=DiagnosticExport.Render(named,false,json);
            check(!safe.Contains("private-test-name") && !safe.Contains("HostPin") && !safe.Contains("DeviceId") &&
                !safe.Contains("HostCode") && !safe.Contains("HostIp") && safe.Contains("48000"),"anonymous export "+json);
            check(DiagnosticExport.Render(named,true,json).Contains("private-test-name"),"opt-in device names "+json);
            if(json)check(JsonDocument.Parse(safe).RootElement.GetProperty("Devices").GetArrayLength()==1,"valid JSON report");
        }
    }
}
