using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using BassSplit.Audio;
using BassSplit.UI;
using Forms = System.Windows.Forms;

namespace BassSplit;

/// <summary>Tray icon, tray menu, hotkey, settings persistence, and the bridge to the audio engine.</summary>
internal sealed class TrayApp
{
    private readonly Forms.NotifyIcon _tray;
    private readonly ContextMenu _menu;
    private readonly MenuItem _bass, _full, _off, _mute, _startup;
    private readonly TextBlock _menuStatus = new() { FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
    private readonly HotkeyWindow _hotkey = new();
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SynchronizationContext _ui;
    private readonly ControlServer _control;
    private MainWindow? _window;
    private readonly ModeToast _toast;
    private PipelineStats? _statsSeen;
    private EngineStatus _status;
    private volatile bool _exiting;

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);

    public TrayApp(bool startHidden)
    {
        _ui = SynchronizationContext.Current ?? new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher);
        Settings = AppSettings.Load();
        Room = new RoomCorrection(this);
        Theme.Apply(Settings.Theme);
        _status = new EngineStatus(EngineState.Starting, "Starting", null, null, null);

        bool needSetup = Settings.Source == null || Settings.Output == null;
        if (needSetup) GuessDevices();

        // Tray menu (WPF, themed)
        _menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        var title = new TextBlock { Text = "BassSplit", FontSize = 13, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        _menuStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        var header = new MenuItem { Header = new StackPanel { Children = { title, _menuStatus } } };
        header.SetResourceReference(FrameworkElement.StyleProperty, "MenuHeader");
        _bass = Item("Bass only", () => SetMode(SplitMode.Bass));
        _full = Item("Full range", () => SetMode(SplitMode.Full));
        _off = Item("Off", () => SetMode(SplitMode.Off));
        _mute = Item("Mute speakers", () => ToggleMute(announce: false));
        _startup = Item("Start with Windows", () => SetStartup(!StartupRegistration.IsEnabled));
        foreach (var o in new object[]
        {
            header, new Separator(), _bass, _full, _off, new Separator(), _mute, new Separator(),
            Item("Open BassSplit", ShowSettings), _startup, new Separator(), Item("Exit", Exit),
        }) _menu.Items.Add(o);

        _tray = new Forms.NotifyIcon { Visible = true };
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) ToggleSettings();
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
            else if (e.Button == Forms.MouseButtons.Middle) ToggleMute(announce: true);
        };

        _hotkey.Pressed += () => { CycleMode(); Announce(muteChanged: false); };
        HotkeyOk = _hotkey.Set(Settings.Hotkey);

        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveNow(); };
        _tickTimer.Tick += (_, _) => RefreshTray();
        _tickTimer.Start();

        // Build every UI object now, while no audio runs, then collect once. The first collection has to
        // trace everything allocated since startup (the whole window) and paused all threads for ~7 ms,
        // more than the 3 ms speaker buffer. Later collections only see short-lived garbage.
        _window = new MainWindow(this);
        _window.Prewarm();
        _toast = new ModeToast();
        _toast.Prewarm();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        Engine = new EngineHost(Settings.LearnedDriftPpm);
        _status = Engine.Status;
        Engine.StatusChanged += s => _ui.Post(_ =>
        {
            if (_exiting) return;
            _status = s;
            if (!ReferenceEquals(s.Stats, _statsSeen)) { _statsSeen = s.Stats; StatsSince = DateTime.Now; } // a new pipeline: its counters start at zero
            RefreshTray();
            StatusUpdated?.Invoke();
        }, null);
        ApplyToEngine(devices: true);
        RefreshTray();

        // Keep the Run entry pointing at this exe if it was enabled from another location.
        if (StartupRegistration.IsEnabled && !StartupRegistration.PointsHere) StartupRegistration.Set(true);

        _control = new ControlServer(HandleCommand, _ui);

        if (!startHidden || needSetup) ShowSettings();
        if (!HotkeyOk && !string.IsNullOrEmpty(Settings.Hotkey))
            _tray.ShowBalloonTip(4000, "BassSplit", $"Shortcut {Settings.Hotkey} is used by another app. Pick another in BassSplit.", Forms.ToolTipIcon.Warning);
    }

    public AppSettings Settings { get; }
    public EngineHost Engine { get; }
    public RoomCorrection Room { get; }
    public EngineStatus Status => _status;
    public bool HotkeyOk { get; private set; }
    public event Action? StatusUpdated;
    /// <summary>When the running pipeline started, i.e. since when its dropout counters have been counting.</summary>
    public DateTime StatsSince { get; private set; } = DateTime.Now;

    public void ToggleMute(bool announce)
    {
        Settings.Mute = !Settings.Mute;
        Changed();
        if (announce) Announce(muteChanged: true);
    }

    /// <summary>Pop-up above the tray for a change made without the window (shortcut, middle-click on the tray icon).</summary>
    private void Announce(bool muteChanged)
    {
        if (!Settings.ShowModePopup) return;
        if (_window is { IsVisible: true } w && w.WindowState != WindowState.Minimized) return; // the window already shows it
        _toast.Announce(Settings.Mode, Settings.Mute, Settings.CrossoverHz, muteChanged);
    }

    private static MenuItem Item(string text, Action click)
    {
        var m = new MenuItem { Header = text };
        m.Click += (_, _) => click();
        return m;
    }

    private void GuessDevices()
    {
        var all = DeviceCatalog.ListRender();
        var (def, _) = DeviceCatalog.Guess();
        static bool IsRealtek(DeviceRef d) => d.Display.Contains("Realtek", StringComparison.OrdinalIgnoreCase);
        Settings.Source ??= all.FirstOrDefault(d => d.Display.Contains("K7", StringComparison.OrdinalIgnoreCase))
            ?? (def != null && !IsRealtek(def) ? def : null);
        Settings.Output ??= all.FirstOrDefault(d => d.Id != Settings.Source?.Id && IsRealtek(d));
    }

    public void SetMode(SplitMode m)
    {
        if (m != SplitMode.Off) Settings.LastActiveMode = m;
        Settings.Mode = m;
        Changed();
    }

    /// <summary>Hotkey: Bass -> Full -> Off -> Bass.</summary>
    public void CycleMode() => SetMode(Settings.Mode switch
    {
        SplitMode.Bass => SplitMode.Full,
        SplitMode.Full => SplitMode.Off,
        _ => SplitMode.Bass,
    });

    /// <summary>Call after any settings change. Applies to the engine at once and saves shortly after.</summary>
    public void Changed(bool devices = false)
    {
        Settings.Sanitized();
        ApplyToEngine(devices);
        RefreshTray();
        _saveTimer.Stop();
        _saveTimer.Start();
        StatusUpdated?.Invoke();
    }

    public bool TrySetHotkey(string combo)
    {
        if (_hotkey.Set(combo)) { Settings.Hotkey = combo; HotkeyOk = true; Changed(); return true; }
        HotkeyOk = _hotkey.Set(Settings.Hotkey); // restore the previous one
        return false;
    }

    /// <summary>While the shortcut field records, the current shortcut must not fire (it would swallow the keys).</summary>
    public void SuspendHotkey() => _hotkey.Set("");
    public void ResumeHotkey() => HotkeyOk = _hotkey.Set(Settings.Hotkey);

    private void ApplyToEngine(bool devices)
    {
        var p = Engine.Params;
        p.CrossoverHz = Settings.CrossoverHz;
        p.GainDb = Settings.GainDb;
        p.Mute = Settings.Mute;
        p.MonoSum = Settings.MonoSum;
        p.AlignDelayMs = Settings.AlignDelayMs;
        if (!Room.Measuring) Room.PushEq();
        Engine.ExclusiveOutput = Settings.ExclusiveOutput;
        Engine.RelayEnabled = Settings.KeepDiscordOffSpeakers;
        Engine.SetMode(Settings.Mode);
        if (devices) Engine.SetDevices(Settings.Source, Settings.Output);
    }

    private void SaveNow()
    {
        Settings.LearnedDriftPpm = Engine.LearnedDriftPpm;
        try { Settings.Save(); } catch { /* disk full / locked: next change retries */ }
    }

    public void SetStartup(bool on)
    {
        try { StartupRegistration.Set(on); }
        catch (Exception ex) { _tray.ShowBalloonTip(4000, "BassSplit", "Couldn't change startup: " + ex.Message, Forms.ToolTipIcon.Warning); }
        StatusUpdated?.Invoke();
    }

    public string ShortStatus()
    {
        var m = Settings.Mode;
        if (m == SplitMode.Off) return "Off";
        string mode = m == SplitMode.Bass ? $"Bass {Settings.CrossoverHz:F0} Hz" : "Full range";
        if (Settings.Mute) mode += ", muted";
        return _status.State switch
        {
            EngineState.Running when _status.Stats is { } st => $"{mode} · {MainWindow.SpeakerPathMs(st, Settings):F0} ms",
            EngineState.Running => mode,
            EngineState.Starting => $"{mode} · starting",
            _ => $"{mode} · {_status.Message}",
        };
    }

    private void RefreshTray()
    {
        if (_exiting) return;
        bool problem = Settings.Mode != SplitMode.Off && _status.State is EngineState.Waiting or EngineState.Error;
        _tray.Icon = TrayIcons.Get(Settings.Mode, Settings.Mute, problem);
        string tip = "BassSplit: " + ShortStatus();
        _tray.Text = tip.Length > 127 ? tip[..127] : tip;
    }

    private void ShowMenu()
    {
        _menuStatus.Text = ShortStatus();
        _bass.IsChecked = Settings.Mode == SplitMode.Bass;
        _full.IsChecked = Settings.Mode == SplitMode.Full;
        _off.IsChecked = Settings.Mode == SplitMode.Off;
        _mute.IsChecked = Settings.Mute;
        _mute.InputGestureText = "Middle-click";
        _startup.IsChecked = StartupRegistration.IsEnabled;
        _bass.InputGestureText = HotkeyOk && Settings.Hotkey.Length > 0 && Settings.Mode == SplitMode.Off ? Settings.Hotkey : "";
        _full.InputGestureText = HotkeyOk && Settings.Hotkey.Length > 0 && Settings.Mode == SplitMode.Bass ? Settings.Hotkey : "";
        _off.InputGestureText = HotkeyOk && Settings.Hotkey.Length > 0 && Settings.Mode == SplitMode.Full ? Settings.Hotkey : "";
        _menu.IsOpen = true;
        // A tray menu only closes on an outside click if its window is in the foreground.
        if (PresentationSource.FromVisual(_menu) is HwndSource src) SetForegroundWindow(src.Handle);
    }

    private MainWindow Window => _window ??= new MainWindow(this);

    public void ShowSettings() => Window.ShowWindow();

    private void ToggleSettings()
    {
        var w = Window;
        if (w.IsVisible && w.WindowState != WindowState.Minimized && (w.IsActive || w.JustDeactivated)) w.HideWindow();
        else w.ShowWindow();
    }

    /// <summary>Control pipe commands (run on the UI thread).</summary>
    private string HandleCommand(string line)
    {
        var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "error empty";
        string arg = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : "";
        switch (parts[0].ToLowerInvariant())
        {
            case "status":
            {
                var st = _status.Stats;
                return JsonSerializer.Serialize(new
                {
                    state = _status.State.ToString(), message = _status.Message,
                    mode = Settings.Mode.ToString(), Settings.CrossoverHz, Settings.GainDb, Settings.Mute, Settings.MonoSum, Settings.AlignDelayMs,
                    roomEq = new { enabled = Settings.RoomEqEnabled, bands = Settings.RoomEq },
                    source = _status.SourceName, output = _status.OutputName,
                    engineGc = new { gen0 = Engine.EngineGc.Gen0, gen1 = Engine.EngineGc.Gen1, gen2 = Engine.EngineGc.Gen2, pauseMs = Engine.EngineGcPauseMs, lastPauseMs = Engine.EngineLastGcPauseMs, allocatedKb = Engine.EngineAllocBytes / 1024 },
                    relay = new { enabled = Settings.KeepDiscordOffSpeakers, state = Engine.RelayState.ToString(), message = Engine.RelayMessage, extraLatencyMs = Engine.RelayExtraLatencyMs, muted = Engine.RelayMuted, glitches = Engine.RelayGlitches, inPeak = Engine.RelayInPeak, outPeak = Engine.RelayOutPeak },
                    gc = new { gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2), pauseMs = GC.GetTotalPauseDuration().TotalMilliseconds, lastPauseMs = GC.GetGCMemoryInfo(GCKind.Any).PauseDurations.ToArray().Sum(t => t.TotalMilliseconds) },
                    stats = st == null ? null : new
                    {
                        st.Playing, st.LevelMs, st.TargetLevelMs, st.RenderBufferMs, st.RenderStreamLatencyMs,
                        st.ResamplerDelayMs, st.EstimatedLatencyMs, st.DriftPpm, st.CorrectionPpm, st.Underruns,
                        st.OutputGlitches, st.IdleResumes, st.Resyncs, st.Discontinuities, st.SourceFormat, st.OutputFormat,
                        st.CapturePacketMs, st.RenderPeriodMs, st.DelayMs, st.OutputExclusive, st.MarginMs, st.MaxPacketGapMs,
                    },
                });
            }
            case "show": ShowSettings(); return "ok";
            case "hide": _window?.HideWindow(); return "ok";
            case "page":
                // 0 = the panel, 1 = settings, 2 = diagnostics, 3 = room correction
                if (int.TryParse(arg, out var page) && page is >= 0 and <= 3) { ShowSettings(); Window.SelectPage(page); return "ok"; }
                return "error page <0-3>";
            case "report": return Window.Report().TrimEnd().Replace("\r\n", " | ").Replace("\n", " | "); // what "Copy diagnostics" copies
            case "resize": // test hook: drag the Settings page's top or bottom edge by <dy> DIPs (down = positive)
            {
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (a.Length == 2 && a[0] is "top" or "bottom" && double.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var dy))
                    return Window.TestResize(a[0] == "bottom", dy);
                return "error resize top|bottom <dy>";
            }
            case "scroll": // test hook: scroll the Settings page, 0 = top .. 1 = bottom
                if (double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var frac)) { Window.ScrollSettings(frac); return "ok"; }
                return "error scroll <0-1>";
            case "notice": // test hook: show a text in the warning banners until "notice" with no text
                Window.TestNotice(parts.Length > 1 ? parts[1].Trim() : ""); return "ok";
            case "theme":
                Settings.Theme = arg switch { "light" => "Light", "system" => "System", _ => "Dark" };
                Theme.Apply(Settings.Theme); Changed(); return "ok " + Settings.Theme;
            case "menu": ShowMenu(); return "ok";
            case "closemenu": _menu.IsOpen = false; return "ok";
            case "relaydump": Engine.RequestRelayDump(); return "ok (files in %TEMP% if BASSSPLIT_RELAY_DEBUG=1)";
            case "gc":
            {
                // Diagnostic: time one induced gen0 collection (what a natural one costs the audio threads).
                var t = GC.GetTotalPauseDuration();
                GC.Collect(0, GCCollectionMode.Forced, blocking: true);
                return $"ok gen0 pause {(GC.GetTotalPauseDuration() - t).TotalMilliseconds:F2} ms";
            }
            case "events": return string.Join(" | ", Engine.History.Concat(_status.Stats?.Events ?? Array.Empty<string>()).OrderBy(x => x));
            case "hotkey": CycleMode(); Announce(muteChanged: false); return "ok " + Settings.Mode; // what the global shortcut does
            case "midclick": ToggleMute(announce: true); return "ok " + (Settings.Mute ? "muted" : "unmuted"); // middle-click on the tray icon
            case "popup": Settings.ShowModePopup = arg != "off"; Changed(); return "ok " + (Settings.ShowModePopup ? "on" : "off");
            case "exit": _ui.Post(_ => Exit(), null); return "ok";
            case "mode":
                if (arg == "cycle") { CycleMode(); return "ok " + Settings.Mode; }
                if (Enum.TryParse<SplitMode>(arg, true, out var m)) { SetMode(m); return "ok " + m; }
                return "error mode bass|full|off|cycle";
            case "mute":
                Settings.Mute = arg switch { "on" => true, "off" => false, _ => !Settings.Mute };
                Changed(); return "ok " + (Settings.Mute ? "on" : "off");
            case "gain":
                if (double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var g)) { Settings.GainDb = g; Changed(); return $"ok {Settings.GainDb}"; }
                return "error gain <dB>";
            case "fc":
                if (double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) { Settings.CrossoverHz = f; Changed(); return $"ok {Settings.CrossoverHz}"; }
                return "error fc <Hz>";
            case "exclusive":
                Settings.ExclusiveOutput = arg != "off"; Changed(); return "ok " + (Settings.ExclusiveOutput ? "on" : "off");
            case "delay":
                if (double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var dl)) { Settings.AlignDelayMs = dl; Changed(); return $"ok {Settings.AlignDelayMs}"; }
                return "error delay <ms>";
            case "discord":
                Settings.KeepDiscordOffSpeakers = arg != "off"; Changed(); return "ok " + (Settings.KeepDiscordOffSpeakers ? "on" : "off");
            case "mono":
                Settings.MonoSum = arg != "off"; Changed(); return "ok " + (Settings.MonoSum ? "on" : "off");
            case "room":
                // room            status JSON (measuring, progress, message, bands, curve summary)
                // room measure    measure with the EQ off and replace the bands with a fresh fit (~11 s; poll "room")
                // room verify     measure with the EQ on, keep the bands (how well the correction works)
                // room curve      the stored curve as "Hz dB valid" lines
                // room forget     drop the stored measurement (keeps the bands)
                // room mic <name> pick the microphone (part of its name, or "default")
                if (arg is "measure" or "verify")
                {
                    if (Room.Measuring) return "error already measuring";
                    _ = Room.MeasureAsync(verify: arg == "verify");
                    return "ok started";
                }
                if (arg.StartsWith("mic"))
                {
                    // room mic <part of the name> | room mic default
                    string want = arg.Length > 3 ? arg[3..].Trim() : "";
                    if (want is "" or "default") { Settings.Mic = null; Changed(); return "ok default"; }
                    var mic = DeviceCatalog.ListCapture().FirstOrDefault(d => d.Display.Contains(want, StringComparison.OrdinalIgnoreCase));
                    if (mic == null) return "error no such microphone";
                    Settings.Mic = mic; Changed(); return "ok " + mic.Display;
                }
                if (arg == "forget") { Settings.RoomMeasurement = null; Changed(); return "ok"; }
                if (arg == "curve")
                {
                    var c = Settings.RoomMeasurement;
                    if (c == null) return "error no measurement";
                    return string.Join(" | ", c.Hz.Select((hz, i) => FormattableString.Invariant($"{hz:F1} {c.Db[i]:F1} {(c.Valid[i] ? 1 : 0)}")));
                }
                return JsonSerializer.Serialize(new
                {
                    measuring = Room.Measuring, progress = Room.Progress, message = Room.Message, problem = Room.MessageIsProblem,
                    enabled = Settings.RoomEqEnabled, bands = Settings.RoomEq, residualPeakDb = Room.ResidualPeakDb, residualBeforeDb = Room.ResidualBeforeDb,
                    measurement = Settings.RoomMeasurement is { } rm ? new { rm.When, rm.Mic, rm.SnrDb, rm.Mode, rm.CrossoverHz, points = rm.Hz.Length } : null,
                });
            case "eq":
            {
                // eq on|off | eq clear | eq auto (re-fit to the stored measurement) | eq add <Hz> <dB> <Q> | eq set <n> <Hz> <dB> <Q> | eq del <n>
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                double D(int i) => double.Parse(a[i], NumberStyles.Float, CultureInfo.InvariantCulture);
                switch (a.Length > 0 ? a[0] : "")
                {
                    case "on": Settings.RoomEqEnabled = true; break;
                    case "off": Settings.RoomEqEnabled = false; break;
                    case "clear": Settings.RoomEq.Clear(); break;
                    case "auto": if (!Room.Suggest()) return "error no measurement"; break;
                    case "add" when a.Length == 4 && Settings.RoomEq.Count < PeakingEq.MaxBands: Settings.RoomEq.Add(new EqBand(D(1), D(2), D(3))); break;
                    case "set" when a.Length == 5 && int.TryParse(a[1], out var n) && n >= 1 && n <= Settings.RoomEq.Count:
                        Settings.RoomEq[n - 1].Hz = D(2); Settings.RoomEq[n - 1].Db = D(3); Settings.RoomEq[n - 1].Q = D(4); break;
                    case "del" when a.Length == 2 && int.TryParse(a[1], out var k) && k >= 1 && k <= Settings.RoomEq.Count: Settings.RoomEq.RemoveAt(k - 1); break;
                    default: return "error eq on|off|clear|auto|add <Hz> <dB> <Q>|set <n> <Hz> <dB> <Q>|del <n>";
                }
                Changed();
                return "ok " + (Settings.RoomEqEnabled ? "on" : "off") + " " + string.Join(", ", Settings.RoomEq);
            }
            default: return "error unknown command";
        }
    }

    public void Exit()
    {
        if (_exiting) return;
        if (_window is { IsVisible: true }) _window.HideWindow(); // remembers its position
        // Order matters: stop callbacks first, then the engine (its final status post is ignored),
        // and only then the tray icon.
        _exiting = true;
        _control.Dispose();
        _tickTimer.Stop();
        _saveTimer.Stop();
        _menu.IsOpen = false;
        if (_window != null) { _window.AllowClose = true; _window.Close(); }
        _toast.Close();
        SaveNow();
        Engine.Dispose();
        _hotkey.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        Application.Current.Shutdown();
    }
}
