using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace MultiAudioRouter.Audio;

internal static class LanPcm
{
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid Float = new("00000003-0000-0010-8000-00aa00389b71");

    private static bool IsFloat(WaveFormat f) => f.Encoding == WaveFormatEncoding.IeeeFloat ||
        f is WaveFormatExtensible ext && ext.SubFormat == Float;

    internal static bool Supports(WaveFormat f) =>
        f.Channels is >= 1 and <= 32 && f.BlockAlign == f.Channels * (f.BitsPerSample / 8) &&
        (IsFloat(f) ? f.BitsPerSample == 32 :
            (f.Encoding == WaveFormatEncoding.Pcm || f is WaveFormatExtensible ext && ext.SubFormat == Pcm)
            && f.BitsPerSample is 16 or 24 or 32);

    // WASAPI supplies whole frames. Preserve the high 16 bits of signed little-endian
    // PCM, including 24 valid bits left-aligned in a 32-bit container.
    internal static ReadOnlySpan<byte> Convert(WaveFormat format, ReadOnlySpan<byte> input, ref byte[] scratch)
    {
        if (!Supports(format)) throw new NotSupportedException(format.ToString());
        int channels = format.Channels, width = format.BitsPerSample / 8;
        int frames = input.Length / format.BlockAlign;
        int bytes = frames * Math.Min(channels, 2) * 2;
        if (width == 2 && channels <= 2) return input[..bytes];
        if (scratch.Length < bytes) scratch = new byte[bytes];
        var output = MemoryMarshal.Cast<byte, short>(scratch.AsSpan(0, bytes));
        Span<float> frame = stackalloc float[channels];
        bool floating = IsFloat(format);
        int pos = 0, dest = 0;
        for (int i = 0; i < frames; i++)
        {
            for (int c = 0; c < channels; c++, pos += width)
            {
                if (floating)
                {
                    float sample = BinaryPrimitives.ReadSingleLittleEndian(input[pos..]);
                    frame[c] = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) * 32767f : 0;
                }
                else frame[c] = BinaryPrimitives.ReadInt16LittleEndian(input[(pos + width - 2)..]);
            }
            var (left, right) = ChannelMix.Stereo(frame);
            output[dest++] = (short)Math.Clamp(left, short.MinValue, short.MaxValue);
            if (channels > 1) output[dest++] = (short)Math.Clamp(right, short.MinValue, short.MaxValue);
        }
        return scratch.AsSpan(0, bytes);
    }
}
