namespace BassSplit.Audio;

public enum SplitMode { Bass = 0, Full = 1, Off = 2 }

public enum EngineState { Off, Starting, Running, Waiting, Error }

/// <summary>
/// Live parameters, written by the UI thread and read by the render thread every block.
/// Plain fields: torn reads are harmless (every value is smoothed before use).
/// </summary>
public sealed class EngineParams
{
    public volatile int Mode = (int)SplitMode.Bass;
    public double CrossoverHz = 100;
    public double GainDb = 0;
    public volatile bool Mute;
    public volatile bool MonoSum = true;
    /// <summary>
    /// Alignment delay for the speakers, in ms. In bass mode the crossover's own group delay is
    /// subtracted automatically, so alignment holds when switching modes or moving the crossover.
    /// </summary>
    public double AlignDelayMs = 0;

    /// <summary>Room correction: up to <see cref="PeakingEq.MaxBands"/> bell filters (Hz, dB, Q; Hz 0 = unused). Off = all bands glide to 0 dB.</summary>
    public volatile bool EqEnabled;
    public readonly double[] EqHz = new double[PeakingEq.MaxBands], EqDb = new double[PeakingEq.MaxBands], EqQ = new double[PeakingEq.MaxBands];
    /// <summary>Room measurement: each new value plays one <see cref="RoomSweep"/> on the speakers (see <see cref="SpeakerDsp"/>).</summary>
    public volatile int TestSeq;

    public SplitMode SplitMode => (SplitMode)Mode;
}

/// <summary>Counters and measurements published by the audio threads (approximate, lock-free).</summary>
public sealed class PipelineStats
{
    public string SourceFormat = "";
    public string OutputFormat = "";
    public double CapturePacketMs;
    public double RenderPeriodMs;
    public double RenderBufferMs;        // target padding we keep queued in the output device buffer
    public double RenderStreamLatencyMs; // IAudioClient::GetStreamLatency on the output
    public bool OutputExclusive;
    public double TargetLevelMs;         // ring target (input side)
    public double LevelMs;               // smoothed ring level
    public double DriftPpm;              // learned clock offset
    public double CorrectionPpm;         // current ratio correction
    public long Underruns;               // ring ran dry while the source was still delivering audio
    public long OutputGlitches;          // output device queue found empty (render thread late)
    public long Resyncs;                 // overflow corrections (level far above target)
    public long IdleResumes;             // source went quiet (no packets) and came back
    public long Discontinuities;         // WASAPI capture discontinuity flags
    public volatile bool Playing;        // false while priming / idle
    public double DelayMs;               // alignment delay currently applied (after crossover compensation)
    public double MarginMs;              // current jitter margin inside the ring target
    public double MaxPacketGapMs;        // longest gap between capture packets while the source was active
    public volatile bool TestRunning;    // a room measurement sweep is playing on the speakers
    public volatile int TestDoneSeq;     // last sweep that played to the end

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _events = new();

    /// <summary>Records a rare event (underrun, gap, resync) for diagnosis. Allocates; never call per block.</summary>
    public void Log(string what)
    {
        Interlocked.Increment(ref _eventCount);
        _events.Enqueue($"{EventStamp.Now()} {what}");
        while (_events.Count > 60) _events.TryDequeue(out _);
    }

    public string[] Events => _events.ToArray();
    private long _eventCount;
    /// <summary>Number of events logged so far (lets another thread notice new events without allocating).</summary>
    public long EventCount => Interlocked.Read(ref _eventCount);
    public double ResamplerDelayMs;
    public readonly OutputMeter Meter = new();

    /// <summary>
    /// Estimated software delay, source mix -> speaker device. A captured packet becomes available
    /// all at once, so audio waits (level - one packet) in the ring, then the resampler kernel, then
    /// the queued output buffer. Excludes both DACs' own delays (the source DAC's delay hides part
    /// of this) and the crossover's group delay in bass mode. The Lab "acoustic" test measures the
    /// real audible offset.
    /// </summary>
    public double EstimatedLatencyMs => Math.Max(0, LevelMs - CapturePacketMs) + ResamplerDelayMs + RenderBufferMs + RenderStreamLatencyMs;
    // LevelMs already contains DelayMs (the delay is held as extra buffered audio).
}

/// <summary>
/// Speaker output levels for the UI meter. The render thread folds each block in; the UI takes and
/// resets the values each frame. Unsynchronised on purpose: a lost or repeated peak is invisible.
/// </summary>
public sealed class OutputMeter
{
    private float _peakL, _peakR, _limMin = 1f;

    public void Add(float peakL, float peakR, float limMin)
    {
        if (peakL > _peakL) _peakL = peakL;
        if (peakR > _peakR) _peakR = peakR;
        if (limMin < _limMin) _limMin = limMin;
    }

    /// <summary>Peaks (linear) and the lowest limiter gain since the last call.</summary>
    public (float L, float R, float LimiterGain) Take() =>
        (Interlocked.Exchange(ref _peakL, 0f), Interlocked.Exchange(ref _peakR, 0f), Interlocked.Exchange(ref _limMin, 1f));
}

public sealed record EngineStatus(
    EngineState State,
    string Message,
    string? SourceName,
    string? OutputName,
    PipelineStats? Stats);

/// <summary>What the speaker renderer pulls from: endpoint loopback or process-excluding loopback.</summary>
internal interface ICaptureSource : IDisposable
{
    SampleFormat Format { get; }
    double DevicePeriodMs { get; }
    StereoRing Ring { get; }
    long LastPacketTime { get; }
    int LastPacketFrames { get; }
    void Start();
}

/// <summary>Every packet (stereo interleaved) with its arrival time, on the capture thread.</summary>
internal delegate void PacketTap(ReadOnlySpan<float> stereo, long arrival100ns);

/// <summary>What the app relay pulls from: loopback of the silent device the app plays to, or process loopback.</summary>
internal interface IRelayInput : ICaptureSource
{
    /// <summary>Peak level of the captured audio since the last call (linear, 0..1).</summary>
    float TakePeak();
    PacketTap? Tap { get; set; }
}

/// <summary>
/// Timestamp at the start of every event-log line. It carries the date so that the merged logs (engine,
/// pipeline, relay, host) sort as plain text across midnight, and so a line still says when it happened
/// after the app has run for days.
/// </summary>
public static class EventStamp
{
    public const string Format = "yyyy-MM-dd HH:mm:ss.fff";
    public const int Length = 23;
    public static string Now() => DateTime.Now.ToString(Format, System.Globalization.CultureInfo.InvariantCulture);
}
