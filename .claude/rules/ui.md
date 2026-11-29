---
paths:
  - "src/BassSplit/UI/**"
  - "src/BassSplit/Themes/**"
  - "src/BassSplit/{TrayApp,TrayIcons,Hotkey,AppSettings}.cs"
  - "tools/{ui-stress,make-icon}.ps1"
---

# UI notes

- WPF, custom chrome: borderless layered window (`AllowsTransparency`) with 11 px rounded corners and a 16 px
  transparent margin for the shadow (`ShadowMargin` in code must match `Outer.Margin`). Win10 has no native rounded
  corners, which is why it is layered. No `WindowChrome`: the title bar drags with `DragMove`.
- Layout (owner's pick "A, compact panel", 2026-11-28): three pages in one window, sorted by how often they are used.
  **Panel** = status line, mode, volume (+ meter), crossover, warning banner, Discord line. **The panel keeps one
  height in every mode**: the crossover row stays in place and is dimmed and inert outside Bass only mode
  (`EnableCrossover`). It folded away at first and the owner disliked the panel changing size on a mode switch; a size
  change when opening Settings is fine with them.
  **Settings** (gear) = devices, exclusive, Discord, speaker delay, mono bass, startup, shortcut, appearance; scrolls.
  It opens only about 110 taller than the panel (460 vs 350), so a row is cut off at the bottom and the scroll bar
  shows: the owner disliked the first version's jump to 600 and wants the cut-off row as the hint that there is more.
  On this page only, the top and bottom edges can be dragged to resize (`GripTop`/`GripBottom`, saved as
  `SettingsHeight`); the top edge resizes in place, the bottom edge moves the window along with the height because the
  frame is anchored at the canvas bottom. **Diagnostics** (from Settings, or a click on the latency figure) = graph,
  four rows, Copy diagnostics. It always opens on the panel; back arrow, Esc or the mouse's back button go back. Keep
  everyday things on the panel and set-once things behind the gear.
- **The window is a fixed see-through canvas** (452 DIP wide, as tall as the work area) and the visible frame sits at
  its bottom (`Outer` is bottom-aligned). Page changes animate the frame's height inside the canvas through `Reveal`
  (reports an animated height, lays its child out at natural height). Do not go back to `SizeToContent`: resizing a
  layered window flickers, and the panel must grow upward with its bottom edge fixed above the tray. See-through
  pixels pass clicks through (checked with `WindowFromPoint`).
- Position is remembered by the frame's **left and bottom** edge (`PanelLeft`/`PanelBottom`), never the top: a top-edge
  position moved the panel whenever its height changed (it once left the window 109 units off). `KeepOnScreen` moves the
  window down while a tall page would stick out above the screen (`_nudge`), and back afterwards.
- Mouse wheel: nudges the two sliders on the panel. On the Settings page it only ever scrolls (the page handles
  `PreviewMouseWheel`), so a wheel tick can't change the delay or switch a focused device picker.
- Theme: `Dark.xaml` / `Light.xaml` hold only brushes; everything uses `DynamicResource`, `Theme.Apply` swaps the
  palette live ("System" follows Windows). Never give a style the same key as a brush (a `Divider` clash crashed it).
- Hover/press feedback animates overlay opacity, never a shared brush. Meter and status pulse run at 30 fps and only
  redraw while something moves (open window ~0.06 % CPU with music playing; hidden ~0.005 %).
- The tray menu is a WPF `ContextMenu`; `SetForegroundWindow` on its popup makes outside clicks close it.
- Tray icon: left-click opens/closes the window, right-click the menu, middle-click mutes/unmutes the speakers. Icons:
  teal falling bars = Bass, amber level bars = Full, grey = Off, red slash = muted, yellow dot = waiting.
- `ModeToast`: when the mode or mute changes without the window open (global shortcut, tray middle-click), a small pop-up
  above the tray names the new state for 1.5 s. It never activates and is click-through (`WS_EX_NOACTIVATE |
  WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW`) and is skipped while the window is visible. No switch in the UI any more
  (`ShowModePopup` in settings.json, or `app "popup off"`).
- Speaker-path figure (status line, graph, tray): `MainWindow.SpeakerPathMs`. Live estimate while audio plays; while idle
  the ring is empty and the live estimate reads ~6 ms, so it shows the settled value instead.
- Volume slider: mark at 0 dB, double-click returns to 0 dB. Dropouts are shown "since" the pipeline's start
  (`TrayApp.StatsSince`). "Copy diagnostics" = `MainWindow.Report()`: every figure (also the ones no longer shown on
  screen), settings, relay, the engine's collection/allocation counters and the event log.
- Removed on purpose, owner knows: the minimize button, the "Show mode changes" switch, the big latency number, the
  meter's own row, the note under the crossover.
- Event-log lines start with `EventStamp` ("yyyy-MM-dd HH:mm:ss.fff", 23 chars): the logs are merged by plain text sort,
  which went wrong across midnight when the stamp was time-only.
- **Source files are UTF-8 without BOM and contain non-ASCII characters** (MDL2 icon glyphs, "·", "–"). Never rewrite one
  with Windows PowerShell's `Get-Content`/`Set-Content`: it reads them as ANSI and saves mojibake. Use the Edit tool,
  `sed`, or .NET `ReadAllText/WriteAllText` with an explicit UTF-8 encoding.
- Display: 125 % scaling (panel 420 DIP wide). UI process 115 MB hidden, 170-290 MB after the window was opened.
