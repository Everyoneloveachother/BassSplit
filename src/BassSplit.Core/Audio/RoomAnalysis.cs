using NAudio.CoreAudioApi;

namespace BassSplit.Audio;

/// <summary>
/// The room measurement signal: an exponential (log) sine sweep, played by <see cref="SpeakerDsp"/> on the
/// speakers only. Defined in continuous time so the analysis can rebuild it at any sample rate.
/// Layout: <see cref="PreSeconds"/> of silence (the music fades out), the sweep, <see cref="PostSeconds"/>
/// of silence (the room's ring-out is recorded before the music fades back in).
/// </summary>
public static class RoomSweep
{
    public const double F1 = 10, F2 = 1000;
    public const double SweepSeconds = 8.0, PreSeconds = 0.3, PostSeconds = 1.0;
    public const double FadeInSeconds = 0.25, FadeOutSeconds = 0.03;
    /// <summary>-12 dBFS before the speaker volume: about as loud as the bass of loud music.</summary>
    public const double Level = 0.25;
    public const double TotalSeconds = PreSeconds + SweepSeconds + PostSeconds;
    private static readonly double L = SweepSeconds / Math.Log(F2 / F1);

    /// <summary>Signal value at <paramref name="t"/> seconds after the measurement starts.</summary>
    public static double At(double t)
    {
        double tau = t - PreSeconds;
        if (tau < 0 || tau >= SweepSeconds) return 0;
        double env = 1;
        if (tau < FadeInSeconds) env = 0.5 - 0.5 * Math.Cos(Math.PI * tau / FadeInSeconds);
        else if (tau > SweepSeconds - FadeOutSeconds) env = 0.5 - 0.5 * Math.Cos(Math.PI * (SweepSeconds - tau) / FadeOutSeconds);
        return Level * env * Math.Sin(2 * Math.PI * F1 * L * (Math.Exp(tau / L) - 1));
    }

    /// <summary>How far before the main response a k-th harmonic distortion product lands after deconvolution.</summary>
    public static double HarmonicLeadSeconds(int k) => L * Math.Log(k);
}

/// <summary>One room-correction band, as stored in settings.</summary>
public sealed class EqBand
{
    public double Hz { get; set; }
    public double Db { get; set; }
    public double Q { get; set; }

    public EqBand() { }
    public EqBand(double hz, double db, double q) { Hz = hz; Db = db; Q = q; }
    public EqBand Clone() => new(Hz, Db, Q);
    public override string ToString() => $"{Hz:F1} Hz {Db:F1} dB Q {Q:F1}";
}

/// <summary>
/// A measured room response, as stored in settings: the speakers and the room only (the crossover and the
/// EQ that were active while measuring are taken out), on a 1/48-octave grid, 0 dB = the typical bass level.
/// </summary>
public sealed class RoomCurve
{
    public DateTime When { get; set; }
    public string Mic { get; set; } = "";
    public double[] Hz { get; set; } = Array.Empty<double>();
    public double[] Db { get; set; } = Array.Empty<double>();
    /// <summary>Points with enough signal over the room noise (10 dB); the rest are not drawn or fitted.</summary>
    public bool[] Valid { get; set; } = Array.Empty<bool>();
    /// <summary>Median signal-to-noise over 25-200 Hz.</summary>
    public double SnrDb { get; set; }
    public string Mode { get; set; } = "";
    public double CrossoverHz { get; set; }
}

/// <summary>Result of <see cref="RoomAnalysis.Analyze"/>: response as heard (everything the speakers played included).</summary>
public sealed record RoomRaw(double[] Hz, double[] Db, double[] NoiseDb, double DelayMs, float MicPeak);

/// <summary>
/// Room measurement maths (UI process and Lab only; allocates freely).
/// Analyze: decimate the mic recording, deconvolve it with the known sweep (regularised spectral division),
/// window the impulse response (0.5 s: long enough for bass room modes to ring out), and take a 1/12-octave
/// smoothed magnitude. The same window placed before the response (where the log sweep leaves only noise,
/// between the main response and its harmonic distortion) gives the noise floor.
/// Suggest: greedy peak picking plus a short coordinate-descent refinement of cut-only bell filters.
/// </summary>
public static class RoomAnalysis
{
    public const double GridLo = 15, GridHi = 400, GridStepOct = 1.0 / 48, SmoothOct = 1.0 / 12;
    public const double MinSnrDb = 10;
    public const double PeakThresholdDb = 3.0;
    public const double BaselineHalfOct = 0.5;
    private const double AnalysisRate = 6000;
    // The window starts well before the loudest point: a bass-band response builds up over tens of ms, and a window
    // starting 10 ms early cut a different part of it off each run (identical runs differed by up to 8 dB).
    private const double WindowSeconds = 0.6, PreWindowSeconds = 0.1, FadeOutSeconds = 0.15, FadeInSeconds = 0.03;

    public static double[] Grid()
    {
        int n = (int)Math.Floor(Math.Log2(GridHi / GridLo) / GridStepOct) + 1;
        var g = new double[n];
        for (int i = 0; i < n; i++) g[i] = GridLo * Math.Pow(2, i * GridStepOct);
        return g;
    }

    /// <summary>Linkwitz-Riley 4 low-pass magnitude (dB) as the engine runs it (TPT, prewarped bilinear).</summary>
    public static double Lr4Db(double f, double fc, double fs = 48000)
    {
        double w = Math.Tan(Math.PI * Math.Min(f, fs * 0.4999) / fs) / Math.Tan(Math.PI * Math.Min(fc, fs * 0.45) / fs);
        return -20 * Math.Log10(1 + w * w * w * w);
    }

    /// <summary>Sum of all bands (dB) at <paramref name="f"/>.</summary>
    public static double EqDb(double f, IEnumerable<EqBand> bands)
    {
        double s = 0;
        foreach (var b in bands) s += PeakingEq.BandDb(f, b.Hz, b.Db, b.Q);
        return s;
    }

    /// <summary>Range whose median level becomes 0 dB, and range the cuts are fitted in, for a mode/crossover.</summary>
    public static (double Lo, double Hi) ReferenceRange(SplitMode mode, double fc) => (30, mode == SplitMode.Bass ? Math.Max(45, 0.9 * fc) : 200);
    public static (double Lo, double Hi) FitRange(SplitMode mode, double fc) => (20, mode == SplitMode.Bass ? Math.Min(1.5 * fc, 250) : 250);

    public static RoomRaw Analyze(float[] mic, int rate)
    {
        float peak = 0;
        foreach (var v in mic) peak = Math.Max(peak, Math.Abs(v));

        // 1. Decimate to ~6 kHz (everything of interest is below 1 kHz).
        int d = Math.Max(1, (int)(rate / AnalysisRate));
        double fs = (double)rate / d;
        int taps = 16 * d + 1, half = taps / 2;
        double cut = Math.Min(2000, 0.4 * fs) / rate;
        var h = new double[taps];
        double hs = 0;
        for (int k = 0; k < taps; k++)
        {
            int m = k - half;
            double sinc = m == 0 ? 2 * cut : Math.Sin(2 * Math.PI * cut * m) / (Math.PI * m);
            double w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * k / (taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * k / (taps - 1));
            h[k] = sinc * w;
            hs += h[k];
        }
        for (int k = 0; k < taps; k++) h[k] /= hs;
        int len = mic.Length / d;
        int refLen = (int)(RoomSweep.TotalSeconds * fs);
        int n = 1;
        while (n < len + refLen) n <<= 1;

        var rr = new double[n]; var ri = new double[n];
        for (int i = 0; i < len; i++)
        {
            double acc = 0;
            int c = i * d - half;
            for (int k = 0; k < taps; k++)
            {
                int j = c + k;
                if ((uint)j < (uint)mic.Length) acc += h[k] * mic[j];
            }
            rr[i] = acc;
        }
        var sr = new double[n]; var si = new double[n];
        for (int i = 0; i < refLen; i++) sr[i] = RoomSweep.At(i / fs);

        // 2. Deconvolve: IR = IFFT(R conj(S) / (|S|^2 + eps)).
        Fft.Transform(rr, ri, false);
        Fft.Transform(sr, si, false);
        double maxS = 0;
        for (int k = 0; k < n; k++) maxS = Math.Max(maxS, sr[k] * sr[k] + si[k] * si[k]);
        double eps = maxS * 1e-4;
        for (int k = 0; k < n; k++)
        {
            double s2 = sr[k] * sr[k] + si[k] * si[k] + eps;
            double re = (rr[k] * sr[k] + ri[k] * si[k]) / s2;
            double im = (ri[k] * sr[k] - rr[k] * si[k]) / s2;
            rr[k] = re; ri[k] = im;
        }
        Fft.Transform(rr, ri, true);
        int pk = 0;
        double best = 0;
        for (int i = 0; i < n; i++) { double a = Math.Abs(rr[i]); if (a > best) { best = a; pk = i; } }
        if (pk > n / 2) throw new InvalidOperationException("The sweep wasn't found in the recording (did the speakers play it?).");

        // 3. Window the response and an equal stretch of noise before it.
        int wl = (int)(WindowSeconds * fs);
        int nf = 1;
        while (nf < 4 * wl) nf <<= 1;      // ~0.37 Hz bins
        var sig = Spectrum(rr, pk - (int)(PreWindowSeconds * fs), wl, nf, fs);
        int noiseStart = pk - (int)((PreWindowSeconds + WindowSeconds + 0.02) * fs);
        var noise = Spectrum(rr, noiseStart, wl, nf, fs);

        // 4. 1/12-octave smoothing on the grid.
        var grid = Grid();
        var db = new double[grid.Length];
        var ndb = new double[grid.Length];
        double df = fs / nf;
        for (int g = 0; g < grid.Length; g++)
        {
            double lo = grid[g] * Math.Pow(2, -SmoothOct / 2), hi = grid[g] * Math.Pow(2, SmoothOct / 2);
            int k0 = (int)Math.Ceiling(lo / df), k1 = (int)Math.Floor(hi / df);
            if (k1 < k0) k0 = k1 = (int)Math.Round(grid[g] / df);
            double ps = 0, pn = 0;
            for (int k = k0; k <= k1; k++) { ps += sig[k]; pn += noise[k]; }
            int cnt = k1 - k0 + 1;
            db[g] = 10 * Math.Log10(ps / cnt + 1e-30);
            ndb[g] = 10 * Math.Log10(pn / cnt + 1e-30);
        }
        return new RoomRaw(grid, db, ndb, pk / fs * 1000, peak);
    }

    /// <summary>Power spectrum of x[start .. start+len) (circular), half-Hann fades at both ends, zero-padded to nf.</summary>
    private static double[] Spectrum(double[] x, int start, int len, int nf, double fs)
    {
        var re = new double[nf]; var im = new double[nf];
        int n = x.Length;
        int fin = Math.Max(1, (int)(FadeInSeconds * fs)), fout = Math.Max(1, (int)(FadeOutSeconds * fs));
        for (int i = 0; i < len; i++)
        {
            double w = 1;
            if (i < fin) w = 0.5 - 0.5 * Math.Cos(Math.PI * i / fin);
            else if (i >= len - fout) w = 0.5 - 0.5 * Math.Cos(Math.PI * (len - 1 - i) / fout);
            re[i] = x[((start + i) % n + n) % n] * w;
        }
        Fft.Transform(re, im, false);
        var p = new double[nf / 2 + 1];
        for (int k = 0; k < p.Length; k++) p[k] = re[k] * re[k] + im[k] * im[k];
        return p;
    }

    /// <summary>
    /// Turns a raw measurement into the stored curve: takes out what the speaker path played on top of the room
    /// (<paramref name="playedDb"/>: crossover and EQ at the time), marks low-SNR points, sets 0 dB to the median
    /// level over the reference range.
    /// </summary>
    public static RoomCurve ToCurve(RoomRaw raw, Func<double, double> playedDb, SplitMode mode, double fc, string mic)
    {
        int n = raw.Hz.Length;
        var db = new double[n];
        var valid = new bool[n];
        var snr = new List<double>();
        for (int i = 0; i < n; i++)
        {
            double s = raw.Db[i] - raw.NoiseDb[i];
            valid[i] = s >= MinSnrDb;
            db[i] = raw.Db[i] - playedDb(raw.Hz[i]);
            if (raw.Hz[i] >= 25 && raw.Hz[i] <= 200) snr.Add(s);
        }
        var (lo, hi) = ReferenceRange(mode, fc);
        var refPts = Enumerable.Range(0, n).Where(i => valid[i] && raw.Hz[i] >= lo && raw.Hz[i] <= hi).Select(i => db[i]).OrderBy(x => x).ToList();
        double level = refPts.Count > 0 ? refPts[refPts.Count / 2] : 0;
        for (int i = 0; i < n; i++) db[i] = Math.Round(db[i] - level, 2);
        snr.Sort();
        return new RoomCurve
        {
            When = DateTime.Now, Mic = mic, Hz = raw.Hz.Select(f => Math.Round(f, 3)).ToArray(), Db = db, Valid = valid,
            SnrDb = snr.Count > 0 ? Math.Round(snr[snr.Count / 2], 1) : 0, Mode = mode.ToString(), CrossoverHz = fc,
        };
    }

    /// <summary>
    /// The response's own trend: at each valid point, the median of the valid points within half an octave either
    /// side (NaN where too few). Room modes are narrow peaks and stand out from it; the broad shape (a speaker or a
    /// cheap mic rolling off, the overall bass level) follows it and is left to the volume and crossover sliders.
    /// The cuts aim for this line, not a fixed level: aiming for a fixed level cut whole octaves when the speakers
    /// (or the mic) were weaker in the deep bass (first real run, 2026-11-28: 3 cuts of 10-12 dB at 80-130 Hz).
    /// At a bend (flat on one side, rolling off on the other) the centred median sinks into the roll-off and the
    /// start of the flat part looks like a peak: the seat measurement (2026-11-28) got a -4.4 dB cut at 39 Hz that
    /// way, at a bend that looked the same right at the speaker. So where the medians of the half octave below and
    /// the half octave above disagree by more than <see cref="BendStartDb"/>, the line moves toward the higher one
    /// (all the way at <see cref="BendFullDb"/>). Not always the higher one: a mode next to a dip (common) then
    /// measured too small and went uncut (selftest's simulated room).
    /// </summary>
    public static double[] Baseline(RoomCurve c)
    {
        int n = c.Hz.Length;
        var b = new double[n];
        var all = new List<double>();
        var below = new List<double>();
        var above = new List<double>();
        for (int i = 0; i < n; i++)
        {
            b[i] = double.NaN;
            if (!c.Valid[i]) continue;
            all.Clear();
            below.Clear();
            above.Clear();
            for (int j = 0; j < n; j++)
            {
                if (!c.Valid[j]) continue;
                double oct = Math.Log2(c.Hz[j] / c.Hz[i]);
                if (Math.Abs(oct) > BaselineHalfOct) continue;
                all.Add(c.Db[j]);
                if (oct <= 0) below.Add(c.Db[j]);
                if (oct >= 0) above.Add(c.Db[j]);
            }
            if (all.Count < 12) continue;
            double m = Median(all);
            if (below.Count >= 6 && above.Count >= 6)
            {
                double lo = Median(below), hi = Median(above);
                double w = Math.Clamp((Math.Abs(hi - lo) - BendStartDb) / (BendFullDb - BendStartDb), 0, 1);
                m += w * Math.Max(0, Math.Max(lo, hi) - m);
            }
            b[i] = m;
        }
        return b;
    }

    private const double BendStartDb = 3, BendFullDb = 6;

    private static double Median(List<double> v)
    {
        v.Sort();
        return v[v.Count / 2];
    }

    /// <summary>Highest point above the trend (<see cref="Baseline"/>) within [lo, hi], with the given bands applied (null = none).</summary>
    public static double PeakAbove(RoomCurve c, double lo, double hi, IReadOnlyList<EqBand>? bands)
    {
        var bl = Baseline(c);
        double max = double.NegativeInfinity;
        for (int i = 0; i < c.Hz.Length; i++)
        {
            if (!c.Valid[i] || double.IsNaN(bl[i]) || c.Hz[i] < lo || c.Hz[i] > hi) continue;
            max = Math.Max(max, c.Db[i] - bl[i] + (bands == null ? 0 : EqDb(c.Hz[i], bands)));
        }
        return double.IsFinite(max) ? Math.Round(max, 1) : 0;
    }

    /// <summary>
    /// Cut-only bands that bring the room's peaks down to the trend (<see cref="Baseline"/>) within [<paramref name="lo"/>, <paramref name="hi"/>].
    /// Peaks under <see cref="PeakThresholdDb"/> are left alone; dips are never filled (boosting a room null only
    /// wastes amplifier power and still doesn't fill it).
    /// </summary>
    public static List<EqBand> Suggest(RoomCurve c, double lo, double hi, int maxBands = PeakingEq.MaxBands)
    {
        var bl = Baseline(c);
        var idx = Enumerable.Range(0, c.Hz.Length).Where(i => c.Valid[i] && !double.IsNaN(bl[i]) && c.Hz[i] >= lo && c.Hz[i] <= hi).ToArray();
        var bands = new List<EqBand>();
        if (idx.Length < 4) return bands;
        double[] Residual()
        {
            var e = new double[idx.Length];
            for (int j = 0; j < idx.Length; j++) e[j] = c.Db[idx[j]] - bl[idx[j]] + EqDb(c.Hz[idx[j]], bands);
            return e;
        }

        // Greedy: biggest peak first; width from where it falls to half its height.
        for (int it = 0; it < maxBands; it++)
        {
            var e = Residual();
            int p = 0;
            for (int j = 1; j < e.Length; j++) if (e[j] > e[p]) p = j;
            double height = e[p];
            if (height < PeakThresholdDb) break;
            int a = p, b = p;
            while (a > 0 && e[a - 1] > height / 2 && idx[a - 1] == idx[a] - 1) a--;
            while (b < e.Length - 1 && e[b + 1] > height / 2 && idx[b + 1] == idx[b] + 1) b++;
            double bw = Math.Max(1.0 / 12, Math.Log2(c.Hz[idx[b]] / c.Hz[idx[a]]));
            double q = Math.Sqrt(Math.Pow(2, bw)) / (Math.Pow(2, bw) - 1);
            bands.Add(new EqBand(c.Hz[idx[p]], -Math.Min(height, 12), Math.Clamp(q, 1, 12)));
        }
        if (bands.Count == 0) return bands;

        // Refine: over-cutting (below the trend) costs half as much as a peak left standing.
        double Cost()
        {
            double s = 0;
            foreach (var v in Residual()) s += v > 0 ? v * v : 0.5 * v * v;
            return s;
        }
        double cost = Cost();
        double fStep = 1.0 / 24, gStep = 1.0, qStep = 0.15;
        for (int pass = 0; pass < 60 && (fStep > 1.0 / 400 || gStep > 0.05); pass++)
        {
            bool improved = false;
            foreach (var bd in bands)
            {
                foreach (int dir in new[] { 1, -1 })
                {
                    improved |= Try(bd, () => bd.Hz *= Math.Pow(2, dir * fStep), () => bd.Hz /= Math.Pow(2, dir * fStep), () => bd.Hz >= lo * 0.9 && bd.Hz <= hi * 1.1);
                    improved |= Try(bd, () => bd.Db += dir * gStep, () => bd.Db -= dir * gStep, () => bd.Db is >= -12 and <= 0);
                    improved |= Try(bd, () => bd.Q *= Math.Exp(dir * qStep), () => bd.Q /= Math.Exp(dir * qStep), () => bd.Q is >= 1 and <= 12);
                }
            }
            if (!improved) { fStep /= 2; gStep /= 2; qStep /= 2; }
        }
        bool Try(EqBand bd, Action apply, Action undo, Func<bool> ok)
        {
            apply();
            if (ok())
            {
                double cc = Cost();
                if (cc < cost - 1e-9) { cost = cc; return true; }
            }
            undo();
            return false;
        }

        return bands.Where(b => b.Db <= -1.0)
            .Select(b => new EqBand(Math.Round(b.Hz, 1), Math.Round(b.Db, 1), Math.Round(b.Q, 2)))
            .OrderBy(b => b.Hz).ToList();
    }
}

/// <summary>In-place radix-2 complex FFT (length a power of two). Inverse is scaled by 1/n.</summary>
public static class Fft
{
    public static void Transform(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        if ((n & (n - 1)) != 0) throw new ArgumentException("FFT length must be a power of two");
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        var cos = new double[n / 2]; var sin = new double[n / 2];
        double sign = inverse ? 1 : -1;
        for (int k = 0; k < n / 2; k++) { cos[k] = Math.Cos(2 * Math.PI * k / n); sin[k] = sign * Math.Sin(2 * Math.PI * k / n); }
        for (int len = 2; len <= n; len <<= 1)
        {
            int halfLen = len >> 1, step = n / len;
            for (int i = 0; i < n; i += len)
            {
                for (int k = 0; k < halfLen; k++)
                {
                    double wr = cos[k * step], wi = sin[k * step];
                    int a = i + k, b = a + halfLen;
                    double xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - xr; im[b] = im[a] - xi;
                    re[a] += xr; im[a] += xi;
                }
            }
        }
        if (inverse)
        {
            double s = 1.0 / n;
            for (int i = 0; i < n; i++) { re[i] *= s; im[i] *= s; }
        }
    }
}

/// <summary>Records one microphone (shared mode, channel 0) on its own thread. UI process / Lab only.</summary>
public sealed class MicRecorder : IDisposable
{
    private readonly AudioClient _c;
    private readonly AudioCaptureClient _cap;
    private readonly AutoResetEvent _ev = new(false);
    private readonly SampleFormat _fmt;
    private readonly Thread _t;
    private readonly List<float> _samples = new(48000 * 15);
    private volatile bool _stop;
    private float[] _scratch;

    public MicRecorder(MMDevice dev)
    {
        Name = dev.FriendlyName;
        _c = dev.AudioClient;
        _fmt = new SampleFormat(_c.MixFormat);
        _c.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, 1_000_000, 0, _c.MixFormat, Guid.Empty);
        _c.SetEventHandle(_ev.SafeWaitHandle.DangerousGetHandle());
        _cap = _c.AudioCaptureClient;
        _scratch = new float[_c.BufferSize * 2 + 16];
        _t = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "BassSplit mic" };
        _c.Start();
        _t.Start();
    }

    public string Name { get; }
    public int Rate => _fmt.Rate;
    public int Count { get { lock (_samples) return _samples.Count; } }

    private void Run()
    {
        while (!_stop)
        {
            _ev.WaitOne(20);
            int size;
            while (!_stop && (size = _cap.GetNextPacketSize()) > 0)
            {
                IntPtr p = _cap.GetBuffer(out int n, out var fl, out _, out _);
                if (_scratch.Length < n * 2) _scratch = new float[n * 2];
                var s = _scratch.AsSpan(0, n * 2);
                if ((fl & AudioClientBufferFlags.Silent) != 0) s.Clear(); else _fmt.ToStereo(p, s, n);
                _cap.ReleaseBuffer(n);
                lock (_samples) for (int i = 0; i < n; i++) _samples.Add(s[i * 2]);
            }
        }
    }

    public float[] Stop()
    {
        _stop = true;
        _t.Join(1000);
        try { _c.Stop(); } catch { }
        lock (_samples) return _samples.ToArray();
    }

    public void Dispose()
    {
        if (!_stop) Stop();
        _cap.Dispose(); _c.Dispose(); _ev.Dispose();
    }
}
