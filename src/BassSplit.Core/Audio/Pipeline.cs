using NAudio.CoreAudioApi;

namespace BassSplit.Audio;

/// <summary>One running capture -> ring -> render chain for a fixed pair of devices and formats.
/// Any device or format change tears the whole pipeline down; the engine builds a new one.</summary>
internal sealed class Pipeline : IDisposable
{
    private readonly LoopbackCapture _capture;
    private readonly SpeakerRenderer _renderer;
    private volatile Exception? _fault;

    public Pipeline(MMDevice source, MMDevice output, EngineParams p, double initialDriftPpm, bool exclusive, Action onFault)
    {
        Stats = new PipelineStats();
        void Fault(Exception ex) { _fault ??= ex; onFault(); }

        _capture = new LoopbackCapture(source, Stats, Fault);
        Stats.SourceFormat = _capture.Format.ToString();
        Stats.CapturePacketMs = _capture.DevicePeriodMs;
        try
        {
            _renderer = new SpeakerRenderer(output, _capture.Ring, _capture, p, Stats, initialDriftPpm, exclusive, Fault);
        }
        catch
        {
            _capture.Dispose();
            throw;
        }
    }

    public PipelineStats Stats { get; }
    public Exception? Fault => _fault;
    public double LearnedDriftPpm => _renderer.LearnedDriftPpm;

    private AppRelay? _relay;
    private AppRelay.Tap? _tap;

    /// <summary>Subtract this relay's audio from the speaker feed (null: stop).</summary>
    public void AttachRelay(AppRelay? relay)
    {
        if (ReferenceEquals(relay, _relay)) return;
        _capture.Relay = null;
        if (_relay != null && _tap != null) _relay.Detach(_tap);
        _relay = relay;
        _tap = relay?.Attach();
        _capture.Relay = _tap;
    }

    public void Start()
    {
        _renderer.Start();
        _capture.Start();
    }

    public void Dispose()
    {
        AttachRelay(null);
        _capture.Dispose();
        _renderer.Dispose();
    }
}
