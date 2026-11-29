# BassSplit

Windows tray app (C#, .NET 8, WPF UI, NAudio.Wasapi). It copies whatever plays on the headphone DAC via WASAPI loopback,
filters it, and plays it on a second device, so the speakers add bass while the owner listens on headphones.

```
music/games -> FiiO K7 (Windows default) -> DT 1990 headphones            (never touched)
                  └ passive loopback -> BassSplit (crossover, room EQ, limiter)
                      -> Realtek line-out (exclusive) -> TEAC AG-D8900 (analog in) -> 2x Cerwin-Vega D-3
Discord -> silent monitor audio (XG27AQDMG) -> BassSplit relay -> K7, subtracted from the speaker feed
```

## The owner's gear

| Part | What | Notes |
|---|---|---|
| Headphones | beyerdynamic **DT 1990 Pro, 250 ohm**, **Dekoni Elite Fenestrated Sheepskin** pads | open back. Curves: `data/reference/headphones-dt1990` |
| DAC/amp | **FiiO K7**, USB, Windows default output | 48 kHz float, 10 ms engine period, **no hardware volume** |
| Speaker DAC | onboard **Realtek ALC897** line-out | exclusive 3 ms, Int32 |
| Receiver | **TEAC AG-D8900** (5.1 AV, ~2000) as the speaker amp | Stereo mode, controls flat, front terminals; analog in |
| Speakers | **two Cerwin-Vega D-3**: 10-inch woofer, 3-way, ported | **old foam surrounds still in, not inspected, not replaced** (owner, 2026-11-28) |
| Mic | **fifine AmpliGame AM8** (USB 3142:A010, shows as "fifine Microphone") | dynamic cardioid, rated **50 Hz-16 kHz**, no calibration. Normally within a foot of the owner's head |
| Monitor audio | XG27AQDMG over AMD HDMI | silent; Discord's output device |
| PC | Ryzen 7 7800X3D, Windows 10, display at 125 % | 96 MB L3 makes .NET's gen0 48 MB: see engine-process rule |

Specs, sources and conflicts between sources: `data/reference/gear.md`. When the foams or pads change, update this table,
`gear.md` and start new measurements; old ones no longer describe the setup.

## Hard rules (from the owner)

- **Never touch, wrap, or re-route the K7 path.** Only passive loopback capture on the source device. Never open it for
  output, never change its format, volume, period, or default status. No headphone EQ: that would process the K7 path.
  One approved exception (owner, 2026-11-27): the Discord relay may play **Discord's audio only** into the K7
  through an ordinary shared stream (never exclusive, never low-latency mode).
- **All latency lands on the speaker path only.** Alignment is done by delaying the speakers, never the headphones.
- No admin rights at runtime. Settings live in `%APPDATA%\BassSplit\settings.json`; autostart uses HKCU Run.
- Test on the real devices before calling anything done, and report measured speaker-path latency.
- Ask the owner when a decision is theirs. They want minimal latency ("whatever it takes").
- **The owner never reads these files** (they said so): they are for Claude. Tell them results and decisions in chat.
- Keep docs current in the place the table below names, short, one home per fact. **No backlog** anywhere: open items are
  either fixed or asked about, not carried forward.

Always true, details in the scoped rules:

- Nothing periodic in the engine process may allocate (a GC pause drops a speaker buffer). Never merge UI and engine.
- Never silence the relay in device-capture mode; never use low-latency mode for it.
- No broad room cuts from the mic's curve: the 63-80 Hz step is unexplained and the mic is unrated below 50 Hz.
- Source files are UTF-8 without BOM with non-ASCII characters: never rewrite them with PowerShell `Get/Set-Content`.

## Where things are, and where new things go

| What | Where | In git |
|---|---|---|
| Design notes per area (load by themselves when those files are touched) | `.claude/rules/`: speaker-path, engine-process, discord-relay, room-correction, ui | yes, public |
| Procedures | `.claude/skills/`: `publish`, `lab` (tests, pipe commands, check matrix), `measure` (acoustic) | yes, public |
| Current state and settings, read first when resuming | `HANDOFF.md` | no (`.git/info/exclude`) |
| What was measured/tried/decided, with numbers | `data/LOG.md` | no |
| Index of recordings, logs, references | `data/README.md` | no |
| Room sweeps (save each run with `tools/save-sweep.ps1`) | `data/measurements/room/` | no |
| Engine logs, relay tests | `data/measurements/engine/` | no |
| Headphone/speaker/receiver/mic curves, graphs, specs | `data/reference/` (`overview.html` = charts) | no |
| Docs as they were before the 2026-11-28 cleanup | `data/archive/` | no |
| Data the selftest needs | `tools/BassSplit.Lab/TestData/` (embedded) | yes |

Other people's graphs and the owner's recordings never go in the repo.

## AppData trap (cost the owner their settings once, 2026-11-28)

The Claude desktop app redirects `%APPDATA%`/`%LOCALAPPDATA%` writes of everything it starts into its own package folder.
A BassSplit started from a Claude session (`Start-Process`) keeps its settings **there**; the same exe started by Windows
or the owner reads the real file. Two sets of settings, and Claude's shell shows the private one if it exists.

- Start the app only through WMI or from Explorer (`publish` skill). Change settings through the control pipe, which
  reaches whichever app is running.
- The truth about the running app is `app report` / `app status`, not `settings.json`. WMI `CIM_DataFile` shows the real file.
- The .NET SDK (`%LOCALAPPDATA%\Microsoft\dotnet`) is in that private folder too: only Claude sessions see it.
- `C:\Program Files\BassSplit` is not redirected.

## Code map

```
BassSplit.sln, Directory.Build.props   net8.0-windows, x64, unsafe allowed
src/BassSplit.Core/Audio/              engine (no UI)
  AudioEngine      supervisor thread: build/tear down Pipeline, device notifications, retries, history log
  Pipeline         one LoopbackCapture + SpeakerRenderer for a fixed device pair/format
  LoopbackCapture  event-driven shared loopback on the source -> StereoRing (MMCSS "Pro Audio")
  SpeakerRenderer  event-driven output thread; exclusive or shared via RenderStream
  RenderStream     own COM interop (IAudioClient3): exclusive (min period) > shared low-latency > shared
  RenderCore       device-independent heart: level estimate, drift PI, priming/underrun/idle/resync, startup cushion,
                   alignment delay slide, margin adapt/relax, resampler + DSP
  DriftController  PI on smoothed (level - target); SincResampler: 32-tap windowed sinc, variable ratio
  SpeakerDsp       [room sweep] -> mono sum -> LR4 crossfade (bass/full) -> room EQ -> gain/mute/mode -> limiter
  Lr4LowPass, PeakingEq (room cuts), RoomAnalysis (sweep, deconvolution, trend, fit, FFT, MicRecorder)
  SampleFormat     mix-format <-> stereo float; DeviceCatalog: DeviceRef (ID + names), ignores the "2- " USB prefix
  EngineTypes      EngineParams (live), PipelineStats (+ event log), OutputMeter, EngineStatus
  EngineLink, EngineServer   shared memory UI <-> engine process; its 10 ms loop, allocation-free
  AppRelay, ProcessLoopbackCapture, DirectPlayDetector, SessionScanner, ProcessSnapshot   Discord relay
src/BassSplit.Core/ControlPipe.cs      named-pipe client (current user only)
src/BassSplit/                         tray app: WPF window + themed WPF tray menu; WinForms only for NotifyIcon, the
                                       hotkey message window and tray icon drawing
  Program (--engine branch, loads no WPF / --cmd / single instance), EngineHost (starts + supervises the engine process),
  TrayApp (tray, menu, hotkey, settings, pipe commands), RoomCorrection, AppSettings, Hotkey, TrayIcons,
  StartupRegistration, ControlServer; Themes/ (Dark/Light = brushes only, Controls.xaml = styles);
  UI/ (MainWindow + .Room, RoomGraph, SlidingSelector, Visuals, Theme, ModeToast); Assets/ (icon, tools/make-icon.ps1)
tools/BassSplit.Lab/                   console test/measurement tool
tools/*.ps1                            monitor, ui-stress, make-icon, save-sweep, distort
app/BassSplit.exe                      published self-contained single-file build (what autostart runs)
```

## Build, git

```powershell
$dn = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
& $dn build "C:\Program Files\BassSplit\src\BassSplit\BassSplit.csproj" -c Release   # build the projects, not the solution
& $dn build "C:\Program Files\BassSplit\tools\BassSplit.Lab\BassSplit.Lab.csproj" -c Release
```

Public repo: https://github.com/Everyoneloveachother/BassSplit, branch `main`, shared so people can see how it was done;
`README.md` is its front page. Everything committed is public: check for private details first. No license. The commit
identity is set in this repo only, with GitHub's no-reply address (never the real email). Git signs in through Git
Credential Manager (no GitHub CLI). **Commit or push only when the owner asks.**
