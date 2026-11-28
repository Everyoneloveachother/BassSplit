namespace BassSplit.Audio;

/// <summary>
/// 4th-order Linkwitz-Riley low-pass = two cascaded 2nd-order Butterworth low-passes,
/// implemented as Cytomic/Simper TPT state-variable filters so the cutoff can move
/// while running without zipper noise or instability.
/// </summary>
public sealed class Lr4LowPass
{
    private const double K = 1.4142135623730951; // 1/Q, Q = 1/sqrt(2)
    private readonly double[] _s; // per channel: stage1 ic1, ic2, stage2 ic1, ic2
    private readonly double _fs;
    private double _a1, _a2, _a3;

    public Lr4LowPass(int channels, double sampleRate, double cutoff)
    {
        _s = new double[channels * 4];
        _fs = sampleRate;
        SetCutoff(cutoff);
    }

    public double Cutoff { get; private set; }

    public void SetCutoff(double hz)
    {
        Cutoff = hz;
        double g = Math.Tan(Math.PI * Math.Min(hz, _fs * 0.45) / _fs);
        _a1 = 1.0 / (1.0 + g * (g + K));
        _a2 = g * _a1;
        _a3 = g * _a2;
    }

    public void Reset() => Array.Clear(_s);

    public float Process(int ch, float x)
    {
        int o = ch * 4;
        // stage 1
        double ic1 = _s[o], ic2 = _s[o + 1];
        double v3 = x - ic2;
        double v1 = _a1 * ic1 + _a2 * v3;
        double v2 = ic2 + _a2 * ic1 + _a3 * v3;
        _s[o] = 2 * v1 - ic1;
        _s[o + 1] = 2 * v2 - ic2;
        // stage 2
        ic1 = _s[o + 2]; ic2 = _s[o + 3];
        v3 = v2 - ic2;
        v1 = _a1 * ic1 + _a2 * v3;
        double y = ic2 + _a2 * ic1 + _a3 * v3;
        _s[o + 2] = 2 * v1 - ic1;
        _s[o + 3] = 2 * y - ic2;
        return (float)y;
    }

    /// <summary>Group delay at DC in seconds (2*sqrt2/w0): the extra delay bass content gets from the filter.</summary>
    public static double GroupDelayAtDc(double cutoffHz) => 2.0 * K / (2 * Math.PI * cutoffHz);
}
