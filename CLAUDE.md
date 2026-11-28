# BassSplit

Windows tray app (C#, .NET 8, WPF UI, NAudio.Wasapi). It copies whatever plays on the headphone DAC
(FiiO K7, Windows default output) via WASAPI loopback, filters it, and plays it on a second device
(onboard Realtek line-out -> amp -> speakers).

## Hard rules (from the owner)

- **Never touch, wrap, or re-route the K7 path.** Only passive loopback capture on the source device.
  Never open it for output, never change its format, volume, period, or default status.
  One approved exception (owner, 2026-11-27): the Discord relay may play **Discord's audio only** into the K7
  through an ordinary shared stream (never exclusive, never low-latency mode). Everything else stays untouched.
- **All latency lands on the speaker path only.** Alignment is done by delaying the speakers, never the headphones.
- No admin rights at runtime. Settings live in `%APPDATA%\BassSplit\settings.json`; autostart uses HKCU Run.
- Test on the real devices before calling anything done, and report measured speaker-path latency.
- Docs: keep this file and `HANDOFF.md` current. **No backlog** in either. Open items are either fixed
  or asked about, not carried forward.
- Ask the owner when a decision is theirs. They want minimal latency ("whatever it takes").

## Layout

```
BassSplit.sln, Directory.Build.props   net8.0-windows, x64, unsafe allowed
src/BassSplit.Core/Audio/              engine (no UI)
  AudioEngine.cs     supervisor thread: build/tear down Pipeline, device notifications, retries, history log
  Pipeline.cs        one LoopbackCapture + SpeakerRenderer for a fixed device pair/format
  LoopbackCapture.cs event-driven shared loopback on the source -> StereoRing (MMCSS "Pro Audio")
  SpeakerRenderer.cs event-driven output thread; exclusive or shared via RenderStream
  RenderStream.cs    own COM interop (IAudioClient3): exclusive (min period) > shared low-latency > shared
  RenderCore.cs      device-independent heart: level estimate, drift PI, priming/underrun/idle/resync,
                     startup cushion, alignment delay slide, margin adapt/relax, resampler + DSP
  DriftController.cs PI on smoothed (level - target) error; anti-windup; learning paused after starts
  SincResampler.cs   32-tap windowed sinc, variable ratio, pulls from ring
  SpeakerDsp.cs      [room sweep] -> mono sum -> LR4 crossfade (bass/full) -> room EQ -> gain/mute/mode -> no-lookahead limiter
  Lr4LowPass.cs      LR4 as 2x Butterworth TPT SVF (smooth cutoff modulation)
  PeakingEq.cs       room correction: 4 cut-only bell filters (TPT SVF), gliding parameters, exact response formula
  RoomAnalysis.cs    room measurement: RoomSweep (the log sweep), deconvolution + smoothing, trend baseline, cut fitting,
                     EqBand / RoomCurve (settings types), FFT, MicRecorder (UI process / Lab only: allocates)
  SampleFormat.cs    mix-format <-> stereo float conversion (float32, PCM16/24/32)
  DeviceCatalog.cs   DeviceRef (ID + names), resolve by ID then by name ignoring "2- " USB prefix; render or capture
  EngineTypes.cs     EngineParams (live), PipelineStats (+ event log), OutputMeter, EngineStatus
  EngineLink.cs      shared memory between UI and engine process (control, seqlocked status, meter, text)
  EngineServer.cs    body of the engine process: AudioEngine <-> EngineLink, 10 ms loop, allocation-free
  AppRelay.cs        Discord relay: capture -> RenderCore -> shared stream into the K7, sample history; Tap subtracts it
  ProcessLoopbackCapture.cs  per-app loopback (own COM interop); relay fallback input + Discord level
  DirectPlayDetector.cs      is Discord playing straight to the K7? (two modes, see the relay section)
  SessionScanner.cs  audio-session queries on raw COM pointers: allocation-free (which device does Discord play to)
  ProcessTree.cs     find an exe's root process and its descendants; ProcessSnapshot = the allocation-free
                     version the engine uses (ProcessTree's static helpers allocate: Lab only)
src/BassSplit.Core/ControlPipe.cs      named-pipe client (current user only)
src/BassSplit/                         tray app: WPF window + themed WPF tray menu; WinForms only for NotifyIcon,
                                       the hotkey message window and tray icon drawing
  Program.cs         --engine branch (no WPF loaded) / --cmd / single instance / WPF startup
  EngineHost.cs      starts + supervises the engine process (job object, restart on exit/hang), same API as AudioEngine
  TrayApp.cs         tray icon, menu, hotkey, settings save, control-pipe commands, UI prewarm
  RoomCorrection.cs  pushes the EQ bands to the engine; runs a room measurement (sweep, mic, analysis, fit)
  AppSettings.cs, Hotkey.cs, TrayIcons.cs (bar glyph per mode), StartupRegistration.cs, ControlServer.cs
  Themes/            Dark.xaml / Light.xaml (palette brushes only), Controls.xaml (all control styles)
  UI/                MainWindow.xaml(.cs) (the panel + Settings + Diagnostics pages), SlidingSelector (mode pill,
                     appearance), Visuals (LevelMeter, Sparkline, Reveal = animatable-height container), Theme,
                     ModeToast (pop-up above the tray for changes made without the window),
                     MainWindow.Room.cs + RoomGraph (the Room correction page, from Settings)
  Assets/BassSplit.ico  app icon, generated by tools/make-icon.ps1
tools/BassSplit.Lab/                   console test/measurement tool (see Testing)
tools/monitor.ps1                      CSV logger of engine status + CPU
tools/make-icon.ps1                    regenerates the app icon
app/BassSplit.exe                      published self-contained single-file build (what autostart runs)
```

## Build / publish

The .NET 8 SDK is installed per-user (no system SDK; system has only the .NET 6 runtime):

```powershell
$dn = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
& $dn build "C:\Program Files\BassSplit\BassSplit.sln" -c Release
# The running app locks app\BassSplit.exe: exit it first.
& "C:\Program Files\BassSplit\app\BassSplit.exe" --cmd exit
& $dn publish "C:\Program Files\BassSplit\src\BassSplit" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o "C:\Program Files\BassSplit\app"
Start-Process "C:\Program Files\BassSplit\app\BassSplit.exe" -ArgumentList "--tray"
```

Dev builds: `dotnet build src\BassSplit\BassSplit.csproj -c Release` writes to `src\BassSplit\bin\Release\...`.
Building the **solution** writes to `bin\x64\Release\...` instead (solution platform x64); don't run a stale copy
from the other folder by mistake.

The app must stay self-contained: autostart can't find the per-user SDK runtime. To run the Lab tool
(framework-dependent), set `$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"` first.
`C:\Program Files\BassSplit` is writable by the owner's account (Modify ACE granted with their consent);
no elevation is needed to build.

**Public GitHub repo** (2026-11-28): https://github.com/Everyoneloveachother/BassSplit, branch `main`, shared so people
can see how it was done; `README.md` is its front page. Everything committed is public, so check it for private
details first. Deliberately not in it: `HANDOFF.md` (kept local through `.git/info/exclude`), build output, recordings.
No license was added. The commit identity is set in this repo only, with GitHub's no-reply address (never the real
email). Commit or push only when the owner asks.

## How the speaker path works (the parts that are easy to break)

- **Latency budget** (exclusive output): ring target = capture packet (10 ms, the K7 engine period)
  + output period (3 ms) + fade reserve (2 ms) + jitter margin (3 ms) + alignment delay.
  The audible delay is the target minus one packet (a packet arrives all at once) plus the output buffer.
- **Level estimate** = ring frames + time since the last capture packet (removes the 10 ms sawtooth,
  so the controller is phase-independent and latency stays stable).
- **Drift**: PI controller, Kp 200 ppm/ms, Ki 10 ppm/(ms·s) (critically damped, ~5 s). The integrator is the
  clock offset (persisted as `LearnedDriftPpm`); it only learns in steady state (>4 s after a start,
  |error| < 5 ms) with anti-windup. Total correction up to ±0.5 % for transients.
- **Startup cushion**: each (re)start primes 15 ms extra, which slides away at 0.5 % speed (~3 s). Reason:
  the K7 engine delivers its first packets 15-22 ms apart after a start. Without it, every play/resume
  caused an underrun.
- **Underrun vs idle**: a dry-out is classified when packets return. Within 100 ms = underrun (margin +2 ms,
  unless within 2 s of a start); later = the source went silent (loopback sends nothing), which is normal.
  Extra margin relaxes 1 ms per 2 quiet minutes.
- **Alignment delay** (`AlignDelayMs`): held as extra ring level and changed by sliding (feed-forward into the
  resample ratio) at <= 5 ms/s, so it never clicks. In bass mode the LR4 group delay at DC (2*sqrt2/(2*pi*fc))
  is subtracted automatically. At the owner's 86 Hz that is 5.2 ms, more than the delay their seat needs (3.5 ms),
  so in Bass mode the delay is 0 and the bass still arrives ~2-3 ms after the headphones (DC to the LR4's group
  delay peak at 0.64 fc). At that crossover the delay setting only changes Full mode. The lag depends on the
  crossover: computed at DC for this seat, 60 Hz +4.2 ms, 70 +3.1, 80 +2.3, 86 +1.9, 100 +1.2, 120 +0.4, 134 ~0.
- **Exclusive output** needs "Allow applications to take exclusive control" ticked on the Realtek, and no
  other app holding the Realtek (Spotify with its output set to the Realtek blocked it once). The stream retries
  "device in use" for ~1.2 s, then falls back to shared (~26 ms later); the status window says so.
- Every device/format change, or unplug, faults the pipeline. The supervisor rebuilds it (500 ms after a fault,
  every 2 s while a device is missing, at once on a device notification). Default-device changes are ignored
  while running (we follow the chosen source).
- Audio threads never allocate except `PipelineStats.Log` (rare events only).

## Discord relay ("Keep Discord off the speakers")

- Setup: Discord's Output Device = a device nobody hears (the owner's monitor HDMI audio, XG27AQDMG). The relay
  (`AppRelay`) captures that device's loopback, plays it into the K7 via a shared `RenderStream` (RenderCore in Full
  mode handles the clock drift between the two devices), and keeps every written sample with its stream position.
  The speaker pipeline's `LoopbackCapture` calls `Tap.Subtract` on every packet: the K7 loopback is an exact float
  sum of all streams (residual -174 dBFS measured), so subtracting our own samples leaves no Discord at all.
  The speaker path gains no latency; Discord is ~31-36 ms later in the headphones (measured).
- **The K7's Windows volume scales its loopback.** The K7 has no hardware volume (`HardwareSupport` 0), so
  Windows applies the volume in software, before the loopback tap: at 80 % (-3.38 dB) the loopback is the mix
  x 0.678. The tap therefore subtracts the relay's samples x that gain (`AppRelay.LoopbackGainL/R`, per channel,
  set by `AudioEngine.UpdateSourceGain` every tick and at once on a volume notification; read-only on the K7).
  Without this, 1 - gain of Discord stays in the speaker feed, inverted (measured at 80 %: about a third). While
  the K7 is muted the relay plays silence. A device with hardware volume has an unscaled loopback (gain 1).
  Side effect to know: the speakers follow the K7's Windows volume slider too.
- Alignment: offset = loopback frame index - relay stream position is constant while neither stream glitches
  (each K7 engine pass adds the same frames to both, both start on a pass boundary). Estimated from the relay's
  `IAudioClock` + loopback packet QPC (~50 frames off), snapped to the 480-frame pass grid; rechecked every ~3 s.
  Relay starvation bumps an epoch (restart, realign); a loopback discontinuity invalidates the tap.
  **Fail-safe: while unaligned the relay outputs silence**, so a fault drops Discord briefly instead of leaking it.
- Input: `SessionScanner.FindAppDevice` picks the render device (not the K7, not the speakers) holding a Discord-tree
  audio session (active preferred). Rescanned every 3 s; a switch rebuilds the relay. Unknown device -> process
  loopback (`ProcessLoopbackCapture`, include mode), which works wherever Discord plays but Windows adds a fixed
  ~40 ms to it (68 ms total measured). `BASSSPLIT_RELAY_CAPTURE=process` forces it (A/B tests).
- `DirectPlayDetector` (is Discord playing straight to the K7?), two modes:
  - Device capture (normal): the relay only carries what is on the silent device, so direct playback is never
    heard twice. **Never silence the relay in this mode**; status only. Direct = Discord's own level (a process
    loopback kept just for that) shows sound while the silent device has none. It used to run the session check
    below and silence the relay: every new loopback recorder in Discord's tree (its mic/echo-cancel pipeline
    restarting, e.g. on a mic mute toggle) looked like direct playback while friends talked and cut their voices
    for 0.25-1 s (14 times in 3.5 h of real use).
  - Process capture (fallback): the relay captures Discord wherever it plays, so direct playback would be doubled:
    the relay goes quiet and the status says so. A Discord-tree session on the K7 counts as direct playback only
    if its meter follows Discord's own level; sessions that show sound while Discord is silent are loopback
    recorders and are ignored.
- **The relay's housekeeping must not allocate** (see "Two processes"): `ProcessSnapshot`, `SessionScanner`,
  cached status strings. Starting/stopping/switching the relay may.
- The relay pins its own session volume to 100 % (the subtraction must match); the user sets Discord's volume in Discord.
- Never use low-latency shared mode for the relay stream: it would change the K7's engine period for every app.

## Room correction (speakers only)

- Purpose: the room boosts a few bass notes (modes), which makes the speakers boom and blur against the
  headphones. Settings > "Room correction" measures the bass at the seat with a mic and cuts those peaks on the
  speaker path. Nothing is ever boosted, nothing touches the K7, and it adds **no latency** (IIR, no look-ahead,
  no buffering; speaker path still 14.3 ms settled).
- **EQ** (`PeakingEq`, inside `SpeakerDsp` after the LR4): up to 4 bell filters, cut only (-15..0 dB, Q 0.5-15,
  15-500 Hz), Cytomic TPT state-variable form like the LR4, so parameters can move while music plays. Every change
  glides (40 ms, and at least 2 x the band's ring time Q/(pi f) for narrow bands: releasing a -15 dB Q 15 notch
  under a tone faster than that swelled it +3 dB). Off = all bands glide to 0 dB (an exact pass-through); a
  removed band fades out where it is. Applies in Bass and Full mode. Settings: `RoomEqEnabled`, `RoomEq` (bands),
  `RoomMeasurement` (last curve), `Mic` (null = Windows default). `PeakingEq.BandDb` is the exact response the
  engine runs (checked by `selftest` to 0.05 dB); the fit and the graph use it.
- **Measurement signal**: the engine itself plays `RoomSweep` (log sweep 10 Hz-1 kHz, 8 s, -12 dBFS before the
  speaker volume, 0.3 s silence before, 1 s after) on the **speakers only**: `SpeakerDsp` crossfades its input from
  the music to the sweep (music fades out/in, no click) and runs it through the same LR4/EQ/volume/limiter. Started
  by bumping `EngineParams.TestSeq` (UI: `EngineHost.StartSweep`; done when `TestDoneSeq` reaches it). A rebuilt
  pipeline does not replay it. `RenderCore` keeps it uninterrupted through idle/dry-out/resync (no fades, no
  clears while `TestRunning`). The headphones hear nothing of it. The engine allocates nothing for it.
- **Recording and analysis** (UI process, `RoomCorrection.MeasureAsync`): opens the mic (shared, channel 0), waits
  until the mic actually delivers sound (a USB mic can start late; the first run once failed with "sweep not
  found"), forces the EQ off (unless "Check"), starts the sweep, records to the end, restores the EQ. Then
  `RoomAnalysis.Analyze`: decimate to ~6 kHz, deconvolve with the known sweep (regularised spectral division),
  window the impulse response **0.1 s before** the loudest point to 0.5 s after (a window starting only 10 ms
  early cut the slow build-up of the bass response differently each run: identical runs differed by up to 8 dB;
  with 0.1 s they agree within 0.1 dB from 28 to 145 Hz), 1/12-octave smoothing on a 1/48-octave grid 15-400 Hz.
  The same window placed before the response (between it and the sweep's harmonic distortion) gives the noise
  floor; points under 10 dB SNR are not drawn or fitted; a run under 12 dB median SNR is rejected.
  The last recording is kept as `%APPDATA%\BassSplit\room-last.wav` (Lab `roomfile` / `roomdiff`).
- **Stored curve** = speakers + room only: the crossover (in Bass mode) and the EQ that played are taken out, so
  the curve stays valid when the crossover or bands change later. 0 dB = median level 30 Hz-0.9 x crossover.
- **Fit** (`RoomAnalysis.Suggest`): cuts aim for the response's own **trend** (`Baseline`: running median over one
  octave), not a fixed level, so only narrow peaks (modes) are cut and the broad shape is left to the volume and
  crossover sliders. Aiming for a fixed level made the first real run cut 80-130 Hz by 10-12 dB in three bands,
  because the speakers (or the cheap mic) are ~15 dB weaker at 30-50 Hz than at 80-150 Hz. **Bends**: where the
  medians of the half octave below and above a point differ by more than 3 dB, the trend moves toward the higher
  one (fully at 6 dB). A plain centred median sinks into a roll-off, so the start of the flat part looked like a
  peak (seat run: a -4.4 dB cut at 39 Hz on a bend that was the same at the speaker). Always taking the higher
  side is wrong too: a mode next to a dip then measures too small (selftest's simulated room lost its 68 Hz cut).
  Greedy peak picking (> 3 dB above the trend), then coordinate descent; over-cutting costs half as much as a peak
  left standing; never cuts into a dip. Fit range: 20 Hz to 1.5 x crossover (Bass) or 250 Hz (Full).
- UI: graph (measured faint, with correction accent, target dashed = the trend through the crossover but never
  above the measured curve, since nothing is boosted; band dots draggable: sideways = frequency, down = deeper),
  on/off switch, band chips + frequency/cut/width sliders, "+ Add" (lands on the highest remaining peak), mic
  picker, Measure (replaces the bands) and Check (measures with the EQ on, keeps the bands, reports the highest
  peak left).
- The mic must be **at the listening position** for a real correction. Owner's room (2026-11-28): four seat runs
  (two in the morning, two with the mic fixed at ear height for the alignment test). Worst difference between runs,
  every 1/48-octave point from 28 to 140 Hz, level offset removed: 0.9 dB within the morning pair, 2.0 dB within the
  afternoon pair, 2.6 dB between them (all the large ones at 49-50 Hz, in a dip). Highest peak above the trend:
  +2.7 / +2.3 / +2.8 / +3.6 dB. The last run crossed the 3 dB threshold and fitted 40.5 Hz, -2.9 dB, Q 12: the
  **same roll-off-bend bump as the false 39 Hz cut** above, so the bend rule does not fully cover it (a deeper dip
  at 49 Hz pulls the trend down). Compare all points, not a thinned listing, before quoting an agreement figure.
  Every run also shows a ~20 dB rise from 63 to 80 Hz over a flat 37-63 Hz, also "at the speaker". Whether that is
  the speakers, the mic or the room is not established: the earlier spot's distance from the seat is uncertain.

## Two processes: UI and engine (do not merge them back)

- A .NET garbage collection pauses **every** managed thread in its process. Measured with the engine in the
  WPF process: UI collections took 3-7 ms (tab switches, theme change, the first collection after startup),
  longer than the 3 ms exclusive speaker buffer, and each one dropped a buffer (`output glitch` events).
- So the app starts `BassSplit.exe --engine <link> <parentPid> <driftPpm>` (same exe) and talks to it only
  through `EngineLink` shared memory. `EngineServer`'s 10 ms loop allocates nothing unless text changed, so the
  engine process does not collect while audio runs. The UI may allocate freely.
- **Nothing that runs periodically in the engine process may allocate**, however little. .NET sizes the youngest
  GC generation from the CPU cache: 48 MB on this 7800X3D. Garbage piles up to that, then one collection walks
  all of it: ~5 ms here. The first Discord relay allocated 20-45 KB/s in its once-a-second checks (NAudio session
  lists, process lists, strings) and dropped one speaker buffer every ~19 min (5 `output glitch` events in 3.5 h,
  each at a new gen0 count; engine working set grew to 183 MB). Check with the status JSON: `engineGc.allocatedKb`
  must stay flat in every steady state (option off, Discord closed, relay running), and gen0 must not climb.
- Safety net: `EngineHost` starts the engine with `DOTNET_GCgen0size` / `DOTNET_GCgen0MaxBudget` = 1 MB, so a
  collection that does happen takes 0.15-0.3 ms (measured) instead of 5. Not a licence to allocate.
- `Program.Main` handles `--engine` before touching any WPF type (keeps the engine process small).
- `EngineHost` restarts the engine 1 s after it exits, or if its heartbeat stalls > 3 s. A kill-on-close job
  object and a parent-process check make the engine exit when the UI dies. Parameters reach the engine within
  10 ms (they are smoothed there anyway).
- The UI still prewarms its window and collects once before starting the engine, so its own startup is quiet.
- Verify after UI or engine changes: the stress script in Testing below must end with `glitches=0`.

## UI notes

- WPF, custom chrome: borderless layered window (`AllowsTransparency`) with 11 px rounded corners and a 16 px
  transparent margin for the shadow (`ShadowMargin` in code must match `Outer.Margin`). Win10 has no native
  rounded corners, which is why it is layered. No `WindowChrome`: the title bar drags with `DragMove`.
- Layout (owner's pick, 2026-11-28): three pages in one window, sorted by how often they are used.
  **Panel** = status line, mode, volume (+ meter), crossover, warning banner, Discord line. **The panel keeps
  one height in every mode**: the crossover row stays in place and is dimmed and inert outside Bass only mode
  (`EnableCrossover`). It folded away at first and the owner disliked the panel changing size on a mode switch;
  a size change when opening Settings is fine with them.
  **Settings** (gear) = devices, exclusive, Discord, speaker delay, mono bass, startup, shortcut, appearance; it
  scrolls. It opens only about 110 taller than the panel (460 vs 350), so a row is cut off at the bottom and the
  scroll bar shows: the owner disliked the first version's jump to 600 and wants the cut-off row as the hint
  that there is more. On this page only, the top and bottom edges can be dragged to resize (`GripTop`/`GripBottom`,
  saved as `SettingsHeight`); the top edge resizes in place, the bottom edge moves the window along with the
  height because the frame is anchored at the canvas bottom. **Diagnostics** (from Settings, or a click on the latency figure) = graph, four rows, Copy
  diagnostics. It always opens on the panel. Keep everyday things on the panel and set-once things behind the gear.
- **The window is a fixed see-through canvas** (452 DIP wide, as tall as the work area) and the visible
  frame sits at its bottom (`Outer` is bottom-aligned). Page changes animate the frame's
  height inside the canvas through `Reveal` (reports an animated height, lays its child out at natural height).
  Do not go back to `SizeToContent`: resizing a layered window flickers, and the panel must grow upward with its
  bottom edge fixed above the tray. See-through pixels pass clicks through (checked with `WindowFromPoint`).
- Position is remembered by the frame's **left and bottom** edge (`PanelLeft`/`PanelBottom`), never the top:
  a top-edge position moved the panel whenever its height changed. `KeepOnScreen` moves the window down while a
  tall page would stick out above the screen (`_nudge`), and back afterwards.
- Mouse wheel: nudges the two sliders on the panel. On the Settings page it only ever scrolls (the page handles
  `PreviewMouseWheel`), so a wheel tick can't change the delay or switch a focused device picker.
- Theme: `Dark.xaml` / `Light.xaml` hold only brushes; everything uses `DynamicResource`, `Theme.Apply` swaps the
  palette live ("System" follows Windows). Never give a style the same key as a brush (a `Divider` clash crashed it).
- Hover/press feedback animates overlay opacity, never a shared brush. Meter and status pulse run at 30 fps and
  only redraw while something moves (open window ~0.06 % CPU with music playing; hidden ~0.005 %).
- The tray menu is a WPF `ContextMenu`; `SetForegroundWindow` on its popup makes outside clicks close it.
- Tray icon: left-click opens/closes the window, right-click the menu, middle-click mutes/unmutes the speakers.
- `ModeToast`: when the mode or mute changes without the window open (global shortcut, tray middle-click), a
  small pop-up above the tray names the new state for 1.5 s. It never activates and is click-through
  (`WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW`) and is skipped while the window is visible. It has
  no switch in the UI any more (`ShowModePopup` in settings.json, or `app "popup off"`). Its mark uses the tray
  icon's shapes and colours.
- Speaker-path figure (status line, graph, tray): `MainWindow.SpeakerPathMs`. Live estimate while audio plays;
  while idle the ring is empty and the live estimate reads ~6 ms, so it shows the settled value instead.
- Volume slider: mark at 0 dB, double-click returns to 0 dB. Diagnostics: dropouts are shown "since" the
  pipeline's start (`TrayApp.StatsSince`). "Copy diagnostics" = `MainWindow.Report()`: every figure (also the
  ones no longer shown on screen), settings, the Discord relay, the engine's collection/allocation counters and
  the event log.
- Event-log lines start with `EventStamp` ("yyyy-MM-dd HH:mm:ss.fff", 23 chars): the logs are merged by plain
  text sort, which went wrong across midnight when the stamp was time-only.
- **Source files are UTF-8 without BOM and contain non-ASCII characters** (MDL2 icon glyphs, "·", "–"). Never
  rewrite one with Windows PowerShell's `Get-Content`/`Set-Content`: it reads them as ANSI and saves mojibake
  ("Â·", "â€“"). Use the Edit tool, `sed`, or .NET `ReadAllText/WriteAllText` with an explicit UTF-8 encoding.

## Testing

```powershell
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
$lab = "C:\Program Files\BassSplit\tools\BassSplit.Lab\bin\Release\net8.0-windows\win-x64\BassSplit.Lab.exe"
& $lab selftest            # LR4 response, resampler SNR, click-free parameter changes, room EQ response + click-free
                           # changes, sweep crossfade, room fit on a simulated room (48 and 44.1 kHz) and a simulated
                           # speaker roll-off, the fit on the real seat measurement (TestData\, embedded), 300 s drift sims
& $lab roomfile [wav] [--mode bass --fc 86]   # analyse a room recording (default %APPDATA%\BassSplit\room-last.wav)
& $lab roomdiff a.wav b.wav                   # absolute response difference b - a (repeatability, EQ on vs off)
& $lab devices             # endpoints, mix formats, periods, IAudioClient3 shared periods
& $lab probe FiiO          # loopback event cadence on the source (needs audio playing)
& $lab sessions Realtek    # which apps hold a device (who blocks exclusive)
& $lab app status          # app status JSON via the control pipe (incl. engineGc with allocatedKb / UI gc); also: app events, app "mode full",
                           # app "mute on", app "delay 1.5", app show|hide, app "theme dark|light|system",
                           # app "page 0-3" (0 panel, 1 settings, 2 diagnostics, 3 room correction), app "scroll 0-1" (Settings page),
                           # app room (JSON), app "room measure|verify" (AUDIBLE 9 s sweep on the speakers; poll "room"),
                           # app "room mic fifine|default", app "room curve", app "room forget",
                           # app "eq on|off|clear|auto", app "eq add <Hz> <dB> <Q>", app "eq set <n> <Hz> <dB> <Q>", app "eq del <n>",
                           # app "resize top|bottom <dy>" (one drag of that Settings edge by dy DIPs, down = positive),
                           # app "notice <text>" (show the warning banners; "notice" alone clears), app report
                           # (the text "Copy diagnostics" copies, lines joined with " | "),
                           # app menu|closemenu, app gc (time one UI gen0 collection), app exit ...
                           # app hotkey (what the global shortcut does, incl. the pop-up), app midclick (tray
                           # middle-click: mute + pop-up), app "popup on|off"
                           # (use the Lab for replies: BassSplit.exe --cmd runs the command but prints nothing from non-console hosts)
powershell -File "C:\Program Files\BassSplit\tools\ui-stress.ps1"   # UI stress while music plays: must end with glitches=0
& $lab relaytest           # Discord relay end to end: Lab plays noise to the monitor ("--dummy name", default AMD),
                           # reports delay/gain in the K7 loopback and what is left in the speaker feed.
                           # Needs the app started with $env:BASSSPLIT_RELAY_APP = "BassSplit.Lab.exe" (relays the Lab
                           # instead of Discord; optional BASSSPLIT_RELAY_DEBUG=1 for relay dumps), then app "mode full",
                           # app "exclusive off". Delay is relative to a direct play (direct = 0 +-0.3 ms, checked via
                           # the speaker feed of "relaytest --direct" with "discord off" minus pathdelay).
                           # The delay number is only right if the monitor device is already active: an idle
                           # device takes ~45 ms to start and the test counts that (77 ms instead of 33). Start
                           # `& $lab playnoise AMD 30 9 --level 0.0005` a few seconds before. Expect the speaker
                           # feed at -180 dB at ANY K7 volume, and no "relay silenced" event.
                           # Restore mode/exclusive afterwards: the pipe commands are saved to settings.
                           # With BASSSPLIT_RELAY_APP set, every Lab process counts as "the app", including
                           # `$lab app status`: query the pipe from PowerShell instead (NamedPipeClientStream
                           # "BassSplit.Control", write a line, read a line).
& $lab playnoise AMD 60 9 --level 0.001   # quiet noise on a device: holds an active session for long relay runs
& $lab acoustic seat --alternate --count 24   # AUDIBLE offset speaker vs headphones at the seat (see below)
& $lab pathdelay --mode full   # software path via loopback of both devices: shared output only (exclusive can't be looped back)
powershell -File "C:\Program Files\BassSplit\tools\monitor.ps1" -Seconds 600 -Every 2 -Out monitor.csv
```

**Acoustic method** (the number that matters): the fifine USB mic sits **at the seat, at ear height**, with one
headphone cup a few cm to a hand-width from it (not worn, not covering the mic). The speaker must be the louder of the
two at the mic (the run prints it: ~18 dB at the owner's seat; under 6 dB it warns). Lab plays 1.5 kHz Hann bursts
into the K7; `--alternate` mutes the app over the pipe for every other click (muted = headphones only, unmuted =
speaker dominates), all in **one** recording, matched-filtered against the source loopback. Each speaker click is
compared with the headphone clicks just before and after it, which cancels the cheap mic's drifting timeline. The
older `--toggle-mute` (first half muted, second half unmuted, one straight-line drift fit) was off by up to ~0.5 ms
because the fifine's drift changes speed within a run. Offset = speaker − headphones at the mic = what the listener
hears; no distance correction, since the mic is where the ears are (the cup's few cm add ≤ 0.3 ms). Repeat runs
agreed within ~0.3 ms, except one that read 0.6 ms high: +0.8 ms for five clicks, then a step to +0.45, cause not
found. Do at least three runs and report all of them. Do not compare separate runs by absolute time: the K7 loopback timestamp's offset to real time
varies by several ms between runs. Needs a quiet room (the furnace running wrecked a run).
Requires: Windows mic access allowed for desktop apps, app in Full mode, clicks loud enough (default level is fine).

## Machine facts (2026-11-28)

- K7: 48 kHz float 2 ch, 10 ms engine period. Loopback events fire every 10.00 ms (max 10.11) in steady state.
  No hardware volume or mute: Windows' volume is software and comes before the loopback (see the relay section).
- Realtek: shared periods fixed at 480 frames (no IAudioClient3 low latency); exclusive min period 3 ms, Int32.
- Monitor audio "1 - XG27AQDMG (AMD High Definition Audio Device)": 48 kHz float 2 ch, 10 ms; silent (nothing
  connected); Discord's output device for the relay.
- CPU: 7800X3D (16 logical, 96 MB L3). Engine process 0.023 % of the machine with the Discord option on and
  Discord closed, 64 MB working set (28 MB private). UI process ~0.005 % hidden, ~0.06 % with the window open and
  music playing; 115 MB hidden, 170-290 MB after the window was opened.
- Display at 125 % scaling (panel 420 DIP wide; the window canvas is 452 DIP wide and as tall as the work area).
