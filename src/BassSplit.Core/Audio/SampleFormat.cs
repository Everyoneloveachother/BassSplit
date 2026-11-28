using NAudio.Wave;

namespace BassSplit.Audio;

public enum SampleKind { Float32, Int16, Int24, Int32 }

/// <summary>Describes a WASAPI mix format and converts between it and internal stereo float.</summary>
public sealed class SampleFormat
{
    private static readonly Guid SubtypeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    public SampleFormat(WaveFormat wf)
    {
        Wave = wf;
        Rate = wf.SampleRate;
        Channels = wf.Channels;
        BlockAlign = wf.BlockAlign;
        bool isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat
            || (wf is WaveFormatExtensible ext && ext.SubFormat == SubtypeFloat);
        bool isPcm = wf.Encoding == WaveFormatEncoding.Pcm
            || (wf is WaveFormatExtensible ext2 && ext2.SubFormat == SubtypePcm);
        Kind = (isFloat, wf.BitsPerSample) switch
        {
            (true, 32) => SampleKind.Float32,
            (false, 16) when isPcm => SampleKind.Int16,
            (false, 24) when isPcm => SampleKind.Int24,
            (false, 32) when isPcm => SampleKind.Int32,
            _ => throw new NotSupportedException($"Unsupported mix format: {wf.Encoding} {wf.BitsPerSample}-bit"),
        };
    }

    public WaveFormat Wave { get; }
    public int Rate { get; }
    public int Channels { get; }
    public int BlockAlign { get; }
    public SampleKind Kind { get; }

    public override string ToString() => $"{Rate} Hz, {Channels} ch, {Kind}";

    /// <summary>Device buffer (N channels) to stereo float. Mono is duplicated; channels beyond 2 are ignored.</summary>
    public unsafe void ToStereo(IntPtr src, Span<float> dst, int frames)
    {
        int ch = Channels;
        int r = ch > 1 ? 1 : 0;
        switch (Kind)
        {
            case SampleKind.Float32:
            {
                float* p = (float*)src;
                for (int i = 0; i < frames; i++, p += ch) { dst[i * 2] = p[0]; dst[i * 2 + 1] = p[r]; }
                break;
            }
            case SampleKind.Int16:
            {
                short* p = (short*)src;
                const float s = 1f / 32768f;
                for (int i = 0; i < frames; i++, p += ch) { dst[i * 2] = p[0] * s; dst[i * 2 + 1] = p[r] * s; }
                break;
            }
            case SampleKind.Int32:
            {
                int* p = (int*)src;
                const float s = 1f / 2147483648f;
                for (int i = 0; i < frames; i++, p += ch) { dst[i * 2] = p[0] * s; dst[i * 2 + 1] = p[r] * s; }
                break;
            }
            case SampleKind.Int24:
            {
                byte* p = (byte*)src;
                const float s = 1f / 8388608f;
                for (int i = 0; i < frames; i++, p += BlockAlign)
                {
                    dst[i * 2] = Read24(p) * s;
                    dst[i * 2 + 1] = Read24(p + r * 3) * s;
                }
                break;
            }
        }
    }

    /// <summary>Stereo float to device buffer. Extra device channels get silence; a mono device gets (L+R)/2.</summary>
    public unsafe void FromStereo(ReadOnlySpan<float> src, IntPtr dst, int frames)
    {
        int ch = Channels;
        new Span<byte>((void*)dst, frames * BlockAlign).Clear();
        for (int i = 0; i < frames; i++)
        {
            float l = src[i * 2], r = src[i * 2 + 1];
            if (ch == 1) { l = (l + r) * 0.5f; }
            byte* frame = (byte*)dst + i * BlockAlign;
            Write(frame, 0, l);
            if (ch > 1) Write(frame, 1, r);
        }
    }

    private unsafe void Write(byte* frame, int c, float v)
    {
        if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
        switch (Kind)
        {
            case SampleKind.Float32: ((float*)frame)[c] = v; break;
            case SampleKind.Int16: ((short*)frame)[c] = (short)Math.Round(v * 32767f); break;
            case SampleKind.Int32: ((int*)frame)[c] = (int)Math.Round(v * 2147483392.0); break;
            case SampleKind.Int24:
            {
                int x = (int)Math.Round(v * 8388607f);
                byte* p = frame + c * 3;
                p[0] = (byte)x; p[1] = (byte)(x >> 8); p[2] = (byte)(x >> 16);
                break;
            }
        }
    }

    private static unsafe int Read24(byte* p) => (p[0] | (p[1] << 8) | ((sbyte)p[2] << 16));
}
