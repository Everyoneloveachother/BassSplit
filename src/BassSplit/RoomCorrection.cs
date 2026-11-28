using System.Diagnostics;
using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit;

/// <summary>
/// Room correction: pushes the EQ bands to the engine and runs a room measurement.
/// A measurement plays <see cref="RoomSweep"/> on the speakers only (the engine generates it inside the speaker
/// DSP; nothing is played into the headphones), records the microphone here in the UI process, and fits cut-only
/// bands to the peaks the room adds. Runs on the UI thread with awaits; the maths runs on the thread pool.
/// </summary>
internal sealed class RoomCorrection
{
    private readonly TrayApp _app;
    private bool _eqForcedOff;

    public RoomCorrection(TrayApp app) => _app = app;

    public bool Measuring { get; private set; }
    /// <summary>0..1 while measuring.</summary>
    public double Progress { get; private set; }
    /// <summary>Outcome of the last measurement, for the page and the control pipe.</summary>
    public string Message { get; private set; } = "";
    public bool MessageIsProblem { get; private set; }
    /// <summary>Highest peak left above 0 dB in the fit range: measured (verify) or predicted (after a fit).</summary>
    public double? ResidualPeakDb { get; private set; }
    public double? ResidualBeforeDb { get; private set; }
    public event Action? Changed;

    /// <summary>Copies the bands to the engine parameters (the caller pushes them to the engine).</summary>
    public void PushEq()
    {
        var s = _app.Settings;
        var p = _app.Engine.Params;
        p.EqEnabled = s.RoomEqEnabled && !_eqForcedOff;
        for (int b = 0; b < PeakingEq.MaxBands; b++)
        {
            var band = b < s.RoomEq.Count ? s.RoomEq[b] : null;
            p.EqHz[b] = band?.Hz ?? 0;
            p.EqDb[b] = band?.Db ?? 0;
            p.EqQ[b] = band?.Q ?? 1;
        }
    }

    /// <summary>Fit range for the current mode and crossover.</summary>
    public (double Lo, double Hi) FitRange() => RoomAnalysis.FitRange(_app.Settings.Mode == SplitMode.Full ? SplitMode.Full : SplitMode.Bass, _app.Settings.CrossoverHz);

    /// <summary>Re-fit the bands to the stored measurement (e.g. after moving the crossover).</summary>
    public bool Suggest()
    {
        var c = _app.Settings.RoomMeasurement;
        if (c == null) return false;
        var (lo, hi) = FitRange();
        var bands = RoomAnalysis.Suggest(c, lo, hi);
        _app.Settings.RoomEq.Clear();
        _app.Settings.RoomEq.AddRange(bands);
        _app.Settings.RoomEqEnabled = true;
        (ResidualBeforeDb, ResidualPeakDb) = (RoomAnalysis.PeakAbove(c, lo, hi, null), RoomAnalysis.PeakAbove(c, lo, hi, bands));
        _app.Changed();
        return true;
    }

    /// <summary>
    /// Measure the room. <paramref name="verify"/> = keep the current EQ on while measuring and leave the bands
    /// alone (shows how well the correction works); otherwise the EQ is off while measuring and the bands are
    /// replaced with a fresh fit.
    /// </summary>
    public async Task MeasureAsync(bool verify)
    {
        if (Measuring) return;
        var s = _app.Settings;
        string? problem = s.Mode == SplitMode.Off ? "Turn the speakers on (Bass only or Full range) first."
            : s.Mute ? "Unmute the speakers first."
            : _app.Status.State != EngineState.Running || _app.Status.Stats == null ? "The speakers aren't running right now."
            : null;
        if (problem != null) { Finish(problem, true); return; }

        var mode = s.Mode;
        double fc = s.CrossoverHz;
        bool eqDuringSweep = verify && s.RoomEqEnabled && s.RoomEq.Count > 0;
        var bandsDuringSweep = s.RoomEq.Select(b => b.Clone()).ToList();
        float[] samples;
        int rate;
        string micName;
        Measuring = true;
        Progress = 0;
        Message = "";
        Changed?.Invoke();
        try
        {
            MicRecorder rec;
            try
            {
                using var en = new MMDeviceEnumerator();
                using var dev = s.Mic != null ? DeviceCatalog.Resolve(en, s.Mic, DataFlow.Capture)
                    : en.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console) ? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console) : null;
                if (dev == null) { Finish(s.Mic != null ? "That microphone isn't connected." : "No microphone found.", true); return; }
                rec = new MicRecorder(dev);
            }
            catch (UnauthorizedAccessException) { Finish("Windows blocks the microphone. Allow desktop apps to use it (Windows Settings > Privacy > Microphone).", true); return; }
            catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80070005) { Finish("Windows blocks the microphone. Allow desktop apps to use it (Windows Settings > Privacy > Microphone).", true); return; }
            catch (Exception ex) { Finish("Couldn't open the microphone: " + ex.Message, true); return; }

            using (rec)
            {
                micName = rec.Name;
                rate = rec.Rate;
                // A USB mic can take a moment to deliver its first sound; the sweep must not start before that.
                var wait = Stopwatch.StartNew();
                while (rec.Count < rate / 4)
                {
                    if (wait.Elapsed.TotalSeconds > 3) { Finish("The microphone isn't sending any sound.", true); return; }
                    await Task.Delay(50);
                }
                if (!eqDuringSweep) { _eqForcedOff = true; PushEq(); _app.Engine.Push(); }
                await Task.Delay(600); // EQ glides out; the mic records some room noise first
                int seq = _app.Engine.StartSweep();
                var sw = Stopwatch.StartNew();
                bool started = false;
                double total = RoomSweep.TotalSeconds;
                while (_app.Engine.TestDoneSeq != seq)
                {
                    if (_app.Engine.TestRunning) started = true;
                    if (!started && sw.Elapsed.TotalSeconds > 2) { Finish("The speakers didn't play the measurement.", true); return; }
                    if (sw.Elapsed.TotalSeconds > total + 4) { Finish("The measurement was interrupted (the speakers restarted).", true); return; }
                    if (_app.Settings.Mode != mode || Math.Abs(_app.Settings.CrossoverHz - fc) > 0.01 || _app.Settings.Mute)
                    { Finish("Settings changed during the measurement. Try again.", true); return; }
                    Progress = Math.Min(0.97, sw.Elapsed.TotalSeconds / total);
                    Changed?.Invoke();
                    await Task.Delay(50);
                }
                await Task.Delay(200);
                samples = rec.Stop();
            }
        }
        finally
        {
            _eqForcedOff = false;
            Measuring = false;
            PushEq();
            _app.Engine.Push();
            Changed?.Invoke();
        }

        Progress = 1;
        Changed?.Invoke();
        // Keep the last recording for diagnosis (Lab: roomfile <path>).
        try
        {
            using var w = new NAudio.Wave.WaveFileWriter(Path.Combine(AppSettings.Folder, "room-last.wav"), NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(rate, 1));
            w.WriteSamples(samples, 0, samples.Length);
        }
        catch { }
        RoomRaw raw;
        try { raw = await Task.Run(() => RoomAnalysis.Analyze(samples, rate)); }
        catch (Exception ex) { Finish("Couldn't read the measurement: " + ex.Message, true); return; }

        double Played(double f) =>
            (mode == SplitMode.Bass ? RoomAnalysis.Lr4Db(f, fc) : 0) + (eqDuringSweep ? RoomAnalysis.EqDb(f, bandsDuringSweep) : 0);
        var curve = RoomAnalysis.ToCurve(raw, Played, mode, fc, micName);
        if (curve.SnrDb < 12)
        {
            Finish($"Too quiet to measure (only {curve.SnrDb:F0} dB above the room noise). Raise the speaker volume or move the mic closer, then try again.", true);
            return;
        }
        var (lo, hi) = RoomAnalysis.FitRange(mode, fc);
        s.RoomMeasurement = curve;
        string clip = raw.MicPeak > 0.98f ? " The mic was overloaded: lower its input level or the speaker volume and measure again." : "";
        if (verify)
        {
            ResidualBeforeDb = RoomAnalysis.PeakAbove(curve, lo, hi, null);
            ResidualPeakDb = RoomAnalysis.PeakAbove(curve, lo, hi, s.RoomEq);
            Finish($"Checked. With your correction the highest peak is {ResidualPeakDb:+0.0;-0.0} dB (without: {ResidualBeforeDb:+0.0;-0.0} dB).{clip}", clip.Length > 0);
            _app.Changed();
            return;
        }
        var bands = RoomAnalysis.Suggest(curve, lo, hi);
        s.RoomEq.Clear();
        s.RoomEq.AddRange(bands);
        s.RoomEqEnabled = true;
        ResidualBeforeDb = RoomAnalysis.PeakAbove(curve, lo, hi, null);
        ResidualPeakDb = RoomAnalysis.PeakAbove(curve, lo, hi, bands);
        _app.Changed();
        string what = bands.Count == 0
            ? $"Your room adds no peak worth cutting (highest {ResidualBeforeDb:+0.0;-0.0} dB). Nothing to correct."
            : $"Found {bands.Count} peak{(bands.Count == 1 ? "" : "s")} (up to {ResidualBeforeDb:+0.0} dB) and cut {(bands.Count == 1 ? "it" : "them")}.";
        Finish(what + clip, clip.Length > 0);
    }

    private void Finish(string message, bool problem)
    {
        Message = message;
        MessageIsProblem = problem;
        Progress = 0;
        Changed?.Invoke();
    }
}
