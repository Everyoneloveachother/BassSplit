using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace BassSplit.Audio;

/// <summary>
/// Shared memory between the UI process and the audio engine process.
///
/// Why two processes: a .NET garbage collection pauses every managed thread in its process. The UI
/// (WPF) allocates freely and its collections took 3-7 ms, longer than the 3 ms exclusive speaker
/// buffer, so they caused dropouts. The engine process allocates nothing in steady state, so it never
/// collects; the UI can do whatever it likes.
///
/// Layout: a control block the UI writes (plain fields, read every 10 ms), a status block the engine
/// writes under a seqlock, a meter the engine folds peaks into and the UI swaps out (Interlocked), and
/// two text blocks (devices JSON from the UI; status text and event log from the engine), each under
/// its own seqlock. Text changes are rare; only they allocate.
/// </summary>
public sealed unsafe class EngineLink : IDisposable
{
    public const int Magic = 0x42535031; // "BSP1"
    private const int Size = 1 << 20;
    private const int OffControl = 64, OffStatus = 1024, OffMeter = 4096;
    private const int OffDevices = 8192, DevicesChars = 8000;
    private const int OffText = 32768, TextChars = (Size - OffText - 16) / 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct Control
    {
        public int Mode, Mute, MonoSum, Exclusive, Shutdown, RelayEnabled, DumpRelay, Pad2;
        public double CrossoverHz, GainDb, AlignDelayMs;
        public int EqEnabled, TestSeq;
        public EqBlock Eq;                // band b: Hz, dB, Q at [3b], [3b+1], [3b+2]
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public int Seq;
        public int State, HasStats, Playing, OutputExclusive, Pad;
        public long Generation;           // changes whenever the engine builds a new pipeline
        public long Heartbeat;            // engine Environment.TickCount64
        public double CapturePacketMs, RenderPeriodMs, RenderBufferMs, RenderStreamLatencyMs;
        public double TargetLevelMs, LevelMs, DriftPpm, CorrectionPpm, ResamplerDelayMs;
        public double DelayMs, MarginMs, MaxPacketGapMs, LearnedDriftPpm;
        public long Underruns, OutputGlitches, Resyncs, IdleResumes, Discontinuities;
        public long Gc0, Gc1, Gc2;
        public double GcPauseMs;
        public int RelayState, RelayMuted;
        public double RelayExtraLatencyMs;
        public long RelayGlitches;
        public float RelayInPeak, RelayOutPeak;   // max over the last ~0.5 s (diagnostics)
        public long AllocBytes;           // managed bytes the engine process has allocated so far (must stay flat while audio runs)
        public double LastGcPauseMs;      // pause of the engine's most recent collection
        public int TestRunning, TestDoneSeq;  // room measurement sweep on the speakers
    }

    [System.Runtime.CompilerServices.InlineArray(PeakingEq.MaxBands * 3)]
    public struct EqBlock { private double _e; }

    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _base;

    private EngineLink(MemoryMappedFile mmf)
    {
        _mmf = mmf;
        _view = mmf.CreateViewAccessor(0, Size);
        byte* p = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _base = p + _view.PointerOffset;
    }

    /// <summary>UI side: creates the block (named, current session).</summary>
    public static EngineLink Create(string name)
    {
        var link = new EngineLink(MemoryMappedFile.CreateNew(name, Size, MemoryMappedFileAccess.ReadWrite));
        *(int*)link._base = Magic;
        return link;
    }

    /// <summary>Engine side: opens the block the UI created.</summary>
    public static EngineLink Open(string name)
    {
        var link = new EngineLink(MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite));
        if (*(int*)link._base != Magic) { link.Dispose(); throw new InvalidDataException("Engine link: bad header."); }
        return link;
    }

    public ref Control Ctl => ref *(Control*)(_base + OffControl);
    private Status* St => (Status*)(_base + OffStatus);

    // ---------- status (engine writes, UI reads) ----------

    public void WriteStatus(in Status s)
    {
        var p = St;
        int seq = p->Seq;
        Volatile.Write(ref p->Seq, seq + 1);   // odd: writing
        Thread.MemoryBarrier();
        var copy = s;
        copy.Seq = seq + 1;
        *p = copy;
        Thread.MemoryBarrier();
        Volatile.Write(ref p->Seq, seq + 2);   // even: stable
    }

    public bool TryReadStatus(out Status s)
    {
        var p = St;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            int a = Volatile.Read(ref p->Seq);
            if ((a & 1) != 0) { Thread.SpinWait(20); continue; }
            Thread.MemoryBarrier();
            s = *p;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref p->Seq) == a) return true;
        }
        s = default;
        return false;
    }

    // ---------- meter (engine folds in, UI takes) ----------

    private int* Meter => (int*)(_base + OffMeter);

    public void MeterAdd(float l, float r, float limMin)
    {
        Max(ref Meter[0], l);
        Max(ref Meter[1], r);
        Min(ref Meter[2], limMin);
    }

    public (float L, float R, float LimiterGain) MeterTake()
    {
        float l = BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref Meter[0], 0));
        float r = BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref Meter[1], 0));
        int lim = Interlocked.Exchange(ref Meter[2], BitConverter.SingleToInt32Bits(1f));
        float g = lim == 0 ? 1f : BitConverter.Int32BitsToSingle(lim); // 0 bits = never written
        return (l, r, g);
    }

    private static void Max(ref int slot, float v)
    {
        while (true)
        {
            int cur = Volatile.Read(ref slot);
            if (BitConverter.Int32BitsToSingle(cur) >= v) return;
            if (Interlocked.CompareExchange(ref slot, BitConverter.SingleToInt32Bits(v), cur) == cur) return;
        }
    }

    private static void Min(ref int slot, float v)
    {
        while (true)
        {
            int cur = Volatile.Read(ref slot);
            float c = cur == 0 ? 1f : BitConverter.Int32BitsToSingle(cur);
            if (c <= v) return;
            if (Interlocked.CompareExchange(ref slot, BitConverter.SingleToInt32Bits(v), cur) == cur) return;
        }
    }

    // ---------- text blocks ----------

    public int DevicesSeq => Volatile.Read(ref *(int*)(_base + OffDevices));
    public int TextSeq => Volatile.Read(ref *(int*)(_base + OffText));

    public void WriteDevices(string text) => WriteText(OffDevices, DevicesChars, text);
    public string? ReadDevices() => ReadText(OffDevices, DevicesChars);
    public void WriteEngineText(string text) => WriteText(OffText, TextChars, text);
    public string? ReadEngineText() => ReadText(OffText, TextChars);

    private void WriteText(int off, int cap, string text)
    {
        int* seq = (int*)(_base + off);
        int* len = seq + 1;
        char* chars = (char*)(_base + off + 8);
        if (text.Length > cap) text = text[^cap..];
        int s = *seq;
        Volatile.Write(ref *seq, s + 1);
        Thread.MemoryBarrier();
        *len = text.Length;
        fixed (char* src = text) Buffer.MemoryCopy(src, chars, cap * 2L, text.Length * 2L);
        Thread.MemoryBarrier();
        Volatile.Write(ref *seq, s + 2);
    }

    private string? ReadText(int off, int cap)
    {
        int* seq = (int*)(_base + off);
        for (int attempt = 0; attempt < 20; attempt++)
        {
            int a = Volatile.Read(ref *seq);
            if ((a & 1) != 0) { Thread.Sleep(0); continue; }
            Thread.MemoryBarrier();
            int n = Math.Clamp(*(seq + 1), 0, cap);
            string s = new((char*)(_base + off + 8), 0, n);
            Thread.MemoryBarrier();
            if (Volatile.Read(ref *seq) == a) return s;
        }
        return null;
    }

    public void Dispose()
    {
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _mmf.Dispose();
    }

    /// <summary>Text block format: fields separated by \u001F, events (newest last) by \n.</summary>
    public static string PackText(string message, string? source, string? output, string sourceFormat, string outputFormat, string relayMessage, IEnumerable<string> events)
    {
        var sb = new StringBuilder();
        sb.Append(message).Append('\u001F').Append(source).Append('\u001F').Append(output).Append('\u001F')
          .Append(sourceFormat).Append('\u001F').Append(outputFormat).Append('\u001F')
          .Append(relayMessage).Append('\u001F');
        sb.AppendJoin('\n', events);
        return sb.ToString();
    }
}
