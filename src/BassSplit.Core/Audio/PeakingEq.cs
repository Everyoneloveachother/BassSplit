namespace BassSplit.Audio;

/// <summary>
/// Room correction on the speaker path: up to <see cref="MaxBands"/> bell (peaking) filters, meant for cuts
/// at the bass frequencies the room boosts. Each band is a Cytomic/Simper TPT state-variable bell, the same
/// structure as <see cref="Lr4LowPass"/>, so frequency, depth and width can move while audio runs without
/// zipper noise. Parameters glide (40 ms); turning the EQ off glides every band to 0 dB, where a bell is an
/// exact pass-through, so on/off never clicks. Minimum phase, no look-ahead: adds no latency.
/// </summary>
public sealed class PeakingEq
{
    public const int MaxBands = 4;
    public const double MinHz = 15, MaxHz = 500, MinDb = -15, MaxDb = 0, MinQ = 0.5, MaxQ = 15;
    private const double Tau = 0.040;     // s, parameter glide
    private const int Block = 16;         // samples between coefficient updates

    private readonly double _fs, _alpha;
    private readonly double[] _hz = new double[MaxBands], _db = new double[MaxBands], _q = new double[MaxBands];
    private readonly double[] _a1 = new double[MaxBands], _a2 = new double[MaxBands], _a3 = new double[MaxBands], _m1 = new double[MaxBands];
    private readonly double[] _s = new double[MaxBands * 4]; // per band: L ic1, ic2, R ic1, ic2
    private int _counter;
    private bool _active;   // any band not at 0 dB (skip the maths while everything is flat)

    public PeakingEq(double sampleRate, EngineParams p)
    {
        _fs = sampleRate;
        _alpha = 1 - Math.Exp(-Block / (Tau * sampleRate));
        for (int b = 0; b < MaxBands; b++) { _hz[b] = 100; _q[b] = 1; _db[b] = 0; }
        // Start where the parameters are: a new pipeline should not glide in from flat.
        for (int b = 0; b < MaxBands; b++)
        {
            Target(p, b, out _hz[b], out _db[b], out _q[b]);
            Coefs(b);
        }
        _active = AnyActive();
    }

    private void Target(EngineParams p, int b, out double hz, out double db, out double q)
    {
        hz = p.EqHz[b];
        db = p.EqDb[b];
        q = p.EqQ[b];
        // A removed band fades out where it is (moving it while it fades would sweep a notch through the music).
        if (!double.IsFinite(hz) || hz <= 0) { hz = _hz[b]; db = 0; q = _q[b]; }
        if (!double.IsFinite(db)) db = 0;
        if (!double.IsFinite(q) || q <= 0) q = 1;
        hz = Math.Clamp(hz, MinHz, MaxHz);
        db = p.EqEnabled ? Math.Clamp(db, MinDb, MaxDb) : 0;
        q = Math.Clamp(q, MinQ, MaxQ);
    }

    private bool AnyActive()
    {
        for (int b = 0; b < MaxBands; b++) if (Math.Abs(_db[b]) > 1e-4) return true;
        return false;
    }

    private void Coefs(int b)
    {
        double g = Math.Tan(Math.PI * Math.Min(_hz[b], _fs * 0.45) / _fs);
        double a = Math.Pow(10, _db[b] / 40);
        double k = 1 / (_q[b] * a);
        _a1[b] = 1 / (1 + g * (g + k));
        _a2[b] = g * _a1[b];
        _a3[b] = g * _a2[b];
        _m1[b] = k * (a * a - 1);
    }

    /// <summary>Glide toward the parameters (called once per sample; works every <see cref="Block"/> samples).</summary>
    public void Tick(EngineParams p)
    {
        if (++_counter < Block) return;
        _counter = 0;
        bool active = false;
        for (int b = 0; b < MaxBands; b++)
        {
            Target(p, b, out double hz, out double db, out double q);
            bool flat = Math.Abs(_db[b]) < 0.02;
            if (flat)
            {
                // A flat bell passes everything whatever its frequency: move there at once, then fade in.
                _hz[b] = hz; _q[b] = q;
            }
            bool changed = false;
            // A narrow band rings for about Q/(pi f) seconds; changing it faster than that makes it overshoot
            // (a brief swell on a tone inside the notch). Glide at least twice that slowly.
            double ring = Math.Max(_q[b], q) / (Math.PI * Math.Min(_hz[b], hz));
            double alpha = 2 * ring > Tau ? 1 - Math.Exp(-Block / (2 * ring * _fs)) : _alpha;
            if (Math.Abs(db - _db[b]) > 1e-4) { _db[b] += (db - _db[b]) * alpha; if (Math.Abs(db - _db[b]) < 1e-3) _db[b] = db; changed = true; }
            if (Math.Abs(hz - _hz[b]) > 1e-4) { _hz[b] *= Math.Exp(Math.Log(hz / _hz[b]) * alpha); if (Math.Abs(hz - _hz[b]) < 1e-3) _hz[b] = hz; changed = true; }
            if (Math.Abs(q - _q[b]) > 1e-5) { _q[b] *= Math.Exp(Math.Log(q / _q[b]) * alpha); if (Math.Abs(q - _q[b]) < 1e-4) _q[b] = q; changed = true; }
            if (changed || flat) Coefs(b);
            if (Math.Abs(_db[b]) > 1e-4) active = true;
        }
        if (active && !_active) Array.Clear(_s); // nothing ran while flat: start the states clean
        _active = active;
    }

    public void Process(ref float l, ref float r)
    {
        if (!_active) return;
        double xl = l, xr = r;
        for (int b = 0; b < MaxBands; b++)
        {
            double m1 = _m1[b];
            if (m1 == 0) continue;
            double a1 = _a1[b], a2 = _a2[b], a3 = _a3[b];
            int o = b * 4;
            double ic1 = _s[o], ic2 = _s[o + 1];
            double v3 = xl - ic2;
            double v1 = a1 * ic1 + a2 * v3;
            double v2 = ic2 + a2 * ic1 + a3 * v3;
            _s[o] = 2 * v1 - ic1; _s[o + 1] = 2 * v2 - ic2;
            xl += m1 * v1;
            ic1 = _s[o + 2]; ic2 = _s[o + 3];
            v3 = xr - ic2;
            v1 = a1 * ic1 + a2 * v3;
            v2 = ic2 + a2 * ic1 + a3 * v3;
            _s[o + 2] = 2 * v1 - ic1; _s[o + 3] = 2 * v2 - ic2;
            xr += m1 * v1;
        }
        l = (float)xl; r = (float)xr;
    }

    /// <summary>
    /// Exact magnitude (dB) of one band at <paramref name="f"/>, as the engine runs it at <paramref name="fs"/>:
    /// the analog bell (s² + s·A/Q + 1) / (s² + s/(A·Q) + 1) through the prewarped bilinear transform.
    /// </summary>
    public static double BandDb(double f, double f0, double db, double q, double fs = 48000)
    {
        if (Math.Abs(db) < 1e-9 || f0 <= 0) return 0;
        f0 = Math.Min(f0, fs * 0.45);
        double w = Math.Tan(Math.PI * Math.Min(f, fs * 0.4999) / fs) / Math.Tan(Math.PI * f0 / fs);
        double a = Math.Pow(10, db / 40);
        double re = 1 - w * w;
        double numIm = w * a / q, denIm = w / (a * q);
        return 10 * Math.Log10((re * re + numIm * numIm) / (re * re + denIm * denIm));
    }
}
