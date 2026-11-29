# BassSplit

A Windows tray app that plays whatever is on your headphones through a second audio device as well, so a pair of
speakers (or a subwoofer) can fill in the bass while you listen on headphones. The music's path to the headphones is
never touched: BassSplit only listens to it. (With the optional Discord feature on, it plays Discord, and only Discord,
into the headphones itself.)

```
music / games ──> headphone DAC (Windows default output) ──> headphones
                        │
                        └─ passive WASAPI loopback ──> BassSplit ──> second device ──> amp ──> speakers
                                                  crossover, room EQ, limiter
```

It is a personal project, written for one setup (FiiO K7 headphone DAC, onboard Realtek line-out into an amp) and shared
so people can see how it was done. It has only been tested on that machine, on Windows 10.

## What it does

- **Bass only / Full range / Off**, switched from the panel, the tray menu or a global shortcut (Ctrl+Alt+B).
- **Low latency**: an estimated 14 ms from the headphone mix to the speaker output, with the speaker device in exclusive mode.
  Any delay needed to line the two up is added to the speakers, never to the headphones.
- **Two devices, two clocks**: a PI controller drives a variable-ratio sinc resampler, so the speakers never
  drift away from the headphones or run dry.
- **Crossover**: 60-200 Hz, Linkwitz-Riley 24 dB/octave, adjustable while music plays without clicks.
- **Room correction**: plays a sweep on the speakers, records it with a microphone at the seat and cuts the
  bass peaks it finds. Cuts only, and no added latency.
- **Keep Discord off the speakers** (optional): voices stay in the headphones only. Discord plays to a silent device,
  BassSplit relays it to the headphones and subtracts exactly those samples from the speaker feed. Discord is
  about 31-36 ms later in the headphones with this on.

## How it was done

The interesting parts, in `src/BassSplit.Core/Audio`:

| File | What it is |
|---|---|
| `LoopbackCapture.cs` | event-driven capture of the headphone mix |
| `RenderStream.cs` | own COM interop for exclusive, low-latency shared and shared output |
| `RenderCore.cs` | buffer level estimate, start-up cushion, underrun and silence handling, alignment delay |
| `DriftController.cs`, `SincResampler.cs` | clock drift between the two devices |
| `SpeakerDsp.cs`, `Lr4LowPass.cs`, `PeakingEq.cs` | crossover, room EQ, limiter |
| `RoomAnalysis.cs` | sweep, deconvolution, and fitting the cuts |
| `AppRelay.cs` | the Discord relay and its sample-exact subtraction |
| `EngineLink.cs`, `EngineServer.cs` | the audio engine runs in its own process, so UI garbage collections can't interrupt it |

`src/BassSplit` is the WPF tray app. `tools/BassSplit.Lab` is the test and measurement tool: offline self-tests, and
on-device latency and acoustic measurements. `.claude/rules` holds the detailed design notes, including what was measured
and which approaches failed. The project was built with [Claude Code](https://claude.com/claude-code).

## Building

Needs Windows and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (x64).

```powershell
dotnet build src\BassSplit\BassSplit.csproj -c Release
```

For one self-contained exe in `app\`:

```powershell
dotnet publish src\BassSplit -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o app
```

Offline tests (no audio devices needed):

```powershell
dotnet run --project tools\BassSplit.Lab -c Release -- selftest
```

## Trying it on another machine

- Pick both devices under Settings (gear) > Devices. First-run guesses favour a FiiO K7 and a Realtek output.
- Exclusive output is **on by default**: no other app can use the speaker device meanwhile. It needs
  "Allow applications to take exclusive control" ticked for that device in Windows, and falls back to shared mode
  if it can't get it.
- Start with the speaker volume low. The speaker delay has to be set for your own seat and speakers.
- The measurement commands in `tools/BassSplit.Lab` default to the original devices by name.
- No admin rights are needed. Settings are stored in `%APPDATA%\BassSplit\settings.json`.

Uses [NAudio](https://github.com/naudio/NAudio) (MIT).
