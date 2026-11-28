using System.Numerics;
using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.Lab;

/// <summary>Capture of one endpoint (loopback or microphone) with QPC timestamps, mono (channel 0).</summary>
internal sealed class TimedCapture : IDisposable
{
    private readonly AudioClient _c;
    private readonly AudioCaptureClient _cap;
    private readonly AutoResetEvent _ev = new(false);
    private readonly SampleFormat _fmt;
    private readonly Thread _t;
    private volatile bool _stop;
    private readonly float[] _scratch;
    public readonly List<float> Samples = new(48000 * 30);
    public long T0 = -1;   // 100 ns QPC time of Samples[0]
    public int Rate => _fmt.Rate;
    public string Name { get; }
    public int Gaps;

    public TimedCapture(MMDevice dev, bool loopback)
    {
        Name = dev.FriendlyName;
        _c = dev.AudioClient;
        _fmt = new SampleFormat(_c.MixFormat);
        var flags = AudioClientStreamFlags.EventCallback | (loopback ? AudioClientStreamFlags.Loopback : 0);
        _c.Initialize(AudioClientShareMode.Shared, flags, 1_000_000, 0, _c.MixFormat, Guid.Empty);
        _c.SetEventHandle(_ev.SafeWaitHandle.DangerousGetHandle());
        _cap = _c.AudioCaptureClient;
        _scratch = new float[_c.BufferSize * 2 + 16];
        _t = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest };
        _c.Start();
        _t.Start();
    }

    private void Run()
    {
        var h = Native.EnterMmcss();
        while (!_stop)
        {
            _ev.WaitOne(5);
            while (_cap.GetNextPacketSize() > 0)
            {
                IntPtr p = _cap.GetBuffer(out int n, out var fl, out _, out long qpc);
                var s = _scratch.AsSpan(0, n * 2);
                if ((fl & AudioClientBufferFlags.Silent) != 0) s.Clear(); else _fmt.ToStereo(p, s, n);
                _cap.ReleaseBuffer(n);
                long now = Native.Now100ns();
                lock (Samples)
                {
                    if ((fl & AudioClientBufferFlags.DataDiscontinuity) != 0 && Samples.Count > 0) Gaps++;
                    _packets.Add((now, qpc, Samples.Count, n));
                    for (int i = 0; i < n; i++) Samples.Add(s[i * 2]);
                }
            }
        }
        Native.LeaveMmcss(h);
    }

    private readonly List<(long now, long qpc, int index, int frames)> _packets = new();

    /// <summary>
    /// Fixes T0 after capture. Per-packet QPC stamps say when the packet's first frame passed the
    /// device; the first packet after start can carry a stale stamp, so use the median over all
    /// packets. Also reports the arrival-time lower envelope as a cross-check.
    /// </summary>
    public void Finish()
    {
        lock (Samples)
        {
            if (_packets.Count == 0) { _slope = 1.0 / Rate; _intercept = 0; return; }
            var q = _packets.Where(p => p.qpc > 0).Select(p => p.qpc - (long)(p.index * 1e7 / Rate)).OrderBy(x => x).ToList();
            long arrival = _packets.Min(p => p.now - (long)((p.index + p.frames) * 1e7 / Rate));
            long qMed = q.Count > 0 ? q[q.Count / 2] : arrival;
            double spread = q.Count > 4 ? (q[(int)(q.Count * 0.9)] - q[(int)(q.Count * 0.1)]) / 1e4 : 0;
            T0 = qMed;
            ArrivalT0 = arrival * 1e-7;
            // The device's sample clock is not exactly nominal (cheap USB mics are hundreds of ppm off):
            // fit qpc = a + b*index over packets whose stamp agrees with the median line.
            var pts = _packets.Where(p => p.qpc > 0 && Math.Abs(p.qpc - (long)(p.index * 1e7 / Rate) - qMed) < 20_000).ToList();
            if (pts.Count > 10)
            {
                double mx = pts.Average(p => (double)p.index), my = pts.Average(p => (double)(p.qpc - qMed));
                double sxy = pts.Sum(p => (p.index - mx) * (p.qpc - qMed - my)), sxx = pts.Sum(p => (p.index - mx) * (p.index - mx));
                _slope = sxy / sxx * 1e-7;                  // seconds per sample
                _intercept = qMed * 1e-7 + (my - sxy / sxx * mx) * 1e-7;
            }
            else { _slope = 1.0 / Rate; _intercept = qMed * 1e-7; }
            if (Measure.Debug) Console.WriteLine($"  {Name}: {_packets.Count} packets, qpc-T0 spread p10-p90 {spread:F2} ms, arrival envelope - qpc T0 = {(arrival - qMed) / 1e4:F2} ms, clock {(1 / _slope / Rate - 1) * 1e6:+0;-0} ppm vs nominal");
        }
    }

    private double _slope, _intercept;
    /// <summary>Arrival-time lower envelope: seconds (QPC) at which sample 0 was available to us, assuming nominal rate.</summary>
    public double ArrivalT0 { get; private set; }

    public double TimeOf(double index) => _intercept + index * _slope;
    public double IndexOf(double time) => (time - _intercept) / _slope;

    public float[] Snapshot() { Finish(); lock (Samples) return Samples.ToArray(); }

    public void Dispose()
    {
        _stop = true; _t.Join(500);
        try { _c.Stop(); } catch { }
        _cap.Dispose(); _c.Dispose(); _ev.Dispose();
    }
}

/// <summary>Plays a prepared mono signal (to both channels) into a render device, shared mode.</summary>
internal sealed class SignalPlayer : IDisposable
{
    private readonly AudioClient _c;
    private readonly AudioRenderClient _r;
    private readonly SampleFormat _fmt;
    private readonly AutoResetEvent _ev = new(false);
    private readonly float[] _sig;
    private int _pos;

    public SignalPlayer(MMDevice dev, Func<int, float[]> makeSignal)
    {
        _c = dev.AudioClient;
        _fmt = new SampleFormat(_c.MixFormat);
        _sig = makeSignal(_fmt.Rate);
        _c.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, 200_000, 0, _c.MixFormat, Guid.Empty);
        _c.SetEventHandle(_ev.SafeWaitHandle.DangerousGetHandle());
        _r = _c.AudioRenderClient;
    }

    public int Rate => _fmt.Rate;

    public void PlayBlocking()
    {
        var buf = new float[_c.BufferSize * 2];
        Fill(buf);
        _c.Start();
        while (_pos < _sig.Length)
        {
            _ev.WaitOne(50);
            Fill(buf);
        }
        Thread.Sleep(100);
        _c.Stop();
    }

    private void Fill(float[] buf)
    {
        int space = _c.BufferSize - _c.CurrentPadding;
        if (space <= 0) return;
        for (int i = 0; i < space; i++)
        {
            float v = _pos < _sig.Length ? _sig[_pos] : 0;
            _pos++;
            buf[i * 2] = buf[i * 2 + 1] = v;
        }
        IntPtr p = _r.GetBuffer(space);
        _fmt.FromStereo(buf.AsSpan(0, space * 2), p, space);
        _r.ReleaseBuffer(space, AudioClientBufferFlags.None);
    }

    public void Dispose() { _r.Dispose(); _c.Dispose(); _ev.Dispose(); }
}

internal static class Measure
{
    private const double PulseSpacing = 0.5;
    public static readonly bool Debug = Environment.GetEnvironmentVariable("BASSSPLIT_VERBOSE") == "1";
    private static bool _debug => Debug;

    /// <summary>Pulse train: each pulse is a 60 Hz two-cycle Hann burst (survives the bass filter) plus a short click.</summary>
    private static float[] Pulses(int rate, int count, double lead = 0.3)
    {
        var s = new float[(int)((lead + count * PulseSpacing + 0.3) * rate)];
        int burstLen = (int)(2.0 / 60 * rate);
        for (int k = 0; k < count; k++)
        {
            int start = (int)((lead + k * PulseSpacing) * rate);
            for (int i = 0; i < burstLen; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / burstLen);
                s[start + i] += (float)(0.35 * w * Math.Sin(2 * Math.PI * 60 * i / rate));
            }
            for (int i = 0; i < 12; i++) s[start + i] += (float)(0.4 * (1 - i / 12.0));
        }
        return s;
    }

    private static float[] Clicks(int rate, int count, double lead = 0.3)
    {
        var s = new float[(int)((lead + count * PulseSpacing + 0.4) * rate)];
        for (int k = 0; k < count; k++)
        {
            int start = (int)((lead + k * PulseSpacing) * rate);
            // 3 cycles of 1.5 kHz under a Hann window (2 ms): loud on any speaker/mic, sharp in time.
            int len = (int)(3.0 / 1500 * rate);
            for (int i = 0; i < len; i++)
                s[start + i] = (float)(0.5 * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / len)) * Math.Sin(2 * Math.PI * 1500 * i / rate));
        }
        return s;
    }

    /// <summary>
    /// Electrical (software) delay: source-device mix point -> speaker-device mix point.
    /// Reference = source loopback run through the same DSP (mode/fc/mono), so the result is the pure
    /// pipeline delay; the crossover's own group delay is reported separately.
    /// </summary>
    public static int PathDelay(string[] args)
    {
        var mode = Enum.Parse<SplitMode>(Devices.Opt(args, "--mode") ?? "full", true);
        double fc = double.Parse(Devices.Opt(args, "--fc") ?? "100");
        int count = int.Parse(Devices.Opt(args, "--count") ?? "10");
        var (srcRef, outRef) = Devices.Pick(args);
        using var en = new MMDeviceEnumerator();
        using var src = DeviceCatalog.Resolve(en, srcRef) ?? throw new Exception("source not found");
        using var dst = DeviceCatalog.Resolve(en, outRef) ?? throw new Exception("output not found");
        Console.WriteLine($"source {srcRef!.Display} -> speakers {outRef!.Display}, assuming app mode {mode}, fc {fc} Hz");

        using var player = new SignalPlayer(src, r => Pulses(r, count));
        using var capSrc = new TimedCapture(src, loopback: true);
        using var capOut = new TimedCapture(dst, loopback: true);
        Thread.Sleep(300);
        player.PlayBlocking();
        Thread.Sleep(500);
        var a = capSrc.Snapshot();
        var b = capOut.Snapshot();
        if (capSrc.Rate != capOut.Rate) { Console.WriteLine("Different sample rates; pathdelay supports equal rates only."); return 1; }
        int fs = capSrc.Rate;

        // Reference through the same processing (gain 0 dB).
        var p = new EngineParams { Mode = (int)mode, CrossoverHz = fc, GainDb = 0, MonoSum = true };
        var dsp = new SpeakerDsp(fs, p);
        var st = new float[a.Length * 2];
        for (int i = 0; i < a.Length; i++) st[i * 2] = st[i * 2 + 1] = a[i];
        for (int off = 0; off < a.Length; off += 480) dsp.Process(st.AsSpan(off * 2), Math.Min(480, a.Length - off), p);
        var refSig = new float[a.Length];
        for (int i = 0; i < a.Length; i++) refSig[i] = st[i * 2];

        var delays = new List<double>();
        int win = (int)(0.08 * fs), maxLag = (int)(0.25 * fs);
        float thrA = Threshold(a, "source loopback"); Threshold(b, "speaker loopback");
        // Locate pulses in the raw source loopback.
        for (int i = 0; i < a.Length && delays.Count < count; i++)
        {
            if (Math.Abs(a[i]) < thrA) continue;
            int r0 = Math.Max(0, i - win / 4);
            int baseOut = (int)Math.Round(capOut.IndexOf(capSrc.TimeOf(r0)));
            double best = double.MinValue; int bestLag = -1;
            var corr = new double[maxLag];
            for (int lag = 0; lag < maxLag; lag++)
            {
                int o = baseOut + lag;
                if (o < 0 || o + win >= b.Length || r0 + win >= refSig.Length) { corr[lag] = 0; continue; }
                double c = Dot(refSig.AsSpan(r0, win), b.AsSpan(o, win));
                corr[lag] = c;
                if (c > best) { best = c; bestLag = lag; }
            }
            if (delays.Count == 0 && _debug) Console.WriteLine($"  pulse@{i} r0={r0} baseOut={baseOut} bestLag={bestLag} best={best:G4} b.Length={b.Length}");
            if (bestLag > 0 && bestLag < maxLag - 1)
            {
                double y0 = corr[bestLag - 1], y1 = corr[bestLag], y2 = corr[bestLag + 1];
                double frac = 0.5 * (y0 - y2) / (y0 - 2 * y1 + y2);
                double outIdx = baseOut + bestLag + (double.IsFinite(frac) ? frac : 0);
                delays.Add((capOut.TimeOf(outIdx) - capSrc.TimeOf(r0)) * 1000.0);
            }
            i += (int)(PulseSpacing * fs * 0.8);
        }
        Report("source mix -> speaker mix (software path)", delays);
        if (mode == SplitMode.Bass)
            Console.WriteLine($"plus LR4 group delay for bass content: {Lr4LowPass.GroupDelayAtDc(fc) * 1000:F2} ms at DC (fc {fc} Hz)");
        Console.WriteLine($"capture gaps: source {capSrc.Gaps}, speakers {capOut.Gaps}");
        return delays.Count > 0 ? 0 : 1;
    }

    /// <summary>
    /// Acoustic: clicks into the source device; mic onset time minus the click's time at the source mix
    /// point (source loopback). Run once with the mic on a headphone cup (speakers off) and once at the
    /// speaker (app in Full mode); the difference is the audible speaker-path lag.
    /// </summary>
    public static int Acoustic(string[] args)
    {
        string label = args.Length > 1 ? args[1] : "run";
        int count = int.Parse(Devices.Opt(args, "--count") ?? "10");
        var (srcRef, _) = Devices.Pick(args);
        using var en = new MMDeviceEnumerator();
        using var src = DeviceCatalog.Resolve(en, srcRef) ?? throw new Exception("source not found");
        using var mic = Devices.Open(en, DataFlow.Capture, Devices.Opt(args, "--mic") ?? "fifine", defaultIfNull: false);
        Console.WriteLine($"[{label}] clicks into {srcRef!.Display}, mic {mic.FriendlyName}");

        using var player = new SignalPlayer(src, r => Clicks(r, count));
        using var capSrc = new TimedCapture(src, loopback: true);
        using var capMic = new TimedCapture(mic, loopback: false);
        // --toggle-mute: first half with BassSplit muted (headphones only), then unmuted (speaker),
        // all in one recording so both halves share one time reference.
        bool toggle = args.Contains("--toggle-mute");
        // --alternate: speakers muted for even clicks, unmuted for odd ones. Each speaker click is compared with
        // the headphone clicks right before and after it, so the mic's drifting timeline cancels locally. The
        // straight-line drift fit of --toggle-mute can be off by ~0.5 ms: the fifine's drift changes speed
        // within one run (seen at the seat, 2026-11-28: -0.27 ms per click, then flat).
        bool alternate = args.Contains("--alternate");
        var toggles = new List<(double t, bool muted)>();                       // QPC time of each mute change
        double toggleAt = 0.3 + (count / 2) * PulseSpacing - PulseSpacing / 2; // between two clicks
        double toggleClock = double.NaN;                                      // capSrc time of the unmute
        Thread? toggler = null;
        if (toggle || alternate)
        {
            if (ControlPipe.Send("mute on") == null) { Console.WriteLine("BassSplit is not running (control pipe)."); return 1; }
            Thread.Sleep(300);
        }
        Thread.Sleep(400);
        if (toggle)
        {
            toggler = new Thread(() =>
            {
                Thread.Sleep((int)(toggleAt * 1000));
                toggleClock = Native.Now100ns() * 1e-7;
                ControlPipe.Send("mute off");
            }) { IsBackground = true };
            toggler.Start();
        }
        else if (alternate)
        {
            toggles.Add((Native.Now100ns() * 1e-7, true));
            toggler = new Thread(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int k = 0; k < count - 1; k++)
                {
                    int wait = (int)((0.3 + k * PulseSpacing + PulseSpacing / 2) * 1000 - sw.ElapsedMilliseconds);
                    if (wait > 0) Thread.Sleep(wait);
                    bool mute = k % 2 == 1;                     // after a muted (even) click: unmute
                    lock (toggles) toggles.Add((Native.Now100ns() * 1e-7, mute));
                    ControlPipe.Send(mute ? "mute on" : "mute off");
                }
            }) { IsBackground = true };
            toggler.Start();
        }
        player.PlayBlocking();
        toggler?.Join();
        Thread.Sleep(600);
        var a = capSrc.Snapshot();
        var m = capMic.Snapshot();
        int fsA = capSrc.Rate, fsM = capMic.Rate;
        var hpPts = new List<(double t, double ms)>();
        var spkPts = new List<(double t, double ms)>();

        if (fsA != fsM) { Console.WriteLine("source and mic sample rates differ; not supported"); return 1; }
        float thrA = Threshold(a, "source loopback"); Threshold(m, "mic");
        var lat = new List<double>();      // strongest arrival
        var clicks = new List<(double t, double ms, double peak, double snr)>(); // --alternate: every click
        var first = new List<double>();    // earlier of two arrivals (headphones) when both are heard
        var second = new List<double>();   // later arrival (speaker)
        int pre = (int)(0.02 * fsM), span = (int)(0.3 * fsM), halfCarrier = (int)(fsM / 1500.0 / 2) + 1;
        for (int i = 0; i < a.Length; i++)
        {
            if (Math.Abs(a[i]) < thrA) continue;
            // Matched filter: correlate the mic with the click exactly as it left the source mix.
            int t0 = Math.Max(0, i - (int)(0.0015 * fsA));
            int tlen = (int)(0.003 * fsA);
            int mStart = (int)Math.Round(capMic.IndexOf(capSrc.TimeOf(t0))) - pre;
            if (mStart < 0 || mStart + span + tlen >= m.Length || t0 + tlen >= a.Length) { i += (int)(PulseSpacing * fsA * 0.8); continue; }
            var tmpl = a.AsSpan(t0, tlen);
            var corr = new double[span];
            for (int lag = 0; lag < span; lag++) corr[lag] = Math.Abs(Dot(tmpl, m.AsSpan(mStart + lag, tlen)));
            // Envelope over half a carrier period so polarity/phase doesn't matter for peak picking.
            var env = new double[span];
            for (int k = 0; k < span; k++)
            {
                double mx = 0;
                for (int j = Math.Max(0, k - halfCarrier); j <= Math.Min(span - 1, k + halfCarrier); j++) mx = Math.Max(mx, corr[j]);
                env[k] = mx;
            }
            double floorC = env.OrderBy(x => x).ElementAt(span / 2);
            int p1 = Array.IndexOf(env, env.Max());
            double Ms(int k) => (capMic.TimeOf(mStart + k) - capSrc.TimeOf(t0)) * 1000;
            double snr = env[p1] / Math.Max(floorC, 1e-12);
            // All distinct arrivals (local maxima well above the floor), in time order.
            int sep = (int)(0.001 * fsM);
            var peaks = new List<int>();
            for (int k = 1; k < span - 1; k++)
            {
                if (env[k] < floorC * 8 || env[k] < env[k - 1] || env[k] < env[k + 1]) continue;
                if (peaks.Count > 0 && k - peaks[^1] < sep) { if (env[k] > env[peaks[^1]]) peaks[^1] = k; continue; }
                peaks.Add(k);
            }
            // Headphones = an arrival clearly before the strongest (speaker) one.
            int early = peaks.FirstOrDefault(k => k < p1 - (int)(0.004 * fsM), -1);
            // Or headphones after the speaker: the strongest arrival at least 5 ms after it.
            int late = peaks.Where(k => k > p1 + (int)(0.005 * fsM)).DefaultIfEmpty(-1).MaxBy(k => k < 0 ? 0 : env[k]);
            if (late >= 0 && Debug) Console.WriteLine($"    strongest later arrival: {Ms(late):F2} ms x{env[late] / floorC:F0} (speaker leads by {Ms(late) - Ms(p1):F2} ms if this is the headphones)");
            if (Debug) Console.WriteLine($"  click@{capSrc.TimeOf(i):F3}: strongest x{snr:F0} at {Ms(p1):F2} ms; arrivals " +
                string.Join(", ", peaks.Take(30).Select(k => $"{Ms(k):F1}ms x{env[k] / floorC:F0}")));
            if (snr > 6) lat.Add(Ms(p1));
            if (alternate) clicks.Add((capSrc.TimeOf(i), Ms(p1), env[p1], snr));
            if (early >= 0) { first.Add(Ms(early)); second.Add(Ms(p1)); }
            if (toggle && snr > 6)
            {
                // Arrival-time clock (QPC) of this click vs the moment we sent "mute off".
                // Leave a 100 ms guard for the 15 ms gain ramp and pipe delay.
                double tc = capSrc.TimeOf(i);
                if (tc < toggleClock - 0.1) hpPts.Add((tc, Ms(p1)));
                else if (tc > toggleClock + 0.1) spkPts.Add((tc, Ms(p1)));
            }
            i += (int)(PulseSpacing * fsA * 0.8);
        }
        if (toggle)
        {
            ControlPipe.Send("mute off");
            if (hpPts.Count >= 2 && spkPts.Count >= 2)
            {
                // The cheap mic's timeline drifts linearly; fit ms = a_group + b*t with one shared slope b.
                double t0r = hpPts[0].t;
                var all = hpPts.Select(p => (p.t - t0r, p.ms, g: 0)).Concat(spkPts.Select(p => (p.t - t0r, p.ms, g: 1))).ToList();
                double MeanT(int g) => all.Where(x => x.g == g).Average(x => x.Item1);
                double MeanY(int g) => all.Where(x => x.g == g).Average(x => x.ms);
                double sxy = all.Sum(x => (x.Item1 - MeanT(x.g)) * (x.ms - MeanY(x.g)));
                double sxx = all.Sum(x => (x.Item1 - MeanT(x.g)) * (x.Item1 - MeanT(x.g)));
                double b = sxx > 0 ? sxy / sxx : 0;
                double aHp = MeanY(0) - b * MeanT(0), aSpk = MeanY(1) - b * MeanT(1);
                double resid = all.Max(x => Math.Abs(x.ms - ((x.g == 0 ? aHp : aSpk) + b * x.Item1)));
                Report($"[{label}] headphones only (muted half)", hpPts.Select(p => p.ms).ToList());
                Report($"[{label}] speaker (unmuted half)", spkPts.Select(p => p.ms).ToList());
                Console.WriteLine($"[{label}] mic timeline drift {b:F2} ms/s removed; max fit residual {resid:F2} ms");
                Console.WriteLine($"[{label}] AUDIBLE OFFSET speaker - headphones: {aSpk - aHp:+0.00;-0.00} ms  (positive = speaker later)");
            }
            else Console.WriteLine($"[{label}] toggle: not enough clicks in each half (hp {hpPts.Count}, spk {spkPts.Count})");
        }
        if (alternate)
        {
            ControlPipe.Send("mute off");
            // Which clicks played with the speakers muted: the last mute change before the click, at least 100 ms
            // before it (pipe + engine + 15 ms gain ramp) and the next one at least 100 ms after it.
            var hp = new List<(double t, double ms, double peak)>();
            var spk = new List<(double t, double ms, double peak)>();
            foreach (var c in clicks)
            {
                if (c.snr < 10) continue;
                int last = toggles.FindLastIndex(x => x.t < c.t);
                if (last < 0 || c.t - toggles[last].t < 0.1) continue;
                if (last + 1 < toggles.Count && toggles[last + 1].t - c.t < 0.1) continue;
                (toggles[last].muted ? hp : spk).Add((c.t, c.ms, c.peak));
            }
            // Each speaker click minus the headphone time interpolated from its neighbours on both sides.
            var diffs = new List<double>();
            foreach (var s in spk)
            {
                int b = hp.FindLastIndex(h => h.t < s.t);
                if (b < 0 || b + 1 >= hp.Count) continue;
                var (h0, h1) = (hp[b], hp[b + 1]);
                if (h1.t - h0.t > 1.2) continue;               // a neighbour missing: no local reference
                double hpAt = h0.ms + (h1.ms - h0.ms) * (s.t - h0.t) / (h1.t - h0.t);
                diffs.Add(s.ms - hpAt);
            }
            Report($"[{label}] headphones only (muted clicks)", hp.Select(p => p.ms).ToList());
            Report($"[{label}] speaker (unmuted clicks)", spk.Select(p => p.ms).ToList());
            if (hp.Count > 0 && spk.Count > 0)
            {
                double Med(IEnumerable<double> v) { var s = v.OrderBy(x => x).ToList(); return s[s.Count / 2]; }
                double ratio = 20 * Math.Log10(Med(spk.Select(p => p.peak)) / Med(hp.Select(p => p.peak)));
                Console.WriteLine($"[{label}] unmuted clicks are {ratio:+0.0;-0.0} dB vs headphones alone" +
                    (ratio < 6 ? "  (under 6 dB: the strongest arrival may still be the headphones; move the cup away)" : ""));
            }
            Report($"[{label}] AUDIBLE OFFSET speaker - headphones, per speaker click (positive = speaker later)", diffs);
        }
        Report($"[{label}] source mix -> mic, strongest arrival", lat);
        if (first.Count > 0)
        {
            Report($"[{label}] first arrival (headphones)", first);
            Report($"[{label}] second arrival (speaker)", second);
            Report($"[{label}] AUDIBLE LAG speaker - headphones", second.Zip(first, (s, f) => s - f).ToList());
        }
        Console.WriteLine($"capture gaps: source {capSrc.Gaps}, mic {capMic.Gaps}");
        return lat.Count > 0 ? 0 : 1;
    }

    /// <summary>Half the peak: robust to the source volume scaling the loopback signal.</summary>
    private static float Threshold(float[] x, string name)
    {
        float pk = 0;
        foreach (var v in x) pk = Math.Max(pk, Math.Abs(v));
        Console.WriteLine($"{name}: {x.Length} samples, peak {pk:F4} ({20 * Math.Log10(Math.Max(pk, 1e-9)):F1} dBFS)");
        return Math.Max(pk * 0.5f, 1e-4f);
    }

    private static void Report(string what, List<double> v)
    {
        if (v.Count == 0) { Console.WriteLine($"{what}: no pulses detected"); return; }
        var s = v.OrderBy(x => x).ToList();
        Console.WriteLine($"{what}: n={s.Count} median {s[s.Count / 2]:F2} ms, min {s[0]:F2}, max {s[^1]:F2}, spread {s[^1] - s[0]:F2} ms");
        Console.WriteLine("  each: " + string.Join(" ", v.Select(x => x.ToString("F2"))));
    }

    private static double Dot(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
    {
        int n = x.Length, i = 0;
        var acc = Vector<float>.Zero;
        int w = Vector<float>.Count;
        for (; i <= n - w; i += w) acc += new Vector<float>(x.Slice(i)) * new Vector<float>(y.Slice(i));
        double s = Vector.Dot(acc, Vector<float>.One);
        for (; i < n; i++) s += x[i] * y[i];
        return s;
    }
}
