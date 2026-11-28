namespace BassSplit.Audio;

/// <summary>
/// Device-independent heart of the speaker path: ring level estimation, drift control,
/// priming / underrun / idle / resync state machine, resampling and DSP.
/// Driven by <see cref="SpeakerRenderer"/> on real devices and by the Lab simulation on virtual time.
///
/// Running dry while the source is still delivering = underrun (margin grows a little);
/// running dry because the source went quiet (loopback delivers nothing during silence) = idle,
/// which is expected and touches neither the margin nor the learned drift.
/// </summary>
public sealed class RenderCore
{
    private const double FadeMs = 2.0;
    private const double InitialMarginMs = 3.0;
    private const double MarginStepMs = 2.0;
    private const double MaxMarginMs = 40.0;
    private const double ResyncAboveMs = 30.0;
    private const double GlitchWindowMs = 100.0;  // source back within this after a dry-out = underrun
    private const double MaxSlew = 0.005;         // alignment delay changes at most 5 ms per second
    private const double MaxDelaySec = 0.1;
    private const double StartupCushionSec = 0.015;  // extra buffer at each (re)start, drains in ~3 s
    private const double StartupGraceSec = 2.0;      // underruns this soon after a start don't raise the margin
    private const double MarginRelaxAfterSec = 120;  // 1 ms of extra margin is given back per quiet 2 minutes
    private const double LearnAfterStartSec = 4.0;   // drift learning paused while a (re)start settles

    private readonly StereoRing _ring;
    private readonly EngineParams _params;
    private readonly PipelineStats _stats;
    private readonly SpeakerDsp _dsp;
    private readonly SincResampler _resampler;
    private readonly DriftController _drift;
    private readonly double _inRate, _nominalRatio;
    private readonly int _outPeriodFrames, _fadeFrames;
    private double _marginMs = InitialMarginMs;
    private bool _playing;
    private float _fade;
    private long _lastUpdate = long.MinValue;
    private int _fadeHold;
    private double _delay;   // seconds, currently applied alignment delay (+ draining startup cushion)
    private long _playStart, _lastMarginChange;
    private bool _dryPending;
    private long _dryTime;

    public RenderCore(double inRate, double outRate, int outPeriodFrames, StereoRing ring,
        EngineParams p, PipelineStats stats, double initialDriftPpm)
    {
        _ring = ring;
        _params = p;
        _stats = stats;
        _inRate = inRate;
        _nominalRatio = inRate / outRate;
        _outPeriodFrames = outPeriodFrames;
        _fadeFrames = Math.Max(16, (int)(FadeMs * 0.001 * outRate));
        _dsp = new SpeakerDsp(outRate, p) { Meter = stats.Meter };
        _resampler = new SincResampler(_nominalRatio);
        _drift = new DriftController(initialDriftPpm);
        _stats.ResamplerDelayMs = SincResampler.DelayFrames * 1000.0 / inRate;
    }

    public bool Playing => _playing;
    public double LearnedDriftPpm => _drift.LearnedPpm;
    public double MarginMs => _marginMs;

    /// <param name="now">Current time, 100 ns units.</param>
    /// <param name="lastPacketTime">When the capture thread last delivered a packet (same clock).</param>
    /// <param name="lastPacketFrames">Size of that packet.</param>
    public void Fill(Span<float> block, int n, long now, long lastPacketTime, int lastPacketFrames)
    {
        double dt = _lastUpdate == long.MinValue ? 0 : Math.Clamp((now - _lastUpdate) * 1e-7, 0, 0.1);
        _lastUpdate = now;
        bool test = _dsp.TestRunning(_params);
        _stats.TestRunning = test;
        _stats.TestDoneSeq = _dsp.TestDoneSeq;

        // Alignment delay = extra audio held in the ring. In bass mode the crossover already delays
        // the bass by its group delay, so subtract that. Changes slide at <= 0.5 % speed (inaudible),
        // fed forward into the resampling ratio so the level loop never sees an error.
        double wantDelay = _params.AlignDelayMs * 0.001;
        if (_params.SplitMode == SplitMode.Bass) wantDelay -= Lr4LowPass.GroupDelayAtDc(Math.Clamp(_params.CrossoverHz, 20, 500));
        wantDelay = Math.Clamp(wantDelay, 0, MaxDelaySec);
        double slew = 0;
        // Every (re)start begins with a cushion: the source's audio engine delivers its first packets
        // irregularly (measured: 15-22 ms gaps instead of 10 on the K7). The cushion drains back to the
        // requested delay through the same inaudible slide, ~3 s.
        if (!_playing) _delay = wantDelay + StartupCushionSec;
        else if (dt > 0)
        {
            double step = Math.Clamp(wantDelay - _delay, -MaxSlew * dt, MaxSlew * dt);
            _delay += step;
            slew = step / dt;
        }
        _stats.DelayMs = _delay * 1000;

        double packetMs = Math.Max(_stats.CapturePacketMs, 1);
        int packet = Math.Max(lastPacketFrames, (int)(packetMs * 0.001 * _inRate));
        // Worst case the render thread reads a full output period just before the next capture packet
        // lands, and must still leave a fade-length reserve; the margin covers scheduling jitter.
        double targetFrames = packet + (_outPeriodFrames + _fadeFrames) * _nominalRatio + _marginMs * 0.001 * _inRate
            + _delay * _inRate;
        double sincePacket = Math.Clamp((now - lastPacketTime) * 1e-7 * _inRate, 0, lastPacketFrames);
        double level = _ring.Available + sincePacket;   // capture-packet sawtooth removed
        bool sourceActive = lastPacketTime > 0 && (now - lastPacketTime) < 2.5 * packetMs * 10_000;
        _stats.TargetLevelMs = targetFrames * 1000 / _inRate;
        _stats.MarginMs = _marginMs;

        if (_dryPending && lastPacketTime > _dryTime)
        {
            // Classify the last dry-out now that the source has spoken again: a quick return means
            // the buffer was too small (underrun); a long silence means the source went idle.
            _dryPending = false;
            double backMs = (lastPacketTime - _dryTime) / 10_000.0;
            if (backMs < GlitchWindowMs)
            {
                _stats.Underruns++;
                if ((_dryTime - _playStart) * 1e-7 > StartupGraceSec)
                {
                    // Steady-state shortfall: the margin really is too small.
                    _marginMs = Math.Min(MaxMarginMs, _marginMs + MarginStepMs);
                    _lastMarginChange = now;
                    _stats.Log($"underrun: source back {backMs:F1} ms after dry-out; margin -> {_marginMs:F1} ms");
                }
                else _stats.Log($"startup underrun: source back {backMs:F1} ms after dry-out; margin kept at {_marginMs:F1} ms");
            }
            else
            {
                _stats.IdleResumes++;
                _stats.Log($"idle {backMs / 1000:F2} s (source silent), resumed");
            }
        }

        if (!_playing)
        {
            if (sourceActive && level >= targetFrames)
            {
                // Start exactly at target: drop any backlog the source flushed on resume.
                int excess = (int)(level - targetFrames);
                if (excess > 0) _ring.Skip(Math.Min(excess, _ring.Available));
                level -= Math.Max(0, excess);
                _resampler.Reset();
                _fadeHold = SincResampler.DelayFrames + 2; // let real samples reach the kernel centre before fading in
                _drift.ResetLevel();
                _playing = true;
                _stats.Playing = true;
                _playStart = now;
                if (_lastMarginChange == 0) _lastMarginChange = now;
            }
            else
            {
                block.Slice(0, n * 2).Clear();
                _dsp.Process(block, n, _params); // keep parameter smoothers tracking (and play a measurement sweep)
                if (!test) block.Slice(0, n * 2).Clear();
                return;
            }
        }

        // A margin raised by a past underrun relaxes again after a quiet stretch, so latency can't creep.
        if (_marginMs > InitialMarginMs && (now - _lastMarginChange) * 1e-7 > MarginRelaxAfterSec)
        {
            _marginMs = Math.Max(InitialMarginMs, _marginMs - 1.0);
            _lastMarginChange = now;
            _stats.Log($"margin relaxed -> {_marginMs:F1} ms");
        }

        double ppm = _drift.Update(level / _inRate, targetFrames / _inRate, dt, allowLearning: (now - _playStart) * 1e-7 > LearnAfterStartSec);
        double ratio = _nominalRatio * (1 + ppm * 1e-6) * (1 - slew);
        _stats.LevelMs = _drift.SmoothedLevelSec * 1000;
        _stats.DriftPpm = _drift.LearnedPpm;
        _stats.CorrectionPpm = ppm;

        int possible = _resampler.OutputPossible(_ring.Available, ratio);
        // Keep a fade-length reserve so that running dry always ends in a full 2 ms fade-out.
        if (possible >= n + _fadeFrames)
        {
            _resampler.Process(_ring, block, n, ratio);
            _dsp.Process(block, n, _params);
            if (!test) FadeIn(block, n); // a sweep runs uninterrupted; the music fades in after it

            if (level - targetFrames > ResyncAboveMs * 0.001 * _inRate)
            {
                // Far behind (e.g. after a system stall): fade out now, jump back to target.
                if (!test) FadeOutTail(block, n);
                _ring.Skip(Math.Min(_ring.Available, (int)(level - targetFrames)));
                _resampler.Reset();
                _fadeHold = SincResampler.DelayFrames + 2;
                _drift.ResetLevel();
                _stats.Resyncs++;
                _stats.Log($"resync: level {level * 1000 / _inRate:F1} ms vs target {targetFrames * 1000 / _inRate:F1} ms");
            }
            return;
        }

        // Running dry: play what there is (up to one block), fade it out, then prime again.
        _stats.Log($"dry-out: level {level * 1000 / _inRate:F1} ms (smoothed {_stats.LevelMs:F1}, target {targetFrames * 1000 / _inRate:F1}), " +
                   $"ring {_ring.Available} fr, can output {possible}/{n + _fadeFrames}, last packet {(now - lastPacketTime) / 10_000.0:F1} ms ago");
        possible = Math.Min(possible, n);
        if (test)
        {
            // A measurement sweep must not get a hole: run the DSP over the whole block (its input is the sweep).
            if (possible > 0) _resampler.Process(_ring, block, possible, ratio);
            block.Slice(possible * 2, (n - possible) * 2).Clear();
            _dsp.Process(block, n, _params);
            _fade = 0f;
        }
        else
        {
            if (possible > 0)
            {
                _resampler.Process(_ring, block, possible, ratio);
                _dsp.Process(block, possible, _params);
                FadeIn(block, possible);
            }
            FadeOutTail(block, possible);
            block.Slice(possible * 2, (n - possible) * 2).Clear();
        }
        _playing = false;
        _stats.Playing = false;
        _dryPending = true;
        _dryTime = now;
    }

    private void FadeIn(Span<float> b, int count)
    {
        if (_fade >= 1f) return;
        float step = 1f / _fadeFrames;
        for (int i = 0; i < count; i++)
        {
            if (_fadeHold > 0) _fadeHold--;
            else _fade = Math.Min(1f, _fade + step);
            b[i * 2] *= _fade;
            b[i * 2 + 1] *= _fade;
        }
    }

    private void FadeOutTail(Span<float> b, int count)
    {
        int len = Math.Min(count, _fadeFrames);
        for (int i = 0; i < len; i++)
        {
            float g = _fade * (len - 1 - i) / len;
            int k = (count - len + i) * 2;
            b[k] *= g;
            b[k + 1] *= g;
        }
        _fade = 0f;
    }
}
