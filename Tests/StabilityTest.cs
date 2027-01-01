using MultiAudioRouter.Audio;
using MultiAudioRouter.Services;
using NAudio.Wave;

internal static class StabilityTest
{
    public static async Task Run(Action<bool,string> check)
    {
        check(AudioSelfTest.Run(), "offline update audio pipeline");
        check(!AudioSelfTest.Valid([0,0]) && !AudioSelfTest.Valid([float.NaN,-.25f]) &&
            !AudioSelfTest.Valid([-.25f,.25f]), "update rejects silent, invalid and swapped channels");
        var settings = new AppSettings();
        check(!StartupService.TryChange(true, settings, _ => false) && !settings.StartWithWindows,
            "failed startup registration leaves preference off");
        check(StartupService.TryChange(true, settings, enabled => enabled) &&
            !StartupService.TryChange(false, settings, _ => false) && settings.StartWithWindows,
            "failed startup removal preserves previous preference");
        var queue = new RefreshQueue();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task Refresh() => ++calls == 1 ? release.Task : Task.CompletedTask;
        var first = queue.RequestAsync(Refresh);
        for (int i = 0; i < 50; i++) await queue.RequestAsync(Refresh);
        check(calls == 1, "one device scan at a time");
        release.SetResult();
        await first;
        check(calls == 2, "burst during scan schedules one follow-up");
        await queue.RequestAsync(Refresh);
        check(calls == 3, "idle refresh starts immediately");
        TestPcm(check);
        TestLocales(check);
    }

    private static void TestLocales(Action<bool,string> check)
    {
        var app = typeof(AppSettings).Assembly;
        Dictionary<string,string> Load(string file)
        {
            using var stream = app.GetManifestResourceStream(file)!;
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(stream)!;
        }
        var en = Load("SoundOS.Locales.en.json");
        static string Slots(string text) => string.Join(",", System.Text.RegularExpressions.Regex
            .Matches(text, @"\{\d+\}").Select(m => m.Value).Order());
        var files = app.GetManifestResourceNames().Where(n => n.StartsWith("SoundOS.Locales.")).ToArray();
        check(files.Length >= 40, "embedded language count");
        foreach (string file in files)
        {
            var locale = Load(file);
            check(en.All(x => locale.TryGetValue(x.Key, out var text) && !string.IsNullOrWhiteSpace(text)
                && Slots(x.Value) == Slots(text)), file + " keys and placeholders");
        }
    }

    private static void TestPcm(Action<bool,string> check)
    {
        byte[] scratch = [];
        foreach (int bits in new[] {16,24,32})
        {
            var fmt = new WaveFormat(48000,bits,2);
            byte[] source = new byte[bits / 8 * 4 + 1];
            short[] values = [short.MinValue,short.MaxValue,-1,12345];
            for (int i = 0; i < 4; i++)
                BitConverter.TryWriteBytes(source.AsSpan((i+1)*bits/8-2),values[i]);
            var pcm = LanPcm.Convert(fmt, source, ref scratch);
            check(pcm.SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan())),
                $"DeviceConnect PCM{bits} signed stereo and partial frame");
        }
        var ext = new WaveFormatExtensible(48000,24,1);
        check(LanPcm.Convert(ext, [0,0,64], ref scratch).SequenceEqual(new byte[]{0,64}),
            "extensible PCM24 mono");
        var ieee = new WaveFormatExtensible(48000,32,2);
        check(BitConverter.ToInt16(LanPcm.Convert(ieee, [0,0,128,63,0,0,0,0], ref scratch)) == 32767,
            "extensible float32");
        // A 32-bit extensible container can carry PCM, even though NAudio defaults to float.
        var ptr = WaveFormat.MarshalToPtr(ieee);
        try
        {
            System.Runtime.InteropServices.Marshal.WriteInt32(ptr, 24, 1);
            var integer = WaveFormat.MarshalFromPtr(ptr);
            check(BitConverter.ToInt16(LanPcm.Convert(integer, [0,0,0,64,0,0,0,0], ref scratch)) == 16384,
                "extensible PCM32 is not float");
            System.Runtime.InteropServices.Marshal.WriteInt32(ptr, 24, 99);
            check(!LanPcm.Supports(WaveFormat.MarshalFromPtr(ptr)), "reject unknown extensible subtype");
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }
        var surround = new WaveFormat(48000,32,6);
        byte[] frame = new byte[24];
        frame[11] = 64;
        var mixed = LanPcm.Convert(surround,frame,ref scratch);
        check(mixed.Length==4 && BitConverter.ToInt16(mixed)>0 &&
            mixed[..2].SequenceEqual(mixed[2..]),"DeviceConnect center to stereo");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0;i<10000;i++) LanPcm.Convert(surround,frame,ref scratch);
        check(GC.GetAllocatedBytesForCurrentThread()==before,"DeviceConnect reuses PCM scratch buffer");
    }
}
