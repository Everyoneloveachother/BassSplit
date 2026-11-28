namespace BassSplit.Audio;

/// <summary>
/// Variable-ratio windowed-sinc resampler for interleaved stereo, pulling input from a <see cref="StereoRing"/>.
/// The ratio (input frames consumed per output frame) may change every block; this is how
/// clock drift between the two devices is absorbed. 32 taps, 512 phases, linear phase interpolation.
/// </summary>
public sealed class SincResampler
{
    public const int Taps = 32;
    private const int Half = Taps / 2;
    private const int Phases = 512;
    private const int MaxBlockInput = 8192;

    private readonly float[] _table;   // (Phases + 1) * Taps
    private readonly float[] _hist;    // stereo frames: Taps of context + block input
    private int _histFrames;           // valid frames in _hist
    private double _frac;              // fractional read position inside _hist

    public SincResampler(double nominalRatio)
    {
        _table = new float[(Phases + 1) * Taps];
        _hist = new float[(Taps + MaxBlockInput + 8) * 2];
        // Cutoff relative to Nyquist; lowered when downsampling to avoid aliasing.
        double cutoff = 0.91 * Math.Min(1.0, 1.0 / nominalRatio);
        const double beta = 8.0;
        double i0b = BesselI0(beta);
        for (int p = 0; p <= Phases; p++)
        {
            double frac = (double)p / Phases;
            double sum = 0;
            var row = new double[Taps];
            for (int t = 0; t < Taps; t++)
            {
                double x = t - (Half - 1) - frac;   // distance from the interpolation point, in input samples
                double s = x == 0 ? cutoff : Math.Sin(Math.PI * cutoff * x) / (Math.PI * x);
                double w = x / (Half + 0.5);
                double win = Math.Abs(w) >= 1 ? 0 : BesselI0(beta * Math.Sqrt(1 - w * w)) / i0b;
                row[t] = s * win;
                sum += row[t];
            }
            for (int t = 0; t < Taps; t++) _table[p * Taps + t] = (float)(row[t] / sum);
        }
        Reset();
    }

    /// <summary>Latency added by the kernel, in input frames.</summary>
    public static int DelayFrames => Half;

    public void Reset()
    {
        Array.Clear(_hist);
        _histFrames = Taps; // primed with zeros
        _frac = 0;
    }

    /// <summary>Input frames that must be pulled from the ring to produce <paramref name="outFrames"/>.</summary>
    public int InputNeeded(int outFrames, double ratio)
    {
        double lastPos = _frac + (outFrames - 1) * ratio;
        int needHist = (int)lastPos + Taps;
        return Math.Max(0, needHist - _histFrames);
    }

    /// <summary>How many output frames can be produced with <paramref name="available"/> frames in the ring.</summary>
    public int OutputPossible(int available, double ratio)
    {
        // Output n reads hist[(int)pos_n .. (int)pos_n + Taps - 1], pos_n = frac + n*ratio.
        // Valid while pos_n < maxIp + 1.
        int maxIp = _histFrames + available - Taps;
        double lim = (maxIp + 1 - _frac) / ratio;
        if (lim <= 0) return 0;
        return Math.Min((int)Math.Ceiling(lim - 1e-9), (int)(MaxBlockInput / ratio) - 2);
    }

    public void Process(StereoRing ring, Span<float> outStereo, int outFrames, double ratio)
    {
        int need = InputNeeded(outFrames, ratio);
        if (need > 0)
        {
            ring.Read(_hist.AsSpan(_histFrames * 2), need);
            _histFrames += need;
        }

        double pos = _frac;
        var table = _table;
        var hist = _hist;
        for (int n = 0; n < outFrames; n++)
        {
            int ip = (int)pos;
            double pf = (pos - ip) * Phases;
            int ph = (int)pf;
            float mix = (float)(pf - ph);
            int k0 = ph * Taps, k1 = k0 + Taps;
            float l = 0, r = 0;
            int h = ip * 2;
            for (int t = 0; t < Taps; t++)
            {
                float c = table[k0 + t] + (table[k1 + t] - table[k0 + t]) * mix;
                l += c * hist[h];
                r += c * hist[h + 1];
                h += 2;
            }
            outStereo[n * 2] = l;
            outStereo[n * 2 + 1] = r;
            pos += ratio;
        }

        int consumed = (int)pos;
        _frac = pos - consumed;
        if (consumed > 0)
        {
            int keep = _histFrames - consumed;
            Array.Copy(hist, consumed * 2, hist, 0, keep * 2);
            _histFrames = keep;
        }
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, y = x * x / 4;
        for (int k = 1; k < 60; k++) { term *= y / (k * k); sum += term; if (term < 1e-14 * sum) break; }
        return sum;
    }
}
