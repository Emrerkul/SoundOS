using MultiAudioRouter.Audio;
using MultiAudioRouter.Models;
using MultiAudioRouter.Services;
using NAudio.Wave;

internal static class DeviceSafetyTest
{
    public static void Run(Action<bool,string> check)
    {
        // No sound card, audio client or microphone is opened by these tests.
        foreach (var side in Enum.GetValues<CheckSide>())
        {
            var probe = new ChannelCheck(48000, side, 2f);
            var samples = new float[72002];
            samples[0] = samples[^1] = 7;
            int read = probe.Read(samples, 1, 311);
            read += probe.Read(samples, 1 + read, 72000 - read);
            check(read == 72000 && probe.Read(samples, 1, 100) == 0 && samples[0] == 7 && samples[^1] == 7,
                $"bounded {side} probe with offset");
            float left = 0, right = 0;
            for (int i=1; i<72001; i+=2)
            {
                left = Math.Max(left,Math.Abs(samples[i]));
                right = Math.Max(right,Math.Abs(samples[i+1]));
            }
            check((side == CheckSide.Right ? left == 0 : left is > .039f and <= .04f)
                && (side == CheckSide.Left ? right == 0 : right is > .039f and <= .04f),
                $"channel isolation and amplitude ceiling {side}");
            check(samples[1]==0 && samples[2]==0 && samples[71999]==0 && samples[72000]==0, $"zero edges {side}");
        }
        var silent = new ChannelCheck(44100,CheckSide.Both,0);
        var block = new float[1024];
        silent.Read(block,0,block.Length);
        check(block.All(x=>x==0) && silent.Peak==0,"muted channel check stays silent");

        var fade = new StartupFade(new Step());
        var data = new float[24012];
        fade.Read(data,0,6000);
        fade.Read(data,6000,data.Length-6000);
        check(data[8]==0 && data[10]>0 && data[24008]==1,"fade waits for first signal and ends at unity");
        check(Enumerable.Range(1,12005).All(i=>data[2*i]>=data[2*i-2] && data[2*i]==data[2*i+1]),
            "monotonic fade preserves stereo balance across reads");
        check(Math.Abs(data[12008]-.5f)<.0001f,"250 ms fade midpoint");

        static AudioDeviceInfo Dev(string id,bool isDefault) => new()
        {
            Id=id,FriendlyName="Same",IsDefault=isDefault,SampleRate=48000,Channels=2,DeviceType=AudioDeviceType.Headphones
        };
        var source=Dev("Headphones",false);
        var speakers=Dev("Speakers",true);
        var guard=new DeviceTransition();
        check(guard.Resolve([source,speakers],null)==speakers,"initial selection uses default");
        check(guard.Resolve([source,speakers],"HEADPHONES")==source,"source identity survives default changes");
        check(guard.Resolve([speakers],source.Id)==null && guard.Paused,"never fall back to speakers on source loss");
        check(guard.Resolve([],null)==null && guard.Resolve([speakers],null)==null,"repeated changes retain missing id");
        check(guard.Resolve([speakers,source],null)==source && guard.Paused,"source return requires confirmation");
        guard.ConfirmSelection();
        check(!guard.Paused && guard.WaitingFor==null,"manual selection clears pause");
        check(new DeviceTransition().Resolve([speakers],"old-id")==null,"missing startup source blocks automatic playback");
    }

    private sealed class Step : ISampleProvider
    {
        private int _index;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000,2);
        public int Read(float[] buffer,int offset,int count)
        {
            for(int i=0;i<count;i++)buffer[offset+i]=_index++<8?0:1;
            return count;
        }
    }
}
