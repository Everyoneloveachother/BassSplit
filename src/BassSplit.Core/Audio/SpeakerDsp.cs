namespace BassSplit.Audio;

/// <summary>
/// Speaker-path processing at the output sample rate:
/// [measurement sweep] -> mono sum (bass mode) -> LR4 low-pass crossfade (bass vs full) -> room EQ (cuts)
/// -> gain/mute/mode fade -> peak limiter.
/// Every parameter is smoothed per sample so changes never click.
/// While a room measurement runs (<see cref="EngineParams.TestSeq"/> changed) the input is crossfaded to
/// <see cref="RoomSweep"/>: the speakers play only the sweep, through the same filters and volume as music.
/// The headphones never hear it (nothing is played into the source device).
/// </summary>
public sealed class SpeakerDsp
{
    private const double ParamTau = 0.015;   // s, gain / mode / mono smoothing
    private const double CutoffTau = 0.040;  // s, crossover sweep smoothing
    private const int CutoffBlock = 16;      // samples between coefficient updates
    private const float LimitThreshold = 0.891f; // -1 dBFS
    private const double LimitRelease = 0.150;   // s

    private readonly double _fs;
    private readonly Lr4LowPass _lp;
    private readonly PeakingEq _eq;
    private readonly float _aParam, _aCut, _relCoef;
    private float _filt, _mono, _gain, _lim = 1f;
    private double _cut;
    private int _cutCounter;
    // Room measurement sweep
    private int _testSeq;
    private long _testPos = -1, _testLen;
    private float _testMix;

    public SpeakerDsp(double sampleRate, EngineParams p)
    {
        _fs = sampleRate;
        _cut = Math.Clamp(p.CrossoverHz, 20, 500);
        _lp = new Lr4LowPass(2, sampleRate, _cut);
        _eq = new PeakingEq(sampleRate, p);
        _testSeq = p.TestSeq; // a pipeline (re)built after a request must not replay it
        _aParam = (float)(1 - Math.Exp(-1 / (ParamTau * sampleRate)));
        _aCut = (float)(1 - Math.Exp(-CutoffBlock / (CutoffTau * sampleRate)));
        _relCoef = (float)(1 - Math.Exp(-1 / (LimitRelease * sampleRate)));
        // Start at the right mode/mono so the first block is not a crossfade; gain starts at 0 (fade in).
        _filt = p.SplitMode == SplitMode.Bass ? 1 : 0;
        _mono = p.SplitMode == SplitMode.Bass && p.MonoSum ? 1 : 0;
        _gain = 0;
    }

    public float CurrentGain => _gain;

    /// <summary>The last measurement sweep that played to the end (its <see cref="EngineParams.TestSeq"/>).</summary>
    public int TestDoneSeq { get; private set; }

    /// <summary>A sweep was requested, is playing, or is still crossfading back to the music.</summary>
    public bool TestRunning(EngineParams p) => p.TestSeq != _testSeq || _testPos >= 0 || _testMix > 0;

    /// <summary>Optional level meter for the UI (post-limiter peaks, limiter gain).</summary>
    public OutputMeter? Meter { get; set; }

    public static float DbToLin(double db) => (float)Math.Pow(10, db / 20);

    public void Process(Span<float> s, int frames, EngineParams p)
    {
        var mode = p.SplitMode;
        float filtT = mode == SplitMode.Bass ? 1 : 0;
        float monoT = mode == SplitMode.Bass && p.MonoSum ? 1 : 0;
        float gainT = (mode == SplitMode.Off || p.Mute) ? 0 : DbToLin(p.GainDb);
        double cutT = Math.Clamp(p.CrossoverHz, 20, 500);

        float a = _aParam;
        float peakL = 0, peakR = 0, limMin = 1f;
        int seq = p.TestSeq;
        if (seq != _testSeq)
        {
            _testSeq = seq;
            _testPos = 0;
            _testLen = (long)(RoomSweep.TotalSeconds * _fs);
        }
        for (int i = 0; i < frames; i++)
        {
            if (++_cutCounter >= CutoffBlock)
            {
                _cutCounter = 0;
                if (Math.Abs(_cut - cutT) > 1e-3)
                {
                    _cut += (cutT - _cut) * _aCut;
                    _lp.SetCutoff(_cut);
                }
            }
            _filt += (filtT - _filt) * a;
            _mono += (monoT - _mono) * a;
            _gain += (gainT - _gain) * a;

            float l = s[i * 2], r = s[i * 2 + 1];
            if (_testPos >= 0 || _testMix > 0)
            {
                float tv = 0, mixT = 0;
                if (_testPos >= 0)
                {
                    tv = (float)RoomSweep.At(_testPos / _fs);
                    mixT = 1;
                    if (++_testPos >= _testLen) { _testPos = -1; TestDoneSeq = _testSeq; }
                }
                _testMix += (mixT - _testMix) * a;
                if (mixT == 0 && _testMix < 1e-5f) _testMix = 0;
                l += (tv - l) * _testMix;
                r += (tv - r) * _testMix;
            }
            float m = (l + r) * 0.5f;
            l += (m - l) * _mono;
            r += (m - r) * _mono;

            // LR4 always runs so switching modes never starts it from a cold state.
            float fl = _lp.Process(0, l), fr = _lp.Process(1, r);
            l += (fl - l) * _filt;
            r += (fr - r) * _filt;

            _eq.Tick(p);
            _eq.Process(ref l, ref r);

            l *= _gain;
            r *= _gain;

            // Peak limiter without look-ahead (look-ahead would add latency).
            float pk = Math.Max(Math.Abs(l), Math.Abs(r));
            if (pk * _lim > LimitThreshold) _lim = LimitThreshold / pk;
            else _lim += (1f - _lim) * _relCoef;
            l *= _lim; r *= _lim;
            s[i * 2] = l;
            s[i * 2 + 1] = r;
            peakL = Math.Max(peakL, Math.Abs(l));
            peakR = Math.Max(peakR, Math.Abs(r));
            limMin = Math.Min(limMin, _lim);
        }
        Meter?.Add(peakL, peakR, limMin);
    }
}
