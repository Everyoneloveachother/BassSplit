using BassSplit.Audio;

namespace BassSplit.Lab;

/// <summary>Offline tests of the DSP pieces and the full render state machine on virtual time.</summary>
internal static class SelfTest
{
    private static int _fail;
    private static readonly bool _verbose = Environment.GetEnvironmentVariable("BASSSPLIT_VERBOSE") == "1";
    private static readonly double _trace = double.TryParse(Environment.GetEnvironmentVariable("BASSSPLIT_TRACE_PPM"), out var tp) ? tp : double.NaN;

    public static int Run()
    {
        Lr4Response();
        ResamplerQuality();
        ParameterClicks();
        RoomTests.Run(Check);
        RelayAlignTests.RunAll(Check);
        // Cold starts (no saved drift) at realistic offsets; the K7/Realtek pair measures about -10..-35 ppm.
        foreach (double ppm in new[] { 0.0, 120.0, -150.0 })
            DriftSimulation(ppm, jitterMs: 2.0, gap: true);
        // Large offsets, starting from a saved estimate 50 ppm off (as after a first session).
        DriftSimulation(500, jitterMs: 2.0, gap: true, initialPpm: 450);
        DriftSimulation(-300, jitterMs: 2.0, gap: true, initialPpm: -250);
        DriftSimulation(120, jitterMs: 2.0, gap: true, period: 144, delayMoves: true);  // exclusive output, 3 ms periods, alignment delay moved 1.5 -> 10 -> 1.5 ms
        DriftSimulation(-300, jitterMs: 2.0, gap: true, period: 144, initialPpm: -250);
        Console.WriteLine(_fail == 0 ? "\nALL PASS" : $"\n{_fail} FAILURE(S)");
        return _fail == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
        if (!ok) _fail++;
    }

    private static void Lr4Response()
    {
        Console.WriteLine("LR4 low-pass, fc = 100 Hz, fs = 48 kHz");
        foreach (double f in new[] { 25.0, 50, 100, 200, 400 })
        {
            var lp = new Lr4LowPass(1, 48000, 100);
            double sumIn = 0, sumOut = 0;
            int n = 48000 * 2;
            for (int i = 0; i < n; i++)
            {
                float x = (float)Math.Sin(2 * Math.PI * f * i / 48000);
                float y = lp.Process(0, x);
                if (i > n / 2) { sumIn += x * x; sumOut += y * y; }
            }
            double db = 10 * Math.Log10(sumOut / sumIn);
            double x4 = Math.Pow(f / 100, 4);
            double expect = -20 * Math.Log10(1 + x4);
            Check(Math.Abs(db - expect) < 0.1, $"{f,4} Hz: {db,7:F2} dB (theory {expect,7:F2})");
        }
        Console.WriteLine($"  LR4 group delay at DC: {Lr4LowPass.GroupDelayAtDc(100) * 1000:F2} ms @100 Hz, {Lr4LowPass.GroupDelayAtDc(60) * 1000:F2} ms @60 Hz, {Lr4LowPass.GroupDelayAtDc(200) * 1000:F2} ms @200 Hz");
    }

    private static void ResamplerQuality()
    {
        Console.WriteLine("Sinc resampler, ratio 1.0003 (300 ppm), stereo sine");
        foreach (double f in new[] { 60.0, 1000, 10000, 18000 })
        {
            const double fs = 48000, ratio = 1.0003;
            var ring = new StereoRing(1 << 16);
            var rs = new SincResampler(1.0);
            var outBuf = new float[480 * 2];
            var ys = new List<float>();
            long inIdx = 0;
            for (int blk = 0; blk < 400; blk++)
            {
                while (ring.Available < 2000)
                {
                    var a = ring.GetWriteSpan(512, out var b);
                    for (int i = 0; i < a.Length / 2; i++) { a[i * 2] = a[i * 2 + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * f * inIdx++ / fs)); }
                    for (int i = 0; i < b.Length / 2; i++) { b[i * 2] = b[i * 2 + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * f * inIdx++ / fs)); }
                    ring.CommitWrite(512);
                }
                rs.Process(ring, outBuf, 480, ratio);
                for (int i = 0; i < 480; i++) ys.Add(outBuf[i * 2]);
            }
            // Least-squares fit of a sine at f*ratio; residual = everything the resampler got wrong.
            double w = 2 * Math.PI * f * ratio / fs;
            int start = 4800, n = ys.Count - start;
            double ss = 0, cc = 0, sc = 0, ys_ = 0, yc = 0;
            for (int i = start; i < ys.Count; i++)
            {
                double s = Math.Sin(w * i), c = Math.Cos(w * i);
                ss += s * s; cc += c * c; sc += s * c; ys_ += ys[i] * s; yc += ys[i] * c;
            }
            double det = ss * cc - sc * sc;
            double A = (ys_ * cc - yc * sc) / det, B = (yc * ss - ys_ * sc) / det;
            double err = 0, sig = 0;
            for (int i = start; i < ys.Count; i++)
            {
                double fit = A * Math.Sin(w * i) + B * Math.Cos(w * i);
                err += (ys[i] - fit) * (ys[i] - fit);
                sig += fit * fit;
            }
            double snr = 10 * Math.Log10(sig / err);
            double gain = 20 * Math.Log10(Math.Sqrt(A * A + B * B) / 0.5);
            double need = f <= 10000 ? 80 : 50;
            Check(snr > need, $"{f,6} Hz: SNR {snr,6:F1} dB, gain {gain,6:F2} dB (need > {need} dB)");
        }
    }

    private static void ParameterClicks()
    {
        Console.WriteLine("Parameter changes on a 60 Hz sine (max sample step vs steady state)");
        const double fs = 48000;
        var p = new EngineParams { Mode = (int)SplitMode.Full, GainDb = -6, CrossoverHz = 60 };
        var dsp = new SpeakerDsp(fs, p);
        var buf = new float[480 * 2];
        float prev = 0, maxStep = 0;
        double steady = 0.5 * Math.Pow(10, 0 / 20.0) * 2 * Math.PI * 60 / fs; // largest legit step at 0 dB
        long idx = 0;
        var events = new (double t, Action a, string what)[]
        {
            (0.5, () => p.Mute = true, "mute"),
            (0.8, () => p.Mute = false, "unmute"),
            (1.0, () => p.Mode = (int)SplitMode.Bass, "full->bass"),
            (1.3, () => p.MonoSum = false, "mono off"),
            (1.6, () => p.CrossoverHz = 200, "fc 60->200"),
            (1.9, () => p.CrossoverHz = 60, "fc 200->60"),
            (2.2, () => p.GainDb = 0, "gain -6->0"),
            (2.5, () => p.Mode = (int)SplitMode.Off, "bass->off"),
            (2.8, () => p.Mode = (int)SplitMode.Full, "off->full"),
        };
        int ev = 0;
        for (int blk = 0; blk < 320; blk++)
        {
            double t = idx / fs;
            while (ev < events.Length && t >= events[ev].t) { events[ev].a(); ev++; }
            for (int i = 0; i < 480; i++)
            {
                float x = (float)(0.5 * Math.Sin(2 * Math.PI * 60 * idx / fs));
                buf[i * 2] = x; buf[i * 2 + 1] = -x * 0.5f;
                idx++;
            }
            dsp.Process(buf, 480, p);
            for (int i = 0; i < 480; i++)
            {
                float step = Math.Abs(buf[i * 2] - prev);
                if (blk > 5) maxStep = Math.Max(maxStep, step);
                prev = buf[i * 2];
            }
        }
        Check(maxStep < steady * 1.3, $"max step {maxStep:F5} vs sine slope bound {steady:F5} across {events.Length} changes");
    }

    /// <summary>
    /// Virtual-time run of RenderCore: source clock offset by <paramref name="ppm"/>, 10 ms packets
    /// delivered up to <paramref name="jitterMs"/> late, 10 ms output events with 1 ms jitter,
    /// and (optionally) a 2 s stretch where the source delivers nothing, as loopback does in silence.
    /// </summary>
    private static void DriftSimulation(double ppm, double jitterMs, bool gap, int period = 480, bool delayMoves = false, double initialPpm = 0)
    {
        Console.WriteLine($"Drift simulation: source clock {ppm:+0;-0;0} ppm (start {initialPpm:+0;-0;0}), output period {period * 1000.0 / 48000:F0} ms, packet jitter {jitterMs} ms, 300 s{(gap ? ", 2 s silence gap at 120 s" : "")}");
        const double fs = 48000;
        const int packet = 480;
        double renderPeriod = period / fs;
        var rnd = new Random(1234);
        var ring = new StereoRing(48000);
        var p = new EngineParams { Mode = (int)SplitMode.Full, GainDb = 0 };
        var stats = new PipelineStats { CapturePacketMs = 10 };
        var core = new RenderCore(fs, fs, period, ring, p, stats, initialPpm);
        var block = new float[period * 2];

        double capPeriod = 0.010 / (1 + ppm * 1e-6);
        double idealCap = 0.003, idealRender = 0.010, nextRender = 0.010;
        double nextCap = idealCap + rnd.NextDouble() * jitterMs * 0.001; // delivery time of the next packet
        long lastPacketTime = 0;
        int lastPacketFrames = 0;
        long inIdx = 0;
        double maxStep = 0, prev = 0;
        var levelErr = new List<double>();
        bool everPlayed = false;
        double anyStep = 0, anyStepAt = 0;
        long lastUnder = 0;
        var events = new List<string>();
        long playedFrames = 0;
        double delayAt205 = double.NaN, worstErr = 0, worstAt = 0;

        for (double t = 0; t < 300;)
        {
            if (nextCap <= nextRender)
            {
                t = nextCap;
                bool silentGap = gap && t >= 120 && t < 122;
                if (!silentGap)
                {
                    var a = ring.GetWriteSpan(packet, out var b);
                    void Gen(Span<float> s) { for (int i = 0; i < s.Length / 2; i++) { s[i * 2] = s[i * 2 + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * 50 * inIdx++ / fs)); } }
                    Gen(a); Gen(b);
                    ring.CommitWrite(packet);
                    lastPacketTime = (long)(t * 1e7);
                    lastPacketFrames = packet;
                }
                else
                {
                    inIdx += packet; // source keeps running, delivers nothing
                }
                idealCap += capPeriod;
                // Measured on the K7: right after its engine (re)starts, packets arrive up to ~12 ms late.
                bool starting = idealCap < 0.3 || (gap && idealCap >= 122 && idealCap < 122.3);
                nextCap = Math.Max(t, idealCap + rnd.NextDouble() * (jitterMs + (starting ? 12 : 0)) * 0.001);
            }
            else
            {
                t = nextRender;
                if (delayMoves) p.AlignDelayMs = t < 200 ? 1.5 : t < 250 ? 10 : 1.5;
                if (delayMoves && Math.Abs(t - 205) < renderPeriod / 2) delayAt205 = stats.DelayMs;
                bool wasPlaying = core.Playing;
                core.Fill(block, period, (long)(t * 1e7), lastPacketTime, lastPacketFrames);
                if (stats.Underruns != lastUnder) { lastUnder = stats.Underruns; events.Add($"underrun@{t:F2}s"); }
                if (wasPlaying != core.Playing) events.Add($"{(core.Playing ? "play" : "dry")}@{t:F3}s");
                bool steady = wasPlaying && core.Playing && playedFrames > 4800;
                playedFrames = core.Playing ? playedFrames + period : 0;
                everPlayed |= core.Playing;
                for (int i = 0; i < period; i++)
                {
                    double y = block[i * 2];
                    double step = Math.Abs(y - prev);
                    if (step > anyStep) { anyStep = step; anyStepAt = t; }  // includes fades and the jump across the gap
                    if (steady) maxStep = Math.Max(maxStep, step); // steady playback only
                    prev = y;
                }
                // Skip the silence gap/resume and the delay slides (the smoothed level lags a moving target by design).
                if (_trace == ppm && t > 119 && t < 160 && Math.Abs(t * 2 - Math.Round(t * 2)) < renderPeriod)
                    Console.WriteLine($"    t={t,6:F1} play={core.Playing} lvlErr={stats.LevelMs - stats.TargetLevelMs,6:F2} target={stats.TargetLevelMs,6:F2} delay={stats.DelayMs,5:F2} corr={stats.CorrectionPpm,7:F1} learned={stats.DriftPpm,7:F1} ring={ring.Available}");
                bool settling =(t > 118 && t < 135) || (delayMoves && ((t > 199 && t < 206) || (t > 249 && t < 256)));
                if (t > 60 && core.Playing && !settling) { double e = stats.LevelMs - stats.TargetLevelMs; levelErr.Add(e); if (Math.Abs(e) > Math.Abs(worstErr)) { worstErr = e; worstAt = t; } }
                // Output clock is the reference; the render thread wakes up to 1 ms late.
                idealRender += renderPeriod;
                nextRender = idealRender + rnd.NextDouble() * 0.001;
            }
        }
        levelErr.Sort();
        double p01 = levelErr.Count > 0 ? levelErr[(int)(levelErr.Count * 0.01)] : double.NaN;
        double p99 = levelErr.Count > 0 ? levelErr[(int)(levelErr.Count * 0.99)] : double.NaN;
        double slopeBound = 0.5 * 2 * Math.PI * 50 / fs;
        Check(everPlayed, "started playing");
        Check(stats.Underruns == 0, $"underruns while source active: {stats.Underruns} (margin {core.MarginMs:F1} ms)");
        Check(stats.Resyncs == 0, $"resyncs: {stats.Resyncs}");
        Check(!gap || stats.IdleResumes == 1, $"silence gaps handled as idle: {stats.IdleResumes}");
        if (delayMoves)
            Check(Math.Abs(delayAt205 - 10) < 0.05 && Math.Abs(stats.DelayMs - 1.5) < 0.05,
                $"alignment delay slid 1.5 -> 10 ms (at 205 s: {delayAt205:F2}) and back (end: {stats.DelayMs:F2})");
        Check(Math.Abs(core.LearnedDriftPpm - ppm) < 15, $"learned drift {core.LearnedDriftPpm:F1} ppm (true {ppm})");
        Check(p01 > -1.0 && p99 < 1.0, $"level error after 60 s: p1 {p01:F2} ms, p99 {p99:F2} ms, worst {worstErr:F2} ms at {worstAt:F1} s (target {stats.TargetLevelMs:F2} ms)");
        Check(maxStep < slopeBound * 1.05, $"steady output continuity: max step {maxStep:F5} (sine bound {slopeBound:F5})");
        // A 2 ms fade on a 0.5-amplitude sine steps at most ~0.5/96 + slope; anything bigger is a click.
        Check(anyStep < 0.012, $"no hard jumps incl. start, gap and resume: max step {anyStep:F5} at {anyStepAt:F3} s");
        if (_verbose || _fail > 0) Console.WriteLine("    events: " + string.Join(" ", events.Take(20)));
    }
}
