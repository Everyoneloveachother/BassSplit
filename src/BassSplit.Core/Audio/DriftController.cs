namespace BassSplit.Audio;

/// <summary>
/// Buffer-level control loop. Input: a smoothed estimate of how many captured frames are
/// waiting (in seconds). Output: a small ppm correction applied to the resampling ratio so
/// the speaker path consumes input exactly as fast as the source device's clock produces it.
///
/// PI controller; the integrator converges on the true clock offset between the devices
/// (typically tens of ppm), the proportional part pulls the level back to target.
/// </summary>
public sealed class DriftController
{
    // Loop: level' = drift - correction  ->  s^2 + Kp s + Ki: Kp = 0.2/s, Ki = 0.01/s^2
    // gives a 5 s time constant with critical damping (zeta = 1).
    // Verified with the Lab "selftest" simulation (clock offsets up to 500 ppm, jittered packets).
    private const double Kp = 200e-6 / 0.001;  // 200 ppm per ms of level error
    private const double Ki = 10e-6 / 0.001;   // 10 ppm per ms·s accumulated
    private const double MaxPpm = 1000;        // integrator (clock offset) limit, +-0.1 %
    private const double MaxTotalPpm = 5000;   // total correction limit, +-0.5 % (8.6 cents)
    private const double LearnBandSec = 0.005; // integrate only while |error| < 5 ms (covers offsets to 1000 ppm)
    private const double SmoothTau = 0.4;      // s, level estimate smoothing

    private double _integralPpm;
    private double _smoothed = double.NaN;

    public DriftController(double initialPpm = 0) => _integralPpm = Math.Clamp(initialPpm, -MaxPpm, MaxPpm);

    /// <summary>Current correction in ppm (positive = consume input faster).</summary>
    public double CorrectionPpm { get; private set; }

    /// <summary>The integrator alone: the learned clock offset between the devices.</summary>
    public double LearnedPpm => _integralPpm;

    /// <summary>Smoothed level, reported as target + smoothed error.</summary>
    public double SmoothedLevelSec => _target + _smoothed;

    public void ResetLevel() => _smoothed = double.NaN;

    private double _target;

    /// <param name="levelSec">Instantaneous level estimate in seconds.</param>
    /// <param name="targetSec">Desired level (may slide; planned slides move level and target together).</param>
    /// <param name="dt">Seconds since last update.</param>
    public double Update(double levelSec, double targetSec, double dt, bool allowLearning = true)
    {
        // Smooth the error, not the level: during a planned slide (alignment delay, startup cushion)
        // level and target ramp together, so the error stays flat and the smoother adds no lag.
        _target = targetSec;
        double raw = levelSec - targetSec;
        if (double.IsNaN(_smoothed)) _smoothed = raw;
        else _smoothed += (raw - _smoothed) * (1 - Math.Exp(-dt / SmoothTau));

        double err = _smoothed;
        double p = Kp * err * 1e6;                 // ppm
        double iNew = Math.Clamp(_integralPpm + Ki * err * dt * 1e6, -MaxPpm, MaxPpm);
        double outNew = p + iNew;
        // Anti-windup: while the output is pinned at its limit, only integrate in the direction that
        // brings it back, so a large transient (e.g. a burst of late packets) can't corrupt the
        // learned clock offset.
        bool saturated = Math.Abs(outNew) > MaxTotalPpm;
        // The clock offset only changes slowly; learn it only in steady state (not right after a start,
        // not while clearing a large one-off error) so transients can't bias it.
        bool learn = allowLearning && Math.Abs(err) < LearnBandSec;
        if (learn && (!saturated || Math.Abs(iNew) < Math.Abs(_integralPpm))) _integralPpm = iNew;
        // The integrator (true clock offset) is limited to +-1000 ppm; transient corrections may use up
        // to +-0.5 % (8.6 cents, inaudible on bass) so large errors clear in seconds, not minutes.
        CorrectionPpm = Math.Clamp(p + _integralPpm, -MaxTotalPpm, MaxTotalPpm);
        return CorrectionPpm;
    }
}
