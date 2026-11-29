---
paths:
  - "src/BassSplit.Core/**/*.cs"
  - "src/BassSplit/{EngineHost,Program}.cs"
---

# Two processes: UI and engine (do not merge them back)

- A .NET garbage collection pauses **every** managed thread in its process. Measured with the engine in the WPF
  process: UI collections took 3-7 ms (tab switches, theme change, the first collection after startup), longer than
  the 3 ms exclusive speaker buffer, and each one dropped a buffer (`output glitch` events).
- So the app starts `BassSplit.exe --engine <link> <parentPid> <driftPpm>` (same exe) and talks to it only through
  `EngineLink` shared memory. `EngineServer`'s 10 ms loop allocates nothing unless text changed. The UI may allocate
  freely.
- **Nothing that runs periodically in the engine process may allocate**, however little. .NET sizes the youngest GC
  generation from the CPU cache: 48 MB on this 7800X3D. Garbage piles up to that, then one collection walks all of
  it: ~5 ms here. The first Discord relay allocated 20-45 KB/s in once-a-second checks (NAudio session lists,
  process lists, strings) and dropped one speaker buffer every ~19 min (5 `output glitch` events in 3.5 h, each at a
  new gen0 count; working set grew to 183 MB).
- Check with the status JSON: `engineGc.allocatedKb` must stay flat in every steady state (option off, Discord
  closed, relay running) and gen0 must not climb. Starting/stopping/switching the pipeline or relay may allocate.
- Safety net: `EngineHost` starts the engine with `DOTNET_GCgen0size` / `DOTNET_GCgen0MaxBudget` = 1 MB, so a
  collection that does happen takes 0.15-0.3 ms (measured) instead of 5. Not a licence to allocate.
- `Program.Main` handles `--engine` before touching any WPF type (keeps the engine process small).
- `EngineHost` restarts the engine 1 s after it exits, or if its heartbeat stalls > 3 s. A kill-on-close job object
  and a parent-process check make the engine exit when the UI dies. Parameters reach the engine within 10 ms (they
  are smoothed there anyway).
- The UI prewarms its window and collects once before starting the engine, so its own startup is quiet.
- After UI or engine changes: `tools\ui-stress.ps1` with music playing must end with `glitches=0`.
