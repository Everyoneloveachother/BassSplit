---
name: measure
description: Acoustic measurements with the owner's mic - room sweeps at the seat, speaker/headphone alignment, distortion check, before/after foam comparisons - and how to save and index the results. Use before any audible test on the speakers or headphones.
---

# Measuring at the owner's seat

Audible tests: tell the owner first, and what to set up. Needs a quiet room (the furnace running wrecked a run).
Mic: fifine AmpliGame AM8, rated 50 Hz-16 kHz, no calibration file. Windows mic access for desktop apps is on.

Write down with **every** run: mic spot and height, pop filter on/off, receiver volume knob position, foams (old/new),
app mode / crossover / gain / EQ. The before-foams reference is weaker for lack of this (knob position unknown).

## Room sweep (bass response, 9 s)

1. Mic at the listening position, ear height. Headphones away from the mic.
2. `& $lab app "room measure"` (or `"room verify"` = EQ stays on), poll `& $lab app room` (the `lab` skill has `$lab`).
   Measure **replaces** the owner's cuts: note them first.
3. Save it at once, before the next run overwrites it:
   `powershell -File "C:\Program Files\BassSplit\tools\save-sweep.ps1" -Name seat-new-foams -Note "..."`
4. Compare on all points (the `.csv`, 28-140 Hz, mean level removed), not the printed listing. Known traps and figures:
   `.claude/rules/room-correction.md`. Do at least two runs.

## Before/after foams

Reference: `data\measurements\room\2026-11-28-4-before-foams` (2 loud sweeps, old foams, pop filter off, knob position
not written down). Distortion and buzz: `tools\distort.ps1 -File <wav> -DelayMs <delay from roomfile>` (920 and 923 ms
for those two). Compare only at the same knob position and mic spot. Harmonics relative to the fundamental are not
absolute: this mic may under-read the fundamental by ~20 dB.

## Speaker vs headphone alignment (the number that matters)

1. Mic **at the seat, ear height**; one headphone cup a few cm to a hand-width from it (not worn, not covering the mic).
   The speaker must be the louder of the two at the mic (the run prints it: ~18 dB here; under 6 dB it warns).
2. App in Full mode, clicks at the default level. `& $lab acoustic seat --alternate --count 24`
3. Lab plays 1.5 kHz Hann bursts into the K7; `--alternate` mutes the app over the pipe for every other click (muted =
   headphones only), all in **one** recording, matched-filtered against the source loopback. Each speaker click is
   compared with the headphone clicks around it, which cancels the cheap mic's drifting timeline.
4. Offset = speaker - headphones at the mic = what the listener hears; no distance correction (the cup's few cm add
   <= 0.3 ms). At least three runs, report all of them. Runs agreed within ~0.3 ms, except one 0.6 ms high (+0.8 for
   five clicks, then a step to +0.45, cause not found).

- Not `--toggle-mute` (first half muted, one straight-line fit): off by up to ~0.5 ms, the mic's drift changes speed
  within a run. Do not compare separate runs by absolute time: the K7 loopback timestamp's offset varies by several ms.
- No headphone signal at all (only the speaker half prints) = the cup has moved.
- Bass mode can't be measured this way: 1.5 kHz clicks don't pass the low-pass.
- Restore the mode afterwards (pipe commands are saved to settings).

## Where results go

Recordings `data\measurements\room\`, engine logs `data\measurements\engine\`, index `data\README.md`, conclusions
`data\LOG.md`. All local, git-ignored. Report to the owner in chat: they don't read these files.
