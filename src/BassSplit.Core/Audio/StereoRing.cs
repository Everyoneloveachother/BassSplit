namespace BassSplit.Audio;

/// <summary>
/// Lock-free single-producer / single-consumer ring of interleaved stereo float frames.
/// Producer: capture thread. Consumer: render thread.
/// </summary>
public sealed class StereoRing
{
    private readonly float[] _buf;
    private readonly int _mask;      // in frames
    private long _write;             // total frames written (producer owned)
    private long _read;              // total frames read (consumer owned)

    public StereoRing(int minFrames)
    {
        int n = 1;
        while (n < minFrames) n <<= 1;
        _buf = new float[n * 2];
        _mask = n - 1;
        Capacity = n;
    }

    public int Capacity { get; }

    public int Available => (int)(Volatile.Read(ref _write) - Volatile.Read(ref _read));

    public int Free => Capacity - Available;

    /// <summary>Producer: get the (up to two) regions for writing <paramref name="frames"/> frames, then call CommitWrite.</summary>
    public Span<float> GetWriteSpan(int frames, out Span<float> second)
    {
        long w = _write;
        int start = (int)(w & _mask);
        int first = Math.Min(frames, Capacity - start);
        second = _buf.AsSpan(0, (frames - first) * 2);
        return _buf.AsSpan(start * 2, first * 2);
    }

    public void CommitWrite(int frames) => Volatile.Write(ref _write, _write + frames);

    public void Read(Span<float> dst, int frames)
    {
        long rd = _read;
        int start = (int)(rd & _mask);
        int first = Math.Min(frames, Capacity - start);
        _buf.AsSpan(start * 2, first * 2).CopyTo(dst);
        if (frames > first) _buf.AsSpan(0, (frames - first) * 2).CopyTo(dst.Slice(first * 2));
        Volatile.Write(ref _read, rd + frames);
    }

    /// <summary>Consumer: discard frames.</summary>
    public void Skip(int frames) => Volatile.Write(ref _read, _read + frames);

    /// <summary>Consumer: drop everything currently buffered.</summary>
    public void Clear() => Volatile.Write(ref _read, Volatile.Read(ref _write));
}
