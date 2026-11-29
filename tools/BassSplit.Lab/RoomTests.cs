using BassSplit.Audio;

namespace BassSplit.Lab;

/// <summary>Self-tests for room correction: EQ filter, click-free changes, the measurement sweep, and the fit on a simulated room.</summary>
internal static class RoomTests
{
    public static void Run(Action<bool, string> check)
    {
        EqResponse(check);
        EqClicks(check);
        SweepCrossfade(check);
        RoomFit(check, 48000);
        RoomFit(check, 44100);
        RoomFitBend(check);
        RoomSeat(check);
    }

    /// <summary>Room EQ band as run by the engine vs the analytic response used for fitting and the graph.</summary>
    private static void EqResponse(Action<bool, string> check)
    {
        Console.WriteLine("Room EQ bell, 45 Hz -9 dB Q 5 (engine filter vs fitted formula)");
        const double fs = 48000;
        var p = new EngineParams { EqEnabled = true };
        p.EqHz[0] = 45; p.EqDb[0] = -9; p.EqQ[0] = 5;
        foreach (double f in new[] { 20.0, 38, 45, 52, 90, 300 })
        {
            var eq = new PeakingEq(fs, p);
            double sumIn = 0, sumOut = 0;
            int n = (int)fs * 3;
            for (int i = 0; i < n; i++)
            {
                float x = (float)Math.Sin(2 * Math.PI * f * i / fs), l = x, r = x;
                eq.Tick(p);
                eq.Process(ref l, ref r);
                if (i > n / 2) { sumIn += x * x; sumOut += l * l; }
            }
            double db = 10 * Math.Log10(sumOut / sumIn), expect = PeakingEq.BandDb(f, 45, -9, 5, fs);
            check(Math.Abs(db - expect) < 0.05, $"{f,4} Hz: {db,7:F2} dB (formula {expect,7:F2})");
        }
    }

    private static void EqClicks(Action<bool, string> check)
    {
        Console.WriteLine("Room EQ changes on a 60 Hz sine (max sample step vs steady state)");
        const double fs = 48000;
        var p = new EngineParams { Mode = (int)SplitMode.Full, GainDb = 0, EqEnabled = false };
        p.EqHz[0] = 55; p.EqDb[0] = -12; p.EqQ[0] = 8;
        var dsp = new SpeakerDsp(fs, p);
        var buf = new float[480 * 2];
        float prev = 0, maxStep = 0;
        double steady = 0.5 * 2 * Math.PI * 60 / fs;
        long idx = 0;
        var events = new (double t, Action a)[]
        {
            (0.5, () => p.EqEnabled = true),
            (0.8, () => p.EqHz[0] = 70),
            (1.1, () => p.EqQ[0] = 1),
            (1.4, () => { p.EqHz[1] = 62; p.EqDb[1] = -15; p.EqQ[1] = 15; }),
            (1.7, () => p.EqDb[0] = 0),
            (2.0, () => p.EqEnabled = false),
            (2.3, () => p.EqEnabled = true),
            (2.6, () => { p.EqHz[1] = 0; p.EqDb[1] = 0; }),
        };
        int ev = 0;
        var perEvent = new float[events.Length + 1];
        for (int blk = 0; blk < 300; blk++)
        {
            while (ev < events.Length && idx / fs >= events[ev].t) { events[ev].a(); ev++; }
            for (int i = 0; i < 480; i++) { float x = (float)(0.5 * Math.Sin(2 * Math.PI * 60 * idx / fs)); buf[i * 2] = buf[i * 2 + 1] = x; idx++; }
            dsp.Process(buf, 480, p);
            for (int i = 0; i < 480; i++)
            {
                float st = Math.Abs(buf[i * 2] - prev);
                if (blk > 5) { maxStep = Math.Max(maxStep, st); perEvent[ev] = Math.Max(perEvent[ev], st); }
                prev = buf[i * 2];
            }
        }
        Console.WriteLine("  worst step after each change (x bound): " + string.Join(" ", perEvent.Skip(1).Select(v => (v / steady).ToString("F2"))));
        check(maxStep < steady * 1.3, $"max step {maxStep:F5} vs sine slope bound {steady:F5} across {events.Length} EQ changes");
    }

    /// <summary>A measurement sweep fades the music out and back in without a click, plays to the end, and is not replayed by a new pipeline.</summary>
    private static void SweepCrossfade(Action<bool, string> check)
    {
        Console.WriteLine("Measurement sweep over music (60 Hz sine): crossfades, completion");
        const double fs = 48000;
        var p = new EngineParams { Mode = (int)SplitMode.Bass, CrossoverHz = 86, GainDb = 0 };
        var dsp = new SpeakerDsp(fs, p);
        var buf = new float[480 * 2];
        float prev = 0, stepEdges = 0;
        double steady = 0.5 * 2 * Math.PI * 60 / fs;
        long idx = 0, startAt = (long)fs, endAt = startAt + (long)(RoomSweep.TotalSeconds * fs);
        double doneAt = -1, swept = 0;
        for (int blk = 0; blk < 1200; blk++)
        {
            if (idx >= startAt && p.TestSeq == 0) p.TestSeq = 1;
            for (int i = 0; i < 480; i++) { float x = (float)(0.5 * Math.Sin(2 * Math.PI * 60 * idx / fs)); buf[i * 2] = buf[i * 2 + 1] = x; idx++; }
            dsp.Process(buf, 480, p);
            for (int i = 0; i < 480; i++)
            {
                long k = idx - 480 + i;
                bool edge = (k > startAt - 480 && k < startAt + 0.25 * fs) || (k > endAt - 0.5 * fs && k < endAt + 0.2 * fs);
                if (edge && blk > 5) stepEdges = Math.Max(stepEdges, Math.Abs(buf[i * 2] - prev));
                if (k > startAt + 1.0 * fs && k < startAt + 2.0 * fs) swept = Math.Max(swept, Math.Abs(buf[i * 2]));
                prev = buf[i * 2];
            }
            if (doneAt < 0 && dsp.TestDoneSeq == 1) doneAt = idx / fs;
        }
        check(stepEdges < steady * 1.3, $"no click where the music fades out/in: max step {stepEdges:F5} (bound {steady:F5})");
        check(Math.Abs(swept - RoomSweep.Level) < 0.05, $"sweep level in the pass band {swept:F3} (expect ~{RoomSweep.Level})");
        check(doneAt > 0 && Math.Abs(doneAt - endAt / fs) < 0.02, $"sweep done at {doneAt:F2} s (expect {endAt / fs:F2} s)");
        check(!new SpeakerDsp(fs, p).TestRunning(p), "a rebuilt pipeline does not replay the sweep");
    }

    /// <summary>
    /// End to end on a simulated room: the engine's sweep (Bass mode, 86 Hz) through two room modes and a dip,
    /// delay, gain and noise, recorded at <paramref name="fs"/>; the analysis must find the modes and cut them.
    /// </summary>
    private static void RoomFit(Action<bool, string> check, int fs)
    {
        Console.WriteLine($"Room measurement on a simulated room (+8 dB @ 42 Hz Q 6, +6 dB @ 68 Hz Q 5, -9 dB @ 55 Hz Q 4), {fs} Hz");
        var (raw, curve) = Simulate(fs, new Biquad(fs, 42, 8, 6), new Biquad(fs, 68, 6, 5), new Biquad(fs, 55, -9, 4));
        double At(double f) => curve.Db[Array.FindIndex(curve.Hz, h => h >= f)];
        var (lo, hi) = RoomAnalysis.FitRange(SplitMode.Bass, 86);
        var bands = RoomAnalysis.Suggest(curve, lo, hi);
        double before = RoomAnalysis.PeakAbove(curve, lo, hi, null), after = RoomAnalysis.PeakAbove(curve, lo, hi, bands);
        Console.WriteLine($"  measured: 30 Hz {At(30):+0.0;-0.0}, 42 Hz {At(42):+0.0;-0.0}, 55 Hz {At(55):+0.0;-0.0}, 68 Hz {At(68):+0.0;-0.0}, 100 Hz {At(100):+0.0;-0.0} dB; SNR {curve.SnrDb:F0} dB; delay {raw.DelayMs:F0} ms");
        Console.WriteLine($"  bands: {string.Join(", ", bands)}");
        check(curve.SnrDb > 40, $"SNR {curve.SnrDb:F0} dB");
        check(At(42) > 4 && At(68) > 2 && At(55) < -5, "modes and dip visible in the curve (1/12-octave smoothing flattens them)");
        check(Math.Abs(At(100)) < 1.5 && Math.Abs(At(30)) < 1.5, "crossover taken out of the curve (30 and 100 Hz near 0 dB)");
        check(bands.Any(b => Math.Abs(b.Hz / 42 - 1) < 0.05) && bands.Any(b => Math.Abs(b.Hz / 68 - 1) < 0.05), "a cut at each mode");
        check(!bands.Any(b => b.Hz > 50 && b.Hz < 60 && b.Db < -2), "no cut in the dip");
        check(after < 2.0 && before > 4.5, $"highest peak {before:+0.0} dB -> {after:+0.0;-0.0} dB with the cuts");
    }

    /// <summary>
    /// A speaker that rolls off steeply below 34 Hz (6th-order high-pass), +3 dB at 40 Hz just above the bend, and one
    /// real mode at 75 Hz: the mode is cut, the bend is not. (A smooth simulated bend never fooled the old centred
    /// trend; <see cref="RoomSeat"/> is the real case that did.)
    /// </summary>
    private static void RoomFitBend(Action<bool, string> check)
    {
        const int fs = 48000;
        Console.WriteLine("Room measurement on a simulated speaker rolling off below 34 Hz (6th order, +3 dB at 40 Hz) with a mode (+7 dB @ 75 Hz Q 5)");
        var (_, curve) = Simulate(fs, Biquad.HighPass(fs, 34, 0.5176), Biquad.HighPass(fs, 34, 0.7071), Biquad.HighPass(fs, 34, 1.9319),
            new Biquad(fs, 40, 3, 4), new Biquad(fs, 75, 7, 5));
        var (lo, hi) = RoomAnalysis.FitRange(SplitMode.Bass, 86);
        var bands = RoomAnalysis.Suggest(curve, lo, hi);
        double before = RoomAnalysis.PeakAbove(curve, lo, hi, null), after = RoomAnalysis.PeakAbove(curve, lo, hi, bands);
        Console.WriteLine($"  bands: {string.Join(", ", bands)}; highest peak {before:+0.0} dB -> {after:+0.0;-0.0} dB");
        check(!bands.Any(b => b.Hz < 60), "no cut at the bend");
        check(bands.Any(b => Math.Abs(b.Hz / 75 - 1) < 0.05) && after < 2.0, "the mode is cut");
    }

    /// <summary>
    /// The real seat measurement of 2026-11-28 (TestData, fifine mic, Bass 86 Hz). Steep roll-off below 37 Hz, a
    /// 2 dB bump at 40 Hz, a dip at 50 Hz, and the same shape right at the speaker, so not a room mode. The old
    /// centred trend sank into the roll-off and the dip and cut 39 Hz by 4.4 dB; it must not be cut.
    /// </summary>
    private static void RoomSeat(Action<bool, string> check)
    {
        Console.WriteLine("Room fit on the real seat measurement (2026-11-28)");
        using var s = typeof(RoomTests).Assembly.GetManifestResourceStream("room-seat-2026-11-28.json")!;
        var curve = System.Text.Json.JsonSerializer.Deserialize<RoomCurve>(s)!;
        var (lo, hi) = RoomAnalysis.FitRange(Enum.Parse<SplitMode>(curve.Mode, true), curve.CrossoverHz);
        var bands = RoomAnalysis.Suggest(curve, lo, hi);
        Console.WriteLine($"  {curve.Hz.Length} points, SNR {curve.SnrDb:F0} dB; bands: {(bands.Count == 0 ? "none" : string.Join(", ", bands))}; highest peak {RoomAnalysis.PeakAbove(curve, lo, hi, null):+0.0} dB");
        check(curve.Hz.Length > 200, "test data loaded");
        check(!bands.Any(b => b.Hz < 60), "no cut at the bend (39 Hz)");
    }

    /// <summary>The engine's sweep through the speaker DSP (Bass, 86 Hz), the given room filters, 6 ms of air,
    /// gain and noise, recorded at <paramref name="fs"/>; analysed like a real measurement.</summary>
    private static (RoomRaw Raw, RoomCurve Curve) Simulate(int fs, params Biquad[] rooms)
    {
        var p = new EngineParams { Mode = (int)SplitMode.Bass, CrossoverHz = 86, GainDb = 0 };
        var dsp = new SpeakerDsp(fs, p);
        int pre = (int)(0.6 * fs), total = pre + (int)((RoomSweep.TotalSeconds + 0.5) * fs), acoustic = (int)(0.006 * fs);
        var mic = new float[total];
        var rng = new Random(7);
        var buf = new float[480 * 2];
        var delayLine = new Queue<double>(Enumerable.Repeat(0.0, acoustic));
        for (int pos = 0; pos < total; pos += 480)
        {
            if (pos >= pre) p.TestSeq = 1;
            Array.Clear(buf);
            dsp.Process(buf, 480, p);
            for (int i = 0; i < 480 && pos + i < total; i++)
            {
                double y = buf[i * 2];
                foreach (var b in rooms) y = b.Process(y);
                delayLine.Enqueue(y);
                double noise = (rng.NextDouble() - 0.5) * 2e-4;
                mic[pos + i] = (float)(0.3 * delayLine.Dequeue() + noise);
            }
        }
        var raw = RoomAnalysis.Analyze(mic, fs);
        return (raw, RoomAnalysis.ToCurve(raw, f => RoomAnalysis.Lr4Db(f, 86), SplitMode.Bass, 86, "sim"));
    }

    /// <summary>RBJ biquads: peaking (simulates room modes, which can boost) and high-pass (a speaker's roll-off).</summary>
    private sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        public Biquad(double fs, double f0, double db, double q)
        {
            double a = Math.Pow(10, db / 40), w = 2 * Math.PI * f0 / fs, al = Math.Sin(w) / (2 * q), a0 = 1 + al / a;
            _b0 = (1 + al * a) / a0; _b1 = -2 * Math.Cos(w) / a0; _b2 = (1 - al * a) / a0; _a1 = -2 * Math.Cos(w) / a0; _a2 = (1 - al / a) / a0;
        }

        private Biquad(double b0, double b1, double b2, double a1, double a2) => (_b0, _b1, _b2, _a1, _a2) = (b0, b1, b2, a1, a2);

        public static Biquad HighPass(double fs, double f0, double q)
        {
            double w = 2 * Math.PI * f0 / fs, c = Math.Cos(w), al = Math.Sin(w) / (2 * q), a0 = 1 + al;
            return new Biquad((1 + c) / 2 / a0, -(1 + c) / a0, (1 + c) / 2 / a0, -2 * c / a0, (1 - al) / a0);
        }

        public double Process(double x)
        {
            double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
            return y;
        }
    }
}

/// <summary>Lab "roomfile": analyse a saved room recording (%APPDATA%\BassSplit\room-last.wav) and print the curve and fit.</summary>
internal static class RoomFile
{
    public static int Run(string[] args)
    {
        string path = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BassSplit", "room-last.wav");
        var mode = Enum.Parse<SplitMode>(Devices.Opt(args, "--mode") ?? "bass", true);
        double fc = double.Parse(Devices.Opt(args, "--fc") ?? "86", System.Globalization.CultureInfo.InvariantCulture);
        using var wr = new NAudio.Wave.WaveFileReader(path);
        var r = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(wr);
        var all = new List<float>();
        var buf = new float[r.WaveFormat.SampleRate * r.WaveFormat.Channels];
        int n;
        while ((n = r.Read(buf, 0, buf.Length)) > 0) for (int i = 0; i < n; i += r.WaveFormat.Channels) all.Add(buf[i]);
        var x = all.ToArray();
        int rate = r.WaveFormat.SampleRate;
        Console.WriteLine($"{path}: {x.Length} samples @ {rate} Hz ({x.Length / (double)rate:F2} s), peak {x.Max(Math.Abs):F4}");
        // Level per 0.5 s, to see where the sweep is.
        var env = new List<string>();
        for (int i = 0; i + rate / 2 <= x.Length; i += rate / 2)
        {
            double s = 0;
            for (int k = i; k < i + rate / 2; k++) s += x[k] * x[k];
            env.Add($"{10 * Math.Log10(s / (rate / 2) + 1e-20):F0}");
        }
        Console.WriteLine("rms dBFS per 0.5 s: " + string.Join(" ", env));
        var raw = RoomAnalysis.Analyze(x, rate);
        var c = RoomAnalysis.ToCurve(raw, f => mode == SplitMode.Bass ? RoomAnalysis.Lr4Db(f, fc) : 0, mode, fc, "file");
        Console.WriteLine($"delay {raw.DelayMs:F0} ms, SNR {c.SnrDb:F0} dB");
        for (int i = 0; i < c.Hz.Length; i += 4)
            Console.WriteLine($"  {c.Hz[i],6:F1} Hz  {c.Db[i],6:F1} dB  noise {raw.NoiseDb[i] - raw.Db[i] + c.Db[i],6:F1}  {(c.Valid[i] ? "" : "(low SNR)")}");
        if (Devices.Opt(args, "--csv") is { } csv)
            File.WriteAllLines(csv, c.Hz.Select((hz, i) => FormattableString.Invariant($"{hz:F2},{c.Db[i]:F2},{raw.NoiseDb[i] - raw.Db[i] + c.Db[i]:F2},{(c.Valid[i] ? 1 : 0)}")).Prepend("hz,db,noise_db,valid"));
        var (lo, hi) = RoomAnalysis.FitRange(mode, fc);
        var bands = RoomAnalysis.Suggest(c, lo, hi);
        Console.WriteLine($"fit {lo:F0}-{hi:F0} Hz: {string.Join(", ", bands)}; peak {RoomAnalysis.PeakAbove(c, lo, hi, null):+0.0;-0.0} -> {RoomAnalysis.PeakAbove(c, lo, hi, bands):+0.0;-0.0} dB");
        return 0;
    }
}

/// <summary>Lab "roomdiff a.wav b.wav": absolute response difference b - a (dB) of two room recordings, e.g. EQ on vs off.</summary>
internal static class RoomDiff
{
    public static int Run(string[] args)
    {
        var a = RoomAnalysis.Analyze(Load(args[1], out int ra), ra);
        var b = RoomAnalysis.Analyze(Load(args[2], out int rb), rb);
        for (int i = 0; i < a.Hz.Length; i += 2)
        {
            if (a.Hz[i] > 200) break;
            bool ok = a.Db[i] - a.NoiseDb[i] > 10 && b.Db[i] - b.NoiseDb[i] > 10;
            Console.WriteLine($"  {a.Hz[i],6:F1} Hz  diff {b.Db[i] - a.Db[i],6:F1} dB{(ok ? "" : "  (low SNR)")}");
        }
        return 0;
    }

    private static float[] Load(string path, out int rate)
    {
        using var wr = new NAudio.Wave.WaveFileReader(path);
        var r = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(wr);
        var all = new List<float>();
        var buf = new float[r.WaveFormat.SampleRate * r.WaveFormat.Channels];
        int n;
        while ((n = r.Read(buf, 0, buf.Length)) > 0) for (int i = 0; i < n; i += r.WaveFormat.Channels) all.Add(buf[i]);
        rate = r.WaveFormat.SampleRate;
        return all.ToArray();
    }
}
