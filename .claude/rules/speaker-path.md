---
paths:
  - "src/BassSplit.Core/Audio/{AudioEngine,Pipeline,LoopbackCapture,SpeakerRenderer,RenderStream,RenderCore}.cs"
  - "src/BassSplit.Core/Audio/{DriftController,SincResampler,SpeakerDsp,Lr4LowPass,StereoRing,SampleFormat,DeviceCatalog}.cs"
  - "tools/BassSplit.Lab/{Measure,SelfTest}.cs"
---

# Speaker path: the parts that are easy to break

- **Latency budget** (exclusive output): ring target = capture packet (10 ms, the K7 engine period) + output period
  (3 ms) + fade reserve (2 ms) + jitter margin (3 ms) + alignment delay. The audible delay is the target minus one
  packet (a packet arrives all at once) plus the output buffer. Settled speaker path: 14.3 ms.
- **Level estimate** = ring frames + time since the last capture packet (removes the 10 ms sawtooth, so the
  controller is phase-independent and latency stays stable).
- **Drift**: PI controller, Kp 200 ppm/ms, Ki 10 ppm/(ms·s) (critically damped, ~5 s). The integrator is the clock
  offset (persisted as `LearnedDriftPpm`); it only learns in steady state (>4 s after a start, |error| < 5 ms) with
  anti-windup. Total correction up to ±0.5 % for transients.
- **Startup cushion**: each (re)start primes 15 ms extra, which slides away at 0.5 % speed (~3 s). Reason: the K7
  engine delivers its first packets 15-22 ms apart after a start. Without it, every play/resume caused an underrun
  that permanently grew latency (first session: 14 underruns, target crept to 46 ms).
- **Underrun vs idle**: a dry-out is classified when packets return. Within 100 ms = underrun (margin +2 ms, unless
  within 2 s of a start); later = the source went silent (loopback sends nothing), which is normal. Extra margin
  relaxes 1 ms per 2 quiet minutes.
- **Alignment delay** (`AlignDelayMs`): held as extra ring level and changed by sliding (feed-forward into the
  resample ratio) at <= 5 ms/s, so it never clicks. The slider moves in 0.5 ms steps. In Bass mode the LR4 group
  delay at DC (2*sqrt2/(2*pi*fc)) is subtracted automatically, so at a low crossover the delay is 0 and the bass
  still arrives late. At the owner's 86 Hz that is 5.2 ms against the 3.5 ms their seat needs: bass ~2-3 ms behind
  the headphones, and the delay setting only changes Full mode. Computed at DC for this seat: 60 Hz +4.2 ms,
  70 +3.1, 80 +2.3, 86 +1.9, 100 +1.2, 120 +0.4, 134 ~0.
- **Exclusive output** needs "Allow applications to take exclusive control" ticked on the Realtek, and no other app
  holding the Realtek (Spotify with its output set to the Realtek blocked it once). The stream retries "device in
  use" for ~1.2 s, then falls back to shared (~26 ms later); the status window says so.
- Every device/format change, or unplug, faults the pipeline. The supervisor rebuilds it (500 ms after a fault, every
  2 s while a device is missing, at once on a device notification). Default-device changes are ignored while running
  (we follow the chosen source).
- Audio threads never allocate except `PipelineStats.Log` (rare events only). Periodic code anywhere in the engine
  process must not allocate either: `.claude/rules/engine-process.md`.

## Device facts

- K7: 48 kHz float 2 ch, 10 ms engine period. Loopback events every 10.00 ms (max 10.11) in steady state. No hardware
  volume or mute: Windows' volume is software and comes before the loopback (see the relay rule).
- Realtek: shared periods fixed at 480 frames (no IAudioClient3 low latency); exclusive min period 3 ms, Int32.
- Monitor audio (XG27AQDMG): 48 kHz float 2 ch, 10 ms; silent (nothing connected).
