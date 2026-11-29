---
name: lab
description: BassSplit.Lab test commands and the running app's control pipe (status, events, selftest, ui-stress, relaytest, device checks), and which checks must follow which kind of change. Use when testing, verifying or diagnosing BassSplit.
---

# BassSplit.Lab and the control pipe

```powershell
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
$lab = "C:\Program Files\BassSplit\tools\BassSplit.Lab\bin\Release\net8.0-windows\win-x64\BassSplit.Lab.exe"
# rebuild: & "$env:DOTNET_ROOT\dotnet.exe" build "C:\Program Files\BassSplit\tools\BassSplit.Lab\BassSplit.Lab.csproj" -c Release
```

## Which checks follow which change

| Change | Checks |
|---|---|
| Any | build + `selftest` (offline) |
| Engine / DSP | publish, real-device checks the change touches, `engineGc.allocatedKb` flat over minutes, `OutputGlitches` 0 |
| Relay | `relaytest` (speaker feed -180 dB at any K7 volume, no "relay silenced" event); live: `meter 60` while Discord talks and nothing else plays, speakers must stay at -180 dB; start the relay on a silent K7, the log must show one "relay aligned" and no "offset moved" |
| UI | `tools\ui-stress.ps1` with music playing: must end `glitches=0` |
| Room correction | a `room measure` / `room verify` pair (audible), `roomdiff`, `allocatedKb` flat |
| Latency / alignment | acoustic `--alternate`, three runs (the `measure` skill) |

Healthy status: `engineGc.allocatedKb` does not grow in a steady state, `stats.OutputGlitches` stays 0 over hours of use
(check events for `output glitch`), `EstimatedLatencyMs` ~14.3 in Bass exclusive, Underruns 0.

## Offline / quiet

```powershell
& $lab selftest            # LR4 response, resampler SNR, click-free parameter changes, room EQ, sweep crossfade, room fit
                           # (simulated rooms + the real seat curve in TestData\), 300 s drift sims
& $lab devices             # endpoints, mix formats, periods, IAudioClient3 shared periods
& $lab probe FiiO          # loopback event cadence on the source (needs audio playing)
& $lab sessions Realtek    # which apps hold a device (who blocks exclusive)
& $lab meter 20             # speaker output vs Discord level of the running app (shared memory; panel closed). Positive control: playnoise FiiO 5 9 --level 0.0001
& $lab roomfile [wav] [--mode bass --fc 86] [--csv out.csv]   # analyse a room recording; --csv = all points
& $lab roomdiff a.wav b.wav                                   # absolute response difference b - a
& $lab pathdelay --mode full   # software path via loopback of both devices: shared output only
```

## Control pipe (`& $lab app <command>`)

Use the Lab for replies: `BassSplit.exe --cmd` runs the command but prints nothing from non-console hosts.
**Setting commands are saved to the owner's settings**: restore what you change.

- `status` (JSON incl. `engineGc` / UI `gc` / `relay`), `events`, `report` (what "Copy diagnostics" copies, " | " lines)
- `"mode bass|full|off"`, `"mute on|off"`, `"gain <dB>"`, `"fc <Hz>"`, `"delay 1.5"`, `"mono on|off"`,
  `"exclusive on|off"`, `"discord on|off"`, `"popup on|off"`, `hotkey` (what the shortcut does), `midclick`
- `show|hide`, `"theme dark|light|system"`, `"page 0-3"` (panel, settings, diagnostics, room), `"scroll 0-1"`,
  `"resize top|bottom <dy>"` (one drag of that Settings edge, down = positive), `menu|closemenu`,
  `"notice <text>"` (warning banners; alone clears), `gc` (time one UI gen0 collection), `exit`
- `room` (JSON), `"room measure|verify"` (**AUDIBLE** 9 s sweep on the speakers; poll `room`), `"room mic fifine|default"`,
  `"room curve"`, `"room forget"`
- `"eq on|off|clear|auto"`, `"eq add <Hz> <dB> <Q>"`, `"eq set <n> <Hz> <dB> <Q>"`, `"eq del <n>"`
- `relaydump` (with `BASSSPLIT_RELAY_DEBUG=1`; then `& $lab dumpanalyze`)

## Scripts

- `tools\ui-stress.ps1`: UI stress while music plays.
- `tools\monitor.ps1 -Seconds 600 -Every 2 -Out monitor.csv`: CSV of engine status + CPU. Keep results in `data\measurements\engine`.

## relaytest (Discord relay end to end)

Lab plays noise to the monitor (`--dummy name`, default AMD) and reports delay/gain in the K7 loopback and what is left in
the speaker feed. Needs the app started with `$env:BASSSPLIT_RELAY_APP = "BassSplit.Lab.exe"` (relays the Lab instead of
Discord; optional `BASSSPLIT_RELAY_DEBUG=1`), then app `mode full`, `exclusive off`.

- Delay is relative to a direct play (direct = 0 +-0.3 ms, checked via the speaker feed of `relaytest --direct` with
  `discord off` minus `pathdelay`). It is only right if the monitor device is already active: an idle device takes ~45 ms
  to start and the test counts that (77 ms instead of 33). Start `& $lab playnoise AMD 30 9 --level 0.0005` a few
  seconds before. `playnoise AMD 60 9 --level 0.001` holds an active session for long runs.
- Expect the speaker feed at -180 dB at ANY K7 volume, and no "relay silenced" event.
- With `BASSSPLIT_RELAY_APP` set, every Lab process counts as "the app", including `$lab app status`: query the pipe from
  PowerShell instead (NamedPipeClientStream "BassSplit.Control", write a line, read a line).
- Other relay tools: `relaylocal` (relay inside this process), `plcycle [n]` (process loopback start/stop, must never fail).
- Restore mode/exclusive afterwards.
