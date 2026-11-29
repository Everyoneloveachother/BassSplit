---
paths:
  - "src/BassSplit.Core/Audio/{PeakingEq,RoomAnalysis,SpeakerDsp}.cs"
  - "src/BassSplit/RoomCorrection.cs"
  - "src/BassSplit/UI/{MainWindow.Room,RoomGraph}.cs"
  - "tools/BassSplit.Lab/RoomTests.cs"
  - "tools/{distort,save-sweep}.ps1"
  - "data/measurements/room/**"
---

# Room correction (speakers only)

- Purpose: the room boosts a few bass notes (modes), which makes the speakers boom and blur against the headphones.
  Settings > "Room correction" measures the bass at the seat with a mic and cuts those peaks on the speaker path.
  Nothing is ever boosted, nothing touches the K7, and it adds **no latency** (IIR, no look-ahead, no buffering).
- **EQ** (`PeakingEq`, inside `SpeakerDsp` after the LR4): up to 4 bell filters, cut only (-15..0 dB, Q 0.5-15, 15-500
  Hz), Cytomic TPT state-variable form like the LR4, so parameters can move while music plays. Every change glides (40
  ms, and at least 2 x the band's ring time Q/(pi f) for narrow bands: releasing a -15 dB Q 15 notch under a tone faster
  than that swelled it +3 dB). Off = all bands glide to 0 dB (an exact pass-through); a removed band fades out where
  it is. Applies in Bass and Full mode. Settings: `RoomEqEnabled`, `RoomEq` (bands), `RoomMeasurement` (last curve),
  `Mic` (null = Windows default). `PeakingEq.BandDb` is the exact response the engine runs (checked by `selftest` to
  0.05 dB); the fit and the graph use it.
- **Measurement signal**: the engine itself plays `RoomSweep` (log sweep 10 Hz-1 kHz, 8 s, -12 dBFS before the speaker
  volume, 0.3 s silence before, 1 s after) on the **speakers only**: `SpeakerDsp` crossfades its input from the music to
  the sweep (no click) and runs it through the same LR4/EQ/volume/limiter. Started by bumping `EngineParams.TestSeq`
  (UI: `EngineHost.StartSweep`; done when `TestDoneSeq` reaches it). A rebuilt pipeline does not replay it. `RenderCore`
  keeps it uninterrupted through idle/dry-out/resync (no fades, no clears while `TestRunning`). The headphones hear
  nothing of it. The engine allocates nothing for it.
- **Recording and analysis** (UI process, `RoomCorrection.MeasureAsync`): opens the mic (shared, channel 0), waits until
  the mic actually delivers sound (a USB mic can start late; the first run once failed with "sweep not found"), forces
  the EQ off (unless "Check"), starts the sweep, records to the end, restores the EQ. Then `RoomAnalysis.Analyze`:
  decimate to ~6 kHz, deconvolve with the known sweep (regularised spectral division), window the impulse response
  **0.1 s before** the loudest point to 0.5 s after (a window starting only 10 ms early cut the slow build-up of the
  bass differently each run: identical runs differed by up to 8 dB), 1/12-octave smoothing on a 1/48-octave grid
  15-400 Hz. The same window placed before the response (between it and the sweep's harmonic distortion) gives the noise
  floor; points under 10 dB SNR are not drawn or fitted; a run under 12 dB median SNR is rejected. The last recording
  is `room-last.wav` in the app's settings folder and is **overwritten by the next run**: `tools\save-sweep.ps1`.
- **Stored curve** = speakers + room only: the crossover (in Bass mode) and the EQ that played are taken out, so the
  curve stays valid when the crossover or bands change later. 0 dB = median level 30 Hz-0.9 x crossover.
- **Fit** (`RoomAnalysis.Suggest`): cuts aim for the response's own **trend** (`Baseline`: running median over one
  octave), not a fixed level, so only narrow peaks (modes) are cut and the broad shape is left to the volume and
  crossover sliders. Aiming for a fixed level made the first real run cut 80-130 Hz by 10-12 dB in three bands.
  **Bends**: where the medians of the half octave below and above a point differ by more than 3 dB, the trend moves
  toward the higher one (fully at 6 dB). A plain centred median sinks into a roll-off, so the start of the flat part
  looked like a peak (a -4.4 dB cut at 39 Hz on a bend that was the same at the speaker). Always taking the higher side
  is wrong too: a mode next to a dip then measures too small (selftest's simulated room lost its 68 Hz cut). Greedy peak
  picking (> 3 dB above the trend), then coordinate descent; over-cutting costs half as much as a peak left standing;
  never cuts into a dip. Fit range: 20 Hz to 1.5 x crossover (Bass) or 250 Hz (Full).
- The graph's dashed target = the trend through the crossover, but never above the measured curve. UI: band dots
  draggable (sideways = frequency, down = deeper), on/off, band chips + frequency/cut/width sliders, "+ Add" (lands on
  the highest remaining peak), mic picker, Measure (replaces the bands) and Check (EQ on, keeps bands).

## Limits of what has been measured here

- **Do not cut broadly from this mic's curve.** The AM8 is rated 50 Hz-16 kHz (no tolerance, no calibration file).
  Every run shows a ~20 dB rise from 63 to 80 Hz over a flat 37-63 Hz, at every mic spot. Speakers, mic or room: not
  established. The owner feels the deep bass and declined a tone test.
- A probably false cut at **40.5 Hz** (-2.9 dB, Q 12; seat run 14:46) sits on that roll-off bend, like the 39 Hz one fixed
  before it. The bend rule does not fully cover it (a deeper dip at 49 Hz pulls the trend down). It did not reproduce in
  the next two sweeps; the owner had it removed: no cuts are set. Highest peak above the trend over four seat runs: +2.7 / +2.3 / +2.8 / +3.6 dB, then +2.3.
- Compare **all** points (`roomfile --csv`), never the printed listing (every 4th point): a thinned listing has
  already produced wrong agreement figures. All points, 28-140 Hz, mean level removed: seat morning pair 0.9 dB,
  afternoon pair 2.0, morning vs afternoon up to 2.9, the two loud sweeps 0.2; two identical runs at the earlier spot
  0.86 (at 50 Hz, in a dip; elsewhere within 0.45). An older note said 0.1 dB for that last pair: wrong.
- Data and conditions of every sweep: `data/README.md` (local).
