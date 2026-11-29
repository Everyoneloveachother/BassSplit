---
paths:
  - "src/BassSplit.Core/Audio/{AppRelay,ProcessLoopbackCapture,DirectPlayDetector,SessionScanner,ProcessSnapshot}.cs"
  - "src/BassSplit.Core/Audio/{AudioEngine,LoopbackCapture}.cs"
  - "tools/BassSplit.Lab/{RelayTest,RelayLocal,PlCycle,DumpAnalyze}.cs"
---

# Discord relay ("Keep Discord off the speakers")

- Setup: Discord's Output Device = a device nobody hears (the owner's monitor HDMI audio, XG27AQDMG). The relay
  (`AppRelay`) captures that device's loopback, plays it into the K7 via a shared `RenderStream` (RenderCore in Full
  mode handles the clock drift between the two devices), and keeps every written sample with its stream position.
  The speaker pipeline's `LoopbackCapture` calls `Tap.Subtract` on every packet: the K7 loopback is an exact float
  sum of all streams (residual -174 dBFS measured), so subtracting our own samples leaves no Discord at all. The
  speaker path gains no latency; Discord is ~31-36 ms later in the headphones (measured).
- Owner accepted: Discord is later in the headphones, and silent if BassSplit isn't running. Anything else set to
  play on the monitor is relayed too.
- **The K7's Windows volume scales its loopback.** The K7 has no hardware volume (`HardwareSupport` 0), so Windows
  applies the volume in software, before the loopback tap: at 80 % (-3.38 dB) the loopback is the mix x 0.678. The
  tap therefore subtracts the relay's samples x that gain (`AppRelay.LoopbackGainL/R`, per channel, set by
  `AudioEngine.UpdateSourceGain` every tick and at once on a volume notification; read-only on the K7). Without this,
  1 - gain of Discord stays in the speaker feed, inverted (measured at 80 %: about a third). While the K7 is muted the
  relay plays silence. A device with hardware volume has an unscaled loopback (gain 1). Side effect: the speakers
  follow the K7's Windows volume slider too. During a volume change itself a short trace can pass (not measured).
- Alignment: offset = loopback frame index - relay stream position is constant while neither stream glitches (each K7
  engine pass adds the same frames to both, both start on a pass boundary). Estimated from the relay's `IAudioClock`
  + loopback packet QPC (~50 frames off), snapped to the 480-frame pass grid; rechecked every ~3 s
  (`RelayAligner`, selftest). **Loopback timestamps are stale after an idle source** (the first packets carry the time from
  before the silence): an offset counts only after 6 agreeing packets with a fresh timestamp. The old code locked on the
  first one and leaked Discord for 9 s whenever the relay started on a silent K7 (2026-11-28). Relay starvation bumps an epoch (restart, realign); a loopback discontinuity invalidates the tap. **Fail-safe: while unaligned the
  relay outputs silence**, so a fault drops Discord briefly instead of leaking it.
- Input: `SessionScanner.FindAppDevice` picks the render device (not the K7, not the speakers) holding a Discord-tree
  audio session (active preferred). Rescanned every 3 s; a switch rebuilds the relay. Unknown device -> process
  loopback (`ProcessLoopbackCapture`, include mode), which works wherever Discord plays but Windows adds a fixed ~40
  ms to it (68 ms total measured; it hiccuped twice, 26 ms gap). `BASSSPLIT_RELAY_CAPTURE=process` forces it.
- `DirectPlayDetector` (is Discord playing straight to the K7?), two modes:
  - Device capture (normal): the relay only carries what is on the silent device, so direct playback is never heard
    twice. **Never silence the relay in this mode**; status only. Direct = Discord's own level (a process loopback
    kept just for that) shows sound while the silent device has none. It used to run the session check below and
    silence the relay: every new loopback recorder in Discord's tree (its mic/echo-cancel pipeline restarting, e.g.
    on a mic mute toggle) looked like direct playback while friends talked and cut their voices for 0.25-1 s (14
    times in 3.5 h of real use).
  - Process capture (fallback): the relay captures Discord wherever it plays, so direct playback would be doubled: the
    relay goes quiet and the status says so. A Discord-tree session on the K7 counts as direct playback only if its
    meter follows Discord's own level; sessions that show sound while Discord is silent are loopback recorders and are
    ignored.
- **The relay's housekeeping must not allocate**: `ProcessSnapshot`, `SessionScanner`, cached status strings.
  Starting/stopping/switching the relay may.
- The relay pins its own session volume to 100 % (the subtraction must match); the user sets Discord's volume in
  Discord.
- Never use low-latency shared mode for the relay stream: it would change the K7's engine period for every app.
- Monitor off or asleep: not tested, by the owner's choice ("not needed"). Expected: Discord falls back to the K7.

Testing it: the `lab` skill (`relaytest`).
