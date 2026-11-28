using NAudio.CoreAudioApi;

namespace BassSplit.Audio;

/// <summary>
/// Event-driven output to the speaker device (exclusive when allowed, else shared). Keeps only a
/// small, fixed amount queued in the device and fills it from <see cref="RenderCore"/>.
/// </summary>
internal sealed class SpeakerRenderer : IDisposable
{
    private const int MaxBlock = 1024;

    private readonly RenderStream _stream;
    private readonly AutoResetEvent _event = new(false);
    private readonly ICaptureSource _source;
    private readonly PipelineStats _stats;
    private readonly Action<Exception> _onFault;
    private readonly RenderCore _core;
    private readonly float[] _block = new float[MaxBlock * 2];
    private readonly double _outRate;
    private Thread? _thread;
    private volatile bool _stop;
    private int _targetPadding;       // shared mode: output frames kept queued in the device buffer

    public SpeakerRenderer(MMDevice device, StereoRing ring, ICaptureSource source, EngineParams p,
        PipelineStats stats, double initialDriftPpm, bool exclusive, Action<Exception> onFault)
    {
        _source = source;
        _stats = stats;
        _onFault = onFault;
        _stream = new RenderStream(device.ID, allowLowLatency: true, _event.SafeWaitHandle.DangerousGetHandle(), tryExclusive: exclusive);
        Format = _stream.Format;
        _outRate = Format.Rate;
        int period = _stream.PeriodFrames;
        // Shared: one engine period plus a cushion for scheduling jitter.
        // Exclusive: the device double-buffers; we always hand over exactly one period.
        _targetPadding = _stream.Exclusive ? period
            : Math.Min(_stream.BufferSize, period + Math.Max(period / 2, (int)(0.003 * _outRate)));
        _core = new RenderCore(source.Format.Rate, _outRate, period, ring, p, stats, initialDriftPpm);

        _stats.OutputFormat = $"{Format} ({_stream.Describe})";
        _stats.RenderPeriodMs = period * 1000.0 / _outRate;
        _stats.RenderBufferMs = _targetPadding * 1000.0 / _outRate;
        _stats.RenderStreamLatencyMs = _stream.StreamLatencyHns / 10_000.0;
        _stats.OutputExclusive = _stream.Exclusive;
    }

    public SampleFormat Format { get; }

    public double LearnedDriftPpm => _core.LearnedDriftPpm;

    public void Start()
    {
        // Pre-roll one buffer of silence (required in exclusive event mode, a cushion in shared).
        _stream.GetBuffer(_targetPadding);
        _stream.Release(_targetPadding, silent: true);
        _thread = new Thread(Run) { Name = "BassSplit.Render", IsBackground = true, Priority = ThreadPriority.Highest };
        _stream.Start();
        _thread.Start();
    }

    private void Run()
    {
        var mmcss = Native.EnterMmcss();
        int missedEvents = 0;
        long lastEvent = 0;
        long periodHns = (long)(_stats.RenderPeriodMs * 10_000);
        try
        {
            while (!_stop)
            {
                if (!_event.WaitOne(500))
                {
                    // The engine stopped asking for data: device is gone or wedged.
                    if (++missedEvents >= 4) throw new InvalidOperationException("Output device stopped requesting audio.");
                    continue;
                }
                missedEvents = 0;
                if (_stop) break;
                long now = Native.Now100ns();

                int space;
                if (_stream.Exclusive)
                {
                    // Woke more than a period late: the device replayed or skipped a buffer.
                    if (lastEvent != 0 && now - lastEvent > periodHns * 2 && _core.Playing)
                    {
                        _stats.OutputGlitches++;
                        _stats.Log($"output glitch: render thread woke {(now - lastEvent) / 10_000.0:F1} ms after the previous event " +
                                   $"(GCs gen0/1/2 so far {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)})");
                    }
                    space = _targetPadding;
                }
                else
                {
                    int padding = _stream.Padding;
                    if (padding == 0 && _core.Playing)
                    {
                        // We were late and the device ran dry: allow the output queue 1 ms more.
                        _targetPadding = Math.Min(_stream.BufferSize, _targetPadding + (int)(0.001 * _outRate));
                        _stats.RenderBufferMs = _targetPadding * 1000.0 / _outRate;
                        _stats.OutputGlitches++;
                        _stats.Log($"output glitch: shared output ran dry; queue -> {_stats.RenderBufferMs:F1} ms " +
                                   $"(GCs gen0/1/2 so far {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)})");
                    }
                    space = _targetPadding - padding;
                }
                lastEvent = now;

                while (space > 0)
                {
                    int n = Math.Min(space, MaxBlock);
                    var block = _block.AsSpan(0, n * 2);
                    _core.Fill(block, n, Native.Now100ns(), _source.LastPacketTime, _source.LastPacketFrames);
                    IntPtr dst = _stream.GetBuffer(n);
                    Format.FromStereo(block, dst, n);
                    _stream.Release(n);
                    space -= n;
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stop) _onFault(ex);
        }
        finally
        {
            Native.LeaveMmcss(mmcss);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _event.Set();
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(1000);
        _stream.Dispose();
        _event.Dispose();
    }
}
