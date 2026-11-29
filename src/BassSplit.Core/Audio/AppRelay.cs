using NAudio.CoreAudioApi;

namespace BassSplit.Audio;

/// <summary>
/// Keeps one app (Discord) in the headphones but off the speakers, without delaying the speakers.
///
/// The app's output device is set to a silent device. This relay captures the app on its own and plays it
/// into the source device (K7) through an ordinary shared stream, so the user still hears it in the
/// headphones. Capture is ordinary loopback of the silent device the app plays to (fast: one engine period),
/// or, while that device is unknown, process loopback of the app (works whatever device it plays to, but
/// Windows adds a fixed ~40 ms to it). Every sample written
/// is kept with its stream position. The source loopback the speakers are fed from is an exact float sum
/// of all streams (measured: residual -174 dBFS), so <see cref="Tap"/> subtracts the relay's own samples
/// from it bit-exactly at the right offset.
///
/// The offset (loopback frame index - relay stream position) is constant while neither stream glitches:
/// each engine pass adds the same number of frames to both. It is computed from the relay's audio clock
/// and the loopback packet timestamps, then snapped to the engine-pass grid (both streams start on a pass
/// boundary). Measured: the clock estimate lands ~50 frames from the truth, the grid is 480.
///
/// Shared mode only, never the low-latency mode (that would change the K7's engine period for every app).
/// </summary>
internal sealed class AppRelay : IDisposable
{
    private const int HistFrames = 1 << 16;     // 1.37 s at 48 kHz of written audio kept for subtraction
    private const int Mask = HistFrames - 1;
    private const int MaxBlock = 1024;

    private readonly IRelayInput _capture;
    private readonly ProcessLoopbackCapture? _peakCapture;   // with device capture: the app's own level only
    private readonly RenderStream _stream;
    private readonly RenderCore _core;
    private readonly AutoResetEvent _event = new(false);
    private readonly float[] _hist = new float[HistFrames * 2];
    private readonly float[] _block = new float[MaxBlock * 2];
    private readonly int _rate, _targetPadding;
    private readonly Action<Exception> _onFault;
    private Thread? _thread;
    private volatile bool _stop;
    private long _written;          // frames written since the stream (re)started; read by taps
    private volatile int _epoch;    // bumps on every stream restart (alignment must be redone)
    private volatile Tap? _tap;     // the speaker pipeline's loopback, if any

    /// <param name="captureDevice">The silent device the app plays to (its loopback is the input), or null for
    /// process loopback of the app. Not owned.</param>
    public AppRelay(string sourceDeviceId, int sourceRate, int targetPid, MMDevice? captureDevice, Action<Exception> onFault)
    {
        _onFault = onFault;
        TargetPid = targetPid;
        _rate = sourceRate;
        Stats = new PipelineStats();
        if (captureDevice != null)
        {
            _capture = new LoopbackCapture(captureDevice, Stats, OnFault) { TrackPeak = true };
            CaptureDeviceId = captureDevice.ID;
            CaptureName = captureDevice.FriendlyName;
            // The direct-playback check needs the app's own level wherever it plays (if the user switches it
            // back to the headphones, the silent device goes quiet). Process loopback gives that; its ~40 ms
            // lag doesn't matter for a level. Audio is never taken from it, so its ring just stays full.
            try { _peakCapture = new ProcessLoopbackCapture(targetPid, sourceRate, new PipelineStats(), _ => { }, includeInstead: true); }
            catch (Exception ex) { Stats.Log($"relay: no process level for the direct-playback check ({ex.Message})"); }
        }
        else
        {
            _capture = new ProcessLoopbackCapture(targetPid, sourceRate, Stats, OnFault, includeInstead: true);
            CaptureName = "process capture";
        }
        _capture.Tap = OnInput;
        try
        {
            _stream = new RenderStream(sourceDeviceId, allowLowLatency: false, _event.SafeWaitHandle.DangerousGetHandle(), tryExclusive: false);
            if (_stream.Format.Rate != sourceRate) throw new InvalidOperationException("Relay: source rate changed.");
            int period = _stream.PeriodFrames;
            _targetPadding = Math.Min(_stream.BufferSize, period + (int)(0.003 * _rate));
            var p = new EngineParams { Mode = (int)SplitMode.Full, MonoSum = false, GainDb = 0, AlignDelayMs = 0 };
            _core = new RenderCore(_capture.Format.Rate, sourceRate, period, _capture.Ring, p, Stats, 0);
            Stats.SourceFormat = $"{_capture.Format} ({CaptureName})";
            Stats.CapturePacketMs = _capture.DevicePeriodMs;
            Stats.RenderPeriodMs = period * 1000.0 / _rate;
            Stats.RenderBufferMs = _targetPadding * 1000.0 / _rate;
            Stats.OutputFormat = $"{_stream.Format} ({_stream.Describe})";
        }
        catch
        {
            _capture.Dispose();
            _peakCapture?.Dispose();
            throw;
        }
    }

    public int TargetPid { get; }
    /// <summary>ID of the device whose loopback feeds the relay; null when it uses process loopback.</summary>
    public string? CaptureDeviceId { get; }
    public string CaptureName { get; }
    public PipelineStats Stats { get; }
    public Exception? Fault { get; private set; }
    /// <summary>Silenced while the app also plays straight to the source (would be heard twice).</summary>
    public volatile bool Suppressed;

    /// <summary>
    /// What the source device does to its mix before the loopback sees it. A device without hardware volume
    /// (the K7) gets Windows' software volume, and that is applied BEFORE the loopback tap: with the Windows
    /// volume at 80 % (-3.38 dB) the loopback is the mix x 0.678 (measured 2026-11-28). The tap therefore
    /// subtracts this relay's samples times these gains; at 1 the subtraction stays bit-exact. Set by the
    /// supervisor from the device's volume (per channel).
    /// </summary>
    public volatile float LoopbackGainL = 1f, LoopbackGainR = 1f;
    /// <summary>The source device is muted in Windows: the relay plays silence (nothing to hear, nothing to subtract).</summary>
    public volatile bool SourceMuted;

    public bool Muted => Suppressed || SourceMuted || _tap is { Aligned: false };

    /// <summary>Peak level of the app's own audio since the last call.</summary>
    public float TakeAppPeak() => (_peakCapture ?? _capture).TakePeak();
    /// <summary>Peak level of the relay's input since the last call (device capture: everything on the silent device).</summary>
    public float TakeInputPeak() => _capture.TakePeak();
    /// <summary>False if device capture runs without the separate process-level capture (then <see cref="TakeAppPeak"/> is the device's level).</summary>
    public bool HasAppLevel => CaptureDeviceId == null || _peakCapture != null;

    /// <summary>Diagnostics: input level without consuming the detector's peak.</summary>
    public float PeekInPeak() => Interlocked.Exchange(ref _inPeak, 0f);
    private float _inPeak;

    // Debug recording (BASSSPLIT_RELAY_DEBUG=1): last 10 s of input and output, left channel.
    private static readonly bool Debug = Environment.GetEnvironmentVariable("BASSSPLIT_RELAY_DEBUG") == "1";
    private readonly float[]? _dbgIn = Debug ? new float[480000] : null, _dbgOut = Debug ? new float[480000] : null;
    private long _dbgInPos, _dbgOutPos;

    public void DumpDebug(string folder)
    {
        if (_dbgIn == null || _dbgOut == null) return;
        static void Save(string path, float[] ring, long pos)
        {
            int n = ring.Length; var b = new byte[n * 4];
            for (int i = 0; i < n; i++) BitConverter.TryWriteBytes(b.AsSpan(i * 4), ring[(int)((pos + i) % n)]);
            File.WriteAllBytes(path, b);
        }
        Save(Path.Combine(folder, "relay-in.f32"), _dbgIn, _dbgInPos);
        Save(Path.Combine(folder, "relay-out.f32"), _dbgOut, _dbgOutPos);
    }

    private void OnInput(ReadOnlySpan<float> stereo, long _)
    {
        if (_dbgIn != null) for (int i = 0; i < stereo.Length; i += 2) _dbgIn[_dbgInPos++ % _dbgIn.Length] = stereo[i];
        float pk = 0;
        foreach (float v in stereo) { float a = Math.Abs(v); if (a > pk) pk = a; }
        if (pk > _inPeak) _inPeak = pk;
    }

    /// <summary>
    /// Extra delay of the app in the headphones vs playing there directly: the relay's ring + its output buffer
    /// + a capture constant (measured with "relaytest": device loopback ~3 ms of engine phase; process loopback
    /// ~40 ms, fixed in Windows). Measured totals: device capture 30.7-36.0 ms, process capture 68 ms.
    /// </summary>
    public double ExtraLatencyMs => (CaptureDeviceId != null ? 3 : 40) + Math.Max(0, Stats.LevelMs - Stats.CapturePacketMs) + Stats.RenderBufferMs;

    private void OnFault(Exception ex) { Fault ??= ex; _onFault(ex); }

    public void Start()
    {
        _thread = new Thread(Run) { Name = "BassSplit.Relay", IsBackground = true, Priority = ThreadPriority.Highest };
        _capture.Start();
        _peakCapture?.Start();
        _thread.Start();
    }

    /// <summary>Called by a speaker pipeline's loopback capture; the previous tap stops subtracting.</summary>
    public Tap Attach()
    {
        var t = new Tap(this);
        _tap = t;
        return t;
    }

    public void Detach(Tap t)
    {
        if (ReferenceEquals(_tap, t)) _tap = null;
    }

    private void Prefill()
    {
        _stream.GetBuffer(_targetPadding);
        _stream.Release(_targetPadding, silent: true);
        Array.Clear(_hist);
        Volatile.Write(ref _written, _targetPadding);
    }

    private void Run()
    {
        var mmcss = Native.EnterMmcss();
        int missed = 0, tick = 0;
        try
        {
            Prefill();
            _stream.Start();
            while (!_stop)
            {
                if (!_event.WaitOne(500))
                {
                    if (++missed >= 4) throw new InvalidOperationException("Relay output stopped requesting audio.");
                    continue;
                }
                missed = 0;
                if (_stop) break;

                int padding = _stream.Padding;
                if (padding == 0 && Volatile.Read(ref _written) > 4L * _targetPadding)
                {
                    // We were late and the K7 played silence for us: positions no longer line up with the
                    // loopback. Restart cleanly on a pass boundary; taps realign within a packet.
                    _stream.Stop();
                    _stream.Reset();
                    _epoch++;
                    Prefill();
                    _stream.Start();
                    Stats.OutputGlitches++;
                    Stats.Log("relay starved; restarted and realigned");
                    continue;
                }

                if (++tick % 100 == 0 && _stream.PinSessionVolume())
                    Stats.Log("relay volume reset to 100 % (use Discord's own volume slider)");

                int space = _targetPadding - padding;
                bool mute = Muted;
                while (space > 0)
                {
                    int n = Math.Min(space, MaxBlock);
                    var block = _block.AsSpan(0, n * 2);
                    _core.Fill(block, n, Native.Now100ns(), _capture.LastPacketTime, _capture.LastPacketFrames);
                    if (mute) block.Clear();
                    // History first, then hand the audio to the device: it must exist before it can be mixed.
                    long w = _written;
                    for (int i = 0; i < n; i++)
                    {
                        int h = (int)((w + i) & Mask) * 2;
                        _hist[h] = block[i * 2];
                        _hist[h + 1] = block[i * 2 + 1];
                    }
                    if (_dbgOut != null) for (int i = 0; i < n; i++) _dbgOut[_dbgOutPos++ % _dbgOut.Length] = block[i * 2];
                    IntPtr dst = _stream.GetBuffer(n);
                    _stream.Format.FromStereo(block, dst, n);
                    _stream.Release(n);
                    Volatile.Write(ref _written, w + n);
                    space -= n;
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stop) OnFault(ex);
        }
        finally
        {
            Native.LeaveMmcss(mmcss);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _tap = null;
        _event.Set();
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(1000);
        _stream.Dispose();
        _capture.Dispose();
        _peakCapture?.Dispose();
        _event.Dispose();
    }

    /// <summary>
    /// One speaker pipeline's view of the relay: aligns against that pipeline's loopback packets and
    /// subtracts the relay's samples from them. Runs on the loopback capture thread; allocation-free.
    /// </summary>
    internal sealed class Tap
    {
        private readonly AppRelay _r;
        private readonly RelayAligner _align = new();
        private int _alignEpoch = -1;       // epoch the aligner's state belongs to
        private volatile int _kEpoch = -1;  // epoch the confirmed offset belongs to

        public Tap(AppRelay r) => _r = r;

        public bool Aligned => _kEpoch == _r._epoch;

        /// <param name="index">Loopback frame index of the packet's first frame (counted since the capture started).</param>
        /// <param name="qpc100ns">The packet's QPC timestamp.</param>
        public void Subtract(Span<float> stereo, int frames, long index, long qpc100ns)
        {
            int epoch = _r._epoch;
            if (_alignEpoch != epoch) { _align.Reset(); _alignEpoch = epoch; _kEpoch = -1; }
            if (_align.Due())
            {
                bool ok = _r._stream.TryGetClock(out double played, out long clockQpc);
                long was = _align.K;
                switch (_align.Update(index, frames, qpc100ns, ok ? played : 0, clockQpc, _r._rate))
                {
                    case RelayAligner.Step.Aligned:
                        _kEpoch = epoch;
                        _r.Stats.Log($"relay aligned: offset {_align.K} frames");
                        break;
                    case RelayAligner.Step.Moved:
                        _r.Stats.Log($"relay offset moved {was} -> {_align.K}; realigned");
                        break;
                }
            }
            if (!_align.HasK) return;

            long w = Volatile.Read(ref _r._written);
            long k0 = _align.K;
            var hist = _r._hist;
            float gl = _r.LoopbackGainL, gr = _r.LoopbackGainR; // the device's software volume (1 = none)
            for (int i = 0; i < frames; i++)
            {
                long pos = index + i - k0;
                if (pos < 0 || pos >= w || pos <= w - HistFrames) continue;
                int h = (int)(pos & Mask) * 2;
                stereo[i * 2] -= hist[h] * gl;
                stereo[i * 2 + 1] -= hist[h + 1] * gr;
            }
        }

        /// <summary>The loopback capture saw a discontinuity: frames were lost, so the offset changed.</summary>
        public void Invalidate() { _kEpoch = -1; _alignEpoch = -1; }
    }
}

/// <summary>
/// Finds the offset between loopback frame index and relay stream position, and keeps checking it. An offset only
/// counts once several packets in a row agree on it (until then the relay stays silent). Packets whose timestamp is
/// old are ignored: after the source was idle, the first loopback packets carry the time from before the silence
/// (seen: 0.4-3 s old), and aligning on one subtracted Discord at the wrong moment for 9 s.
/// Checked by the Lab's selftest.
/// </summary>
internal sealed class RelayAligner
{
    public enum Step { None, Aligned, Moved }

    private const double MaxAgeSeconds = 0.1;   // normal: well under one packet period plus the wake-up delay
    private const int ConfirmPackets = 6, MovePackets = 5, RecheckPackets = 300, FirstRecheckPackets = 30;

    private bool _locked;
    private int _agree, _untilCheck;
    private long _candidate;

    /// <summary>Loopback frame index minus relay stream position.</summary>
    public long K { get; private set; }
    /// <summary>There is an offset to subtract with (possibly not confirmed yet).</summary>
    public bool HasK { get; private set; }

    public void Reset() { _locked = false; HasK = false; _agree = 0; }

    /// <summary>True when the next packet should be passed to <see cref="Update"/> (call once per packet).</summary>
    public bool Due() => !_locked || _agree > 0 || --_untilCheck <= 0;

    public Step Update(long index, int frames, long packetQpc, double playedFrames, long clockQpc, int rate)
    {
        bool ok = Estimate(index, frames, packetQpc, playedFrames, clockQpc, rate, out long k);
        if (!_locked)
        {
            if (!ok) { HasK = false; _agree = 0; return Step.None; }
            if (HasK && k == K) _agree++;
            else { K = k; HasK = true; _agree = 1; }
            if (_agree < ConfirmPackets) return Step.None;
            _locked = true; _agree = 0; _untilCheck = FirstRecheckPackets;
            return Step.Aligned;
        }
        // Re-check every ~3 s; the offset should never move unless a stream glitched unseen.
        _untilCheck = RecheckPackets;
        if (!ok || k == K) { _agree = 0; return Step.None; }
        if (_agree > 0 && k == _candidate) _agree++;
        else { _candidate = k; _agree = 1; }
        if (_agree < MovePackets) return Step.None;
        K = k; _agree = 0;
        return Step.Moved;
    }

    private static bool Estimate(long index, int frames, long packetQpc, double playedFrames, long clockQpc, int rate, out long k)
    {
        k = 0;
        if (packetQpc <= 0 || frames <= 0 || playedFrames <= 0) return false;
        double age = (clockQpc - packetQpc) * 1e-7;
        if (Math.Abs(age) > MaxAgeSeconds) return false;
        double estimate = index + age * rate - playedFrames;
        long phase = ((index % frames) + frames) % frames;
        k = phase + frames * (long)Math.Round((estimate - phase) / frames);
        return true;
    }
}
