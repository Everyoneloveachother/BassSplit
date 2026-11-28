using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.UI;

/// <summary>A render device as shown in the pickers.</summary>
public sealed class DeviceItem
{
    public DeviceItem(DeviceRef r, bool missing)
    {
        Ref = r;
        Missing = missing;
        string iface = Regex.Replace(r.InterfaceName ?? "", @"^\d+-\s*", "");
        Title = iface.Length > 0 ? iface : r.EndpointName;
        Subtitle = missing ? "not connected" : iface.Length > 0 ? r.EndpointName : "";
    }

    public DeviceRef Ref { get; }
    public bool Missing { get; }
    public string Title { get; }
    public string Subtitle { get; }
}

/// <summary>
/// The panel above the tray. Three pages: the panel itself (status, mode, volume: what gets used every day),
/// Settings (everything that is set once, behind the gear) and Diagnostics (from Settings, or a click on the
/// latency figure).
/// </summary>
public partial class MainWindow : Window
{
    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };
    private const double ShadowMargin = 16;   // see-through border around the frame, must match Outer.Margin
    private const double TitleHeight = 40;    // must match the title bar row
    private const double MaxFrameHeight = 600; // cap for the Room correction page (it scrolls inside)
    // Settings opens only a little taller than the panel (about 350), with a row cut off at the bottom and the
    // scroll bar showing, so it is plain that there is more: the owner disliked the big jump to 600. Its top and
    // bottom edges can be dragged to taste (AppSettings.SettingsHeight).
    private const double SettingsFrameDefault = 460, SettingsFrameMin = 300;
    private const int PanelPage = 0, SettingsPage = 1, DiagnosticsPage = 2, RoomPage = 3;

    private readonly TrayApp _app;
    private readonly SlidingSelector _mode, _theme;
    private readonly LevelMeter _meter = new() { BarHeight = 3, Gap = 2, Height = 8 };
    private readonly Sparkline _spark = new(120);
    private readonly FrameworkElement[] _pages;
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Dictionary<string, TextBlock> _stats = new();
    private readonly Storyboard _halo;
    private bool _loading, _recording, _rendering, _haloRunning;
    private readonly DispatcherTimer _meterTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly System.Diagnostics.Stopwatch _frameClock = new();
    private double _limitHold;
    private int _tick;
    private DateTime _deactivatedAt;
    private int _page, _diagnosticsFrom, _navToken;
    private string _defaultNote = "", _pairNote = "";

    internal bool AllowClose { get; set; }

    internal MainWindow(TrayApp app)
    {
        _app = app;
        InitializeComponent();
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/BassSplit;component/Assets/BassSplit.ico"));

        _mode = new SlidingSelector(SlidingSelector.Look.Pill, new[] { "Bass only", "Full range", "Off" }, new[] { false, false, true });
        ModeHost.Child = _mode;
        _mode.SelectionChanged += i => _app.SetMode((SplitMode)i);

        _pages = new FrameworkElement[] { PageMain, PageSettings, PageDiagnostics, PageRoom };

        _theme = new SlidingSelector(SlidingSelector.Look.PillSmall, new[] { "Dark", "Light", "System" });
        ThemeHost.Child = _theme;
        _theme.SelectionChanged += i =>
        {
            _app.Settings.Theme = i switch { 1 => "Light", 2 => "System", _ => "Dark" };
            Theme.Apply(_app.Settings.Theme);
            _app.Changed();
        };

        MeterHost.Child = _meter;
        SparkHost.Child = _spark;
        BuildStats();

        _meterTimer.Tick += OnFrame;
        _halo = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(_halo, 30);
        var grow = new DoubleAnimation(1, 2.4, TimeSpan.FromSeconds(1.6)) { EasingFunction = Ease };
        Storyboard.SetTarget(grow, StatusHalo);
        Storyboard.SetTargetProperty(grow, new PropertyPath("RenderTransform.ScaleX"));
        var growY = grow.Clone();
        Storyboard.SetTargetProperty(growY, new PropertyPath("RenderTransform.ScaleY"));
        var fade = new DoubleAnimation(0.45, 0, TimeSpan.FromSeconds(1.6)) { EasingFunction = Ease };
        Storyboard.SetTarget(fade, StatusHalo);
        Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));
        _halo.Children.Add(grow);
        _halo.Children.Add(growY);
        _halo.Children.Add(fade);
        _halo.Duration = TimeSpan.FromSeconds(2.4);

        // Controls -> settings
        GainSlider.ValueChanged += (_, e) => { GainValue.Text = GainText(e.NewValue); if (!_loading) { _app.Settings.GainDb = e.NewValue; _app.Changed(); } };
        CrossoverSlider.ValueChanged += (_, e) => { CrossoverValue.Text = $"{e.NewValue:F0} Hz"; if (!_loading) { _app.Settings.CrossoverHz = e.NewValue; _app.Changed(); } UpdateNotes(); };
        DelaySlider.ValueChanged += (_, e) => { DelayValue.Text = $"{e.NewValue:F1} ms"; if (!_loading) { _app.Settings.AlignDelayMs = e.NewValue; _app.Changed(); } UpdateNotes(); };
        // The wheel nudges the sliders on the panel. Not the delay slider: it sits on the scrolling Settings
        // page, where the wheel must scroll and never change a value in passing.
        foreach (var s in new[] { GainSlider, CrossoverSlider }) s.PreviewMouseWheel += SliderWheel;
        GainSlider.MouseDoubleClick += (_, e) => { GainSlider.Value = 0; e.Handled = true; }; // back to unity
        MuteButton.Click += (_, _) => { _app.Settings.Mute = !_app.Settings.Mute; _app.Changed(); };
        MonoToggle.Click += (_, _) => { _app.Settings.MonoSum = MonoToggle.IsChecked == true; _app.Changed(); };
        ExclusiveToggle.Click += (_, _) => { _app.Settings.ExclusiveOutput = ExclusiveToggle.IsChecked == true; _app.Changed(); };
        DiscordToggle.Click += (_, _) => { _app.Settings.KeepDiscordOffSpeakers = DiscordToggle.IsChecked == true; _app.Changed(); RefreshRelay(); };
        StartupToggle.Click += (_, _) => { _app.SetStartup(StartupToggle.IsChecked == true); StartupToggle.IsChecked = StartupRegistration.IsEnabled; };
        SourceCombo.SelectionChanged += (_, _) => DevicePicked();
        OutputCombo.SelectionChanged += (_, _) => DevicePicked();
        SourceCombo.PreviewMouseLeftButtonDown += (_, _) => { if (!SourceCombo.IsDropDownOpen) LoadDevices(); };
        OutputCombo.PreviewMouseLeftButtonDown += (_, _) => { if (!OutputCombo.IsDropDownOpen) LoadDevices(); };
        CopyButton.Click += (_, _) => CopyDiagnostics();

        HotkeyBox.MouseLeftButtonDown += (_, e) => { StartRecording(); e.Handled = true; };
        HotkeyBox.PreviewKeyDown += HotkeyKey;
        HotkeyBox.LostKeyboardFocus += (_, _) => StopRecording();
        HotkeyBox.GotKeyboardFocus += (_, _) => { if (!_recording) HotkeyBox.SetResourceReference(Border.BorderBrushProperty, "Accent"); };

        // Pages
        SettingsButton.Click += (_, _) => Navigate(SettingsPage);
        DiagnosticsButton.Click += (_, _) => Navigate(DiagnosticsPage);
        RoomButton.Click += (_, _) => Navigate(RoomPage);
        InitRoom(); // MainWindow.Room.cs
        LatencyButton.Click += (_, _) => Navigate(DiagnosticsPage);
        BackButton.Click += (_, _) => Back();
        CloseButton.Click += (_, _) => HideWindow();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _recording) return;
            if (_page != PanelPage) Back(); else HideWindow();
            e.Handled = true;
        };
        PreviewMouseDown += (_, e) => { if (e.ChangedButton == MouseButton.XButton1 && _page != PanelPage) { Back(); e.Handled = true; } };
        // On the Settings page the wheel scrolls the page, whatever is under the pointer: a focused device
        // picker would otherwise switch device on a wheel tick.
        PageSettings.PreviewMouseWheel += (_, e) =>
        {
            if (SourceCombo.IsDropDownOpen || OutputCombo.IsDropDownOpen) return; // the open list scrolls itself
            PageSettings.ScrollToVerticalOffset(PageSettings.VerticalOffset - e.Delta * 0.5);
            e.Handled = true;
        };
        TitleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); } catch (InvalidOperationException) { }
            _nudge = 0; // wherever it was dropped is where the user wants it
        };
        InitGrips();
        Deactivated += (_, _) => _deactivatedAt = DateTime.UtcNow;

        _statsTimer.Tick += (_, _) => RefreshStatus();
        IsVisibleChanged += (_, _) => OnVisibility();
        VersionText.Text = $"BassSplit {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}  ·  {AppSettings.FilePath.Replace(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%")}";

        _app.StatusUpdated += OnAppChanged;
        Outer.RenderTransform = _outerShift;
        // Keep the content inside the rounded frame (corner hover fills, page edges).
        Root.SizeChanged += (_, _) => Root.Clip = new RectangleGeometry(new Rect(0, 0, Root.ActualWidth, Root.ActualHeight), 10, 10);
        Theme.Changed += ApplyShadow;
        ApplyShadow();
        SizeCanvas();
        LoadAll();
    }

    private readonly TranslateTransform _outerShift = new();
    private bool _hiding;
    private double _nudge; // how far the window is moved down right now so a tall page stays on screen

    private void ApplyShadow()
    {
        WindowShadow.Opacity = Theme.IsDark ? 0.55 : 0.2;
        WindowShadow.BlurRadius = Theme.IsDark ? 24 : 20;
    }

    // ---------- show / hide / place ----------

    /// <summary>True if the window was just deactivated by the click on the tray icon itself.</summary>
    internal bool JustDeactivated => (DateTime.UtcNow - _deactivatedAt).TotalMilliseconds < 400;

    internal void ShowWindow()
    {
        if (_hiding)
        {
            _hiding = false;
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            _outerShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)) { EasingFunction = Ease });
        }
        else if (!IsVisible)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            SizeCanvas();
            Place();
            Show();
            UpdateLayout();
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            _outerShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = Ease });
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void HideWindow()
    {
        if (!IsVisible || _hiding) return;
        RememberPosition();
        StopRecording();
        _hiding = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(130));
        fade.Completed += (_, _) =>
        {
            if (!_hiding) return;
            _hiding = false;
            Hide();
            Navigate(PanelPage, animate: false); // it always opens on the panel
        };
        BeginAnimation(OpacityProperty, fade);
        _outerShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, TimeSpan.FromMilliseconds(130)));
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowClose) { e.Cancel = true; HideWindow(); return; }
        _app.StatusUpdated -= OnAppChanged;
        base.OnClosing(e);
    }

    /// <summary>The see-through canvas: as tall as the work area, so the Settings page can be stretched as far as the screen allows.</summary>
    private void SizeCanvas()
    {
        double h = SystemParameters.WorkArea.Height;
        if (Math.Abs(Height - h) > 0.5) Height = h;
        ApplySettingsHeight();
        PageRoom.MaxHeight = Math.Min(MaxFrameHeight, MaxFrame) - TitleHeight - 2;
    }

    /// <summary>Tallest frame the canvas can hold.</summary>
    private double MaxFrame => Height - 2 * ShadowMargin;

    /// <summary>Frame height on the Settings page: the user's, or the default, within what fits.</summary>
    private double SettingsFrame => Math.Clamp(_app.Settings.SettingsHeight ?? SettingsFrameDefault, SettingsFrameMin, Math.Max(SettingsFrameMin, MaxFrame));

    private void ApplySettingsHeight() => PageSettings.MaxHeight = SettingsFrame - TitleHeight - 2;

    private (double Left, double Top) DefaultPosition()
    {
        var wa = SystemParameters.WorkArea;
        // The window includes the see-through shadow margin; keep the visible frame 12 px from the work area edge.
        return (wa.Right - Width + ShadowMargin - 12, wa.Bottom - Height + ShadowMargin - 12);
    }

    private void Place()
    {
        var s = _app.Settings;
        var (l, t) = DefaultPosition();
        if (s.PanelLeft is double pl && s.PanelBottom is double pb)
        {
            double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
            double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
            // Only if the whole panel (in its tallest everyday state, about 330 high) is on a screen.
            if (pl > vl - 40 && pl + Width - 2 * ShadowMargin < vr + 40 && pb - 330 > vt - 20 && pb < vb + 40)
            {
                l = pl - ShadowMargin;
                t = pb + ShadowMargin - Height;
            }
        }
        _nudge = 0;
        Left = l;
        Top = t;
    }

    private void RememberPosition()
    {
        if (!IsVisible || WindowState != WindowState.Normal) return;
        var (dl, dt) = DefaultPosition();
        double top = Top - _nudge;
        bool moved = Math.Abs(Left - dl) > 2 || Math.Abs(top - dt) > 2;
        _app.Settings.PanelLeft = moved ? Left + ShadowMargin : null;
        _app.Settings.PanelBottom = moved ? top + Height - ShadowMargin : null;
        _app.Changed();
    }

    /// <summary>
    /// The panel grows upward from its bottom edge. If it was dragged near the top of a screen, a taller page
    /// would stick out above it: move the window down for as long as that page shows.
    /// </summary>
    private void KeepOnScreen(double frameHeight)
    {
        if (!IsVisible) return;
        double top = Top - _nudge + Height - ShadowMargin - frameHeight; // where the frame's top edge wants to be
        double limit;
        try
        {
            var area = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
            limit = area.Top / VisualTreeHelper.GetDpi(this).DpiScaleY + 8;
        }
        catch { return; }
        double nudge = top < limit ? limit - top : 0;
        if (Math.Abs(nudge - _nudge) < 0.5) return;
        Top += nudge - _nudge;
        _nudge = nudge;
    }

    // ---------- Settings page height: drag its top or bottom edge ----------

    private double _gripY0, _gripFrame0, _gripTop0, _gripMax;

    private void InitGrips()
    {
        foreach (var grip in new[] { GripTop, GripBottom })
        {
            bool bottom = grip == GripBottom;
            grip.MouseLeftButtonDown += (_, e) =>
            {
                if (_page != SettingsPage) return;
                GripStart(bottom);
                _gripY0 = CursorY();
                grip.CaptureMouse();
                e.Handled = true;
            };
            grip.MouseMove += (_, _) => { if (grip.IsMouseCaptured) GripMove(bottom, CursorY() - _gripY0); };
            grip.MouseLeftButtonUp += (_, e) =>
            {
                if (!grip.IsMouseCaptured) return;
                grip.ReleaseMouseCapture();
                _app.Changed(); // saves the new height
                e.Handled = true;
            };
        }
    }

    /// <summary>Pointer height on the screen in DIPs. Asked from Windows, not from WPF: the window itself moves during a bottom drag.</summary>
    private double CursorY() => System.Windows.Forms.Cursor.Position.Y / VisualTreeHelper.GetDpi(this).DpiScaleY;

    private void GripStart(bool bottom)
    {
        PagesReveal.BeginAnimation(Reveal.ShownProperty, null); // a page animation still running would fight the drag
        PagesReveal.Shown = double.NaN;
        UpdateLayout();
        _gripFrame0 = Frame.ActualHeight;
        _gripTop0 = Top;
        // No taller than the page's content, and no further than the screen edge on the side being dragged.
        double content = TitleHeight + 2 + PageSettings.ExtentHeight;
        double frameBottom = Top + Height - ShadowMargin, room = 0;
        try
        {
            var area = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
            room = bottom ? area.Bottom / scale - 8 - frameBottom : frameBottom - _gripFrame0 - (area.Top / scale + 8);
        }
        catch { }
        _gripMax = Math.Max(_gripFrame0, Math.Min(Math.Min(content, MaxFrame), _gripFrame0 + Math.Max(0, room)));
    }

    /// <summary>
    /// <paramref name="dy"/> = how far the pointer has moved down since the drag began. The top edge resizes
    /// in place (the frame is anchored at its bottom). The bottom edge has to move the window along with the
    /// height, since the frame sits at the bottom of the canvas.
    /// </summary>
    private void GripMove(bool bottom, double dy)
    {
        double frame = Math.Clamp(_gripFrame0 + (bottom ? dy : -dy), Math.Min(SettingsFrameMin, _gripFrame0), _gripMax);
        _app.Settings.SettingsHeight = frame;
        ApplySettingsHeight();
        if (bottom) Top = _gripTop0 + (frame - _gripFrame0);
    }

    /// <summary>Test hook for the control pipe: one drag of the top or bottom edge by <paramref name="dy"/> DIPs.</summary>
    internal string TestResize(bool bottom, double dy)
    {
        if (_page != SettingsPage || !IsVisible) return "error not on the Settings page";
        GripStart(bottom);
        GripMove(bottom, dy);
        _app.Changed();
        UpdateLayout();
        return FormattableString.Invariant($"ok frame {Frame.ActualHeight:F0} (was {_gripFrame0:F0}, max {_gripMax:F0}) top {Top:F0}");
    }

    private void OnVisibility()
    {
        if (IsVisible)
        {
            LoadAll();
            _statsTimer.Start();
            if (!_rendering) { _frameClock.Restart(); _meterTimer.Start(); _rendering = true; }
        }
        else
        {
            _statsTimer.Stop();
            if (_rendering) { _meterTimer.Stop(); _rendering = false; }
            SetHalo(false);
            _meter.Reset();
        }
    }

    /// <summary>
    /// Creates the window handle and lays out every page without showing anything, so all templates and
    /// visuals exist before audio starts (see TrayApp: one collection then covers them).
    /// </summary>
    internal void Prewarm()
    {
        foreach (var p in _pages) p.Visibility = Visibility.Visible;
        new WindowInteropHelper(this).EnsureHandle();
        UpdateLayout();
        for (int k = 0; k < _pages.Length; k++) _pages[k].Visibility = k == _page ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayout();
    }

    // ---------- pages ----------

    internal void SelectPage(int i)
    {
        if (i >= 0 && i < _pages.Length) Navigate(i);
    }

    private void Back() => Navigate(_page == DiagnosticsPage ? _diagnosticsFrom : _page == RoomPage ? SettingsPage : PanelPage);

    /// <summary>Test hooks for the control pipe (the Settings page can't be scrolled, nor a warning provoked, from outside).</summary>
    internal void ScrollSettings(double fraction) => PageSettings.ScrollToVerticalOffset(Math.Clamp(fraction, 0, 1) * PageSettings.ScrollableHeight);
    internal void TestNotice(string text) { _testNote = text; ShowNotices(); }
    private string _testNote = "";

    private void Navigate(int page, bool animate = true)
    {
        if (page == _page) return;
        StopRecording();
        int from = _page;
        if (page == DiagnosticsPage) _diagnosticsFrom = from;
        double h0 = PagesReveal.ActualHeight;
        _page = page;
        var to = _pages[page];
        _pages[from].Visibility = Visibility.Collapsed;
        to.Visibility = Visibility.Visible;

        bool sub = page != PanelPage;
        TitleMain.Visibility = sub ? Visibility.Collapsed : Visibility.Visible;
        TitleSub.Visibility = sub ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Visibility = sub ? Visibility.Collapsed : Visibility.Visible;
        GripTop.Visibility = GripBottom.Visibility = page == SettingsPage ? Visibility.Visible : Visibility.Collapsed; // only Settings is resizable
        PageTitle.Text = page == DiagnosticsPage ? "Diagnostics" : page == RoomPage ? "Room correction" : "Settings";
        BackButton.ToolTip = (page == DiagnosticsPage && _diagnosticsFrom == SettingsPage) || page == RoomPage ? "Back to Settings (Esc)" : "Back (Esc)";

        if (page == SettingsPage)
        {
            if (from == PanelPage) PageSettings.ScrollToTop();
            LoadDevices();
            DefaultDeviceCheck();
        }
        if (page == DiagnosticsPage) RefreshStatus();
        if (page == RoomPage) LoadRoom();

        int token = ++_navToken;
        PagesReveal.BeginAnimation(Reveal.ShownProperty, null);
        PagesReveal.Shown = double.NaN;
        if (!animate || !IsVisible) return;

        // Grow or shrink the frame to the new page (upward: its bottom edge is fixed) while the page slides in.
        to.Measure(new Size(Pages.ActualWidth, double.PositiveInfinity));
        double h1 = to.DesiredSize.Height;
        KeepOnScreen(TitleHeight + h1 + 2);
        var size = new DoubleAnimation(h0, h1, TimeSpan.FromMilliseconds(240)) { EasingFunction = Ease };
        size.Completed += (_, _) =>
        {
            if (token != _navToken) return;
            PagesReveal.BeginAnimation(Reveal.ShownProperty, null);
            PagesReveal.Shown = double.NaN;
        };
        PagesReveal.BeginAnimation(Reveal.ShownProperty, size);
        var shift = new TranslateTransform();
        to.RenderTransform = shift;
        to.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(page > from ? 18 : -18, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = Ease });
        foreach (var title in new FrameworkElement[] { TitleMain, TitleSub })
            title.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>
    /// The crossover only acts in Bass only mode. In the other modes its row keeps its place, dimmed and inert.
    /// It used to fold away, which made the panel change height with every mode switch: the owner disliked that.
    /// </summary>
    private void EnableCrossover(bool on, bool animate)
    {
        CrossoverRow.IsHitTestVisible = on;
        CrossoverSlider.Focusable = on;
        CrossoverHost.ToolTip = on ? null : "Only used in Bass only mode.";
        double to = on ? 1 : 0.4;
        if (animate && IsVisible) CrossoverRow.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(180)));
        else { CrossoverRow.BeginAnimation(OpacityProperty, null); CrossoverRow.Opacity = to; }
    }

    // ---------- settings -> controls ----------

    private void LoadAll()
    {
        _loading = true;
        try
        {
            var s = _app.Settings;
            LoadDevices();
            GainSlider.Value = s.GainDb;
            GainValue.Text = GainText(s.GainDb);
            CrossoverSlider.Value = Math.Round(s.CrossoverHz);
            CrossoverValue.Text = $"{CrossoverSlider.Value:F0} Hz";
            DelaySlider.Value = s.AlignDelayMs;
            DelayValue.Text = $"{s.AlignDelayMs:F1} ms";
            ExclusiveToggle.IsChecked = s.ExclusiveOutput;
            DiscordToggle.IsChecked = s.KeepDiscordOffSpeakers;
            StartupToggle.IsChecked = StartupRegistration.IsEnabled;
            _theme.SelectedIndex = s.Theme switch { "Light" => 1, "System" => 2, _ => 0 };
            ShowHotkey();
            SyncLive(animate: false);
        }
        finally { _loading = false; }
        DefaultDeviceCheck();
        RefreshStatus();
    }

    /// <summary>State that can change from the tray, hotkey or control pipe while the window is open.</summary>
    private void SyncLive(bool animate)
    {
        var s = _app.Settings;
        _mode.SelectedIndex = (int)s.Mode;
        MonoToggle.IsChecked = s.MonoSum;
        EnableCrossover(s.Mode == SplitMode.Bass, animate);
        MuteButton.Content = s.Mute ? "" : "";
        if (s.Mute) MuteButton.SetResourceReference(ForegroundProperty, "Danger");
        else MuteButton.ClearValue(ForegroundProperty);
        MuteButton.ToolTip = s.Mute ? "Unmute speakers" : "Mute speakers";
        GainSlider.Opacity = s.Mute ? 0.45 : 1;
        if (Math.Abs(GainSlider.Value - s.GainDb) > 0.01) GainSlider.Value = s.GainDb;
        if (Math.Abs(CrossoverSlider.Value - Math.Round(s.CrossoverHz)) > 0.01) CrossoverSlider.Value = Math.Round(s.CrossoverHz);
        if (Math.Abs(DelaySlider.Value - s.AlignDelayMs) > 0.01) DelaySlider.Value = s.AlignDelayMs;
        UpdateNotes();
    }

    private void OnAppChanged()
    {
        if (!IsVisible) return;
        bool was = _loading;
        _loading = true;
        try { SyncLive(animate: true); } finally { _loading = was; }
        if (_page == RoomPage) RefreshRoom();
        RefreshStatus();
    }

    private void UpdateNotes()
    {
        var s = _app.Settings;
        double gd = Lr4LowPass.GroupDelayAtDc(CrossoverSlider.Value) * 1000;
        if (s.Mode == SplitMode.Bass)
        {
            double applied = Math.Max(0, DelaySlider.Value - gd);
            DelayNote.Text = DelaySlider.Value <= 0.01 ? $"Lines the speakers up with your headphones at your seat. In Bass only mode the crossover already delays the bass by {gd:F1} ms."
                : applied <= 0.01 ? $"In Bass only mode the crossover's own {gd:F1} ms already covers this."
                : $"In Bass only mode: {applied:F1} ms on top of the crossover's {gd:F1} ms.";
        }
        else
        {
            DelayNote.Text = "Lines the speakers up with your headphones at your seat.";
        }
    }

    private static string GainText(double db) => db > 0.04 ? $"+{db:F1} dB" : $"{db:F1} dB";

    private void SliderWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Slider s || !s.IsEnabled) return;
        s.Value = Math.Clamp(s.Value + Math.Sign(e.Delta) * s.SmallChange, s.Minimum, s.Maximum);
        e.Handled = true;
    }

    // ---------- devices ----------

    private void LoadDevices()
    {
        bool was = _loading;
        _loading = true;
        try
        {
            var list = DeviceCatalog.ListRender();
            Fill(SourceCombo, list, _app.Settings.Source);
            Fill(OutputCombo, list, _app.Settings.Output);
        }
        catch { }
        finally { _loading = was; }
    }

    private static void Fill(ComboBox cb, List<DeviceRef> list, DeviceRef? selected)
    {
        var items = new List<DeviceItem>();
        DeviceItem? sel = null;
        foreach (var d in list)
        {
            var it = new DeviceItem(d, false);
            items.Add(it);
            if (selected != null && (d.Id == selected.Id || (sel == null && DeviceCatalog.SameName(d, selected)))) sel = it;
        }
        if (sel == null && selected != null) { sel = new DeviceItem(selected, true); items.Add(sel); }
        cb.ItemsSource = items;
        cb.SelectedItem = sel;
    }

    private void DevicePicked()
    {
        if (_loading) return;
        var s = (SourceCombo.SelectedItem as DeviceItem)?.Ref;
        var o = (OutputCombo.SelectedItem as DeviceItem)?.Ref;
        if (s != null && o != null && s.Id == o.Id)
        {
            _pairNote = "Headphones and speakers must be two different devices.";
            LoadDevices();
            ShowNotices();
            return;
        }
        _pairNote = "";
        _app.Settings.Source = s;
        _app.Settings.Output = o;
        _app.Changed(devices: true);
        DefaultDeviceCheck();
    }

    /// <summary>Is Windows playing to something other than the chosen headphones? Then most apps skip BassSplit.</summary>
    private void DefaultDeviceCheck()
    {
        try
        {
            var src = _app.Settings.Source;
            if (src == null) _defaultNote = "Choose your headphone device in Settings.";
            else
            {
                using var en = new MMDeviceEnumerator();
                _defaultNote = "";
                if (en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                {
                    using var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    var r = DeviceCatalog.ToRef(d);
                    if (d.ID != src.Id && !DeviceCatalog.SameName(r, src))
                        _defaultNote = $"Windows plays to {new DeviceItem(r, false).Title} by default, not your headphones. Apps playing there skip BassSplit.";
                }
            }
        }
        catch { _defaultNote = ""; }
        ShowNotices();
    }

    /// <summary>The warning on the panel (engine trouble first, then the default device) and the one under the device pickers.</summary>
    private void ShowNotices()
    {
        var st = _app.Status;
        string panel = _app.Settings.Mode != SplitMode.Off && st.State is EngineState.Error or EngineState.Waiting && !string.IsNullOrWhiteSpace(st.Message)
            ? st.Message
            : _testNote.Length > 0 ? _testNote : _defaultNote;
        if (NoticeText.Text != panel) NoticeText.Text = panel;
        Notice.Visibility = panel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string devices = _pairNote.Length > 0 ? _pairNote : _testNote.Length > 0 ? _testNote : _defaultNote;
        if (DeviceWarningText.Text != devices) DeviceWarningText.Text = devices;
        DeviceWarning.Visibility = devices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- hotkey ----------

    private void ShowHotkey(string? prompt = null)
    {
        HotkeyKeys.Children.Clear();
        if (prompt != null)
        {
            var t = new TextBlock { Text = prompt, FontSize = 12.5, Margin = new Thickness(6, 0, 6, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            HotkeyKeys.Children.Add(t);
            return;
        }
        string hk = _app.Settings.Hotkey;
        if (string.IsNullOrEmpty(hk))
        {
            var t = new TextBlock { Text = "None", FontSize = 12.5, Margin = new Thickness(6, 0, 6, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            HotkeyKeys.Children.Add(t);
        }
        else
        {
            foreach (var part in hk.Split('+'))
            {
                var cap = new Border
                {
                    CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 3), Margin = new Thickness(2, 0, 2, 0),
                    BorderThickness = new Thickness(1, 1, 1, 2),
                    Child = new TextBlock { Text = KeyLabel(part), FontSize = 11.5, FontWeight = FontWeights.SemiBold },
                };
                cap.SetResourceReference(Border.BackgroundProperty, "Surface");
                cap.SetResourceReference(Border.BorderBrushProperty, "StrokeStrong");
                HotkeyKeys.Children.Add(cap);
            }
        }
        HotkeyNote.Text = string.IsNullOrEmpty(hk) ? "No shortcut set" : _app.HotkeyOk ? "Cycles Bass, Full range, Off" : "In use by another app. Pick another.";
        if (!_app.HotkeyOk && !string.IsNullOrEmpty(hk)) HotkeyNote.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        else HotkeyNote.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
    }

    private static string KeyLabel(string k) => k switch
    {
        _ when Regex.IsMatch(k, @"^D\d$") => k[1..],
        _ when Regex.IsMatch(k, @"^NumPad\d$") => "Num " + k[^1],
        "Oemplus" => "=", "OemMinus" => "-", "Oemcomma" => ",", "OemPeriod" => ".",
        "Next" => "PgDn", "Prior" => "PgUp", "Return" => "Enter", "Back" => "Backspace",
        _ => k,
    };

    private void StartRecording()
    {
        if (_recording) return;
        _recording = true;
        HotkeyBox.Focus();
        Keyboard.Focus(HotkeyBox);
        _app.SuspendHotkey();
        HotkeyBox.SetResourceReference(Border.BorderBrushProperty, "Accent");
        ShowHotkey("Press a shortcut");
        HotkeyNote.Text = "Ctrl, Alt or Shift plus a key. Esc cancels, Backspace clears.";
        HotkeyNote.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
    }

    private void StopRecording()
    {
        if (!_recording) return;
        _recording = false;
        _app.ResumeHotkey();
        HotkeyBox.SetResourceReference(Border.BorderBrushProperty, "StrokeStrong");
        ShowHotkey();
    }

    private void HotkeyKey(object sender, KeyEventArgs e)
    {
        if (!_recording)
        {
            if (e.Key is Key.Enter or Key.Space) { StartRecording(); e.Handled = true; }
            return;
        }
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { StopRecording(); Keyboard.ClearFocus(); return; }
        if (key is Key.Back or Key.Delete)
        {
            _app.TrySetHotkey("");
            StopRecording();
            Keyboard.ClearFocus();
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return; // wait for the actual key
        var mods = Keyboard.Modifiers;
        var data = (System.Windows.Forms.Keys)KeyInterop.VirtualKeyFromKey(key);
        if (mods.HasFlag(ModifierKeys.Control)) data |= System.Windows.Forms.Keys.Control;
        if (mods.HasFlag(ModifierKeys.Alt)) data |= System.Windows.Forms.Keys.Alt;
        if (mods.HasFlag(ModifierKeys.Shift)) data |= System.Windows.Forms.Keys.Shift;
        string combo = HotkeyWindow.Format(data);
        if (combo.Length == 0) { HotkeyNote.Text = "Add Ctrl, Alt or Shift"; return; }
        _recording = false;
        bool ok = _app.TrySetHotkey(combo);
        HotkeyBox.SetResourceReference(Border.BorderBrushProperty, "StrokeStrong");
        ShowHotkey();
        if (!ok)
        {
            HotkeyNote.Text = $"{combo.Replace("+", " + ")} is taken by another app";
            HotkeyNote.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        }
        Keyboard.ClearFocus();
    }

    // ---------- status ----------

    private void BuildStats()
    {
        // The few figures worth a glance. Everything else goes into "Copy diagnostics".
        string[] rows = { "Dropouts", "Clock drift", "Discord", "Output" };
        foreach (var name in rows)
        {
            int r = StatsGrid.RowDefinitions.Count;
            StatsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });
            var label = new TextBlock { Text = name, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            var value = new TextBlock { Text = "–", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis };
            value.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            Grid.SetRow(label, r);
            Grid.SetRow(value, r);
            Grid.SetColumn(value, 1);
            StatsGrid.Children.Add(label);
            StatsGrid.Children.Add(value);
            _stats[name] = value;
        }
    }

    private void RefreshStatus()
    {
        var s = _app.Settings;
        var st = _app.Status;
        var p = st.Stats;
        bool running = st.State == EngineState.Running && p != null;
        bool live = running && s.Mode != SplitMode.Off;
        string dotKey;
        bool pulse = false;
        string title, detail;

        if (s.Mode == SplitMode.Off)
        {
            dotKey = "TextFaint"; title = "Off"; detail = "Speakers released";
        }
        else if (running)
        {
            string mode = s.Mode == SplitMode.Bass ? $"Bass below {s.CrossoverHz:F0} Hz" : "Full range";
            // Exclusive is the normal case and goes unsaid; shared costs latency, so it is named.
            string output = p!.OutputExclusive ? "" : s.ExclusiveOutput ? " · shared (exclusive refused)" : " · shared";
            if (s.Mute) { dotKey = "Warning"; title = "Muted"; detail = mode + output; }
            else if (p.Playing) { dotKey = "Success"; pulse = true; title = "Playing"; detail = mode + output; }
            else { dotKey = "Success"; title = "Ready"; detail = "Nothing playing" + output; }
            if (!p.OutputExclusive && s.ExclusiveOutput) dotKey = "Warning";
        }
        else if (st.State == EngineState.Starting) { dotKey = "Accent"; title = "Starting"; detail = "Opening devices"; }
        else if (st.State == EngineState.Error) { dotKey = "Danger"; title = "Problem"; detail = ""; } // the message goes in the notice below
        else { dotKey = "Warning"; title = "Waiting"; detail = ""; }

        StatusDot.SetResourceReference(Shape_Fill, dotKey);
        StatusHalo.SetResourceReference(Shape_Fill, dotKey);
        StatusTitle.Text = title;
        StatusDetail.Text = detail;
        StatusDetail.ToolTip = detail.Length > 30 ? detail : null;
        SetHalo(pulse && IsVisible);
        LatencyButton.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        if (live) LatencyValue.Text = SpeakerPathMs(p!, s).ToString("F1", CultureInfo.InvariantCulture);

        if (live)
        {
            _spark.Add(SpeakerPathMs(p!, s));
            var (lo, hi) = _spark.Range();
            SparkRange.Text = Math.Abs(hi - lo) < 0.05 ? $"{lo:F1} ms, steady" : $"{lo:F1} – {hi:F1} ms";
            _stats["Clock drift"].Text = $"{p!.DriftPpm:+0.0;-0.0;0.0} ppm";
            _stats["Dropouts"].Text = DropoutText(p);
            _stats["Output"].Text = PrettyFormat(p.OutputFormat);
            bool bad = p.Underruns + p.OutputGlitches > 0;
            _stats["Dropouts"].SetResourceReference(TextBlock.ForegroundProperty, bad ? "Warning" : "Text");
        }
        else
        {
            SparkRange.Text = "not running";
            foreach (var v in _stats.Values) v.Text = "–";
        }
        var (relayText, relayBrush) = RelaySummary();
        _stats["Discord"].Text = relayText;
        _stats["Discord"].SetResourceReference(TextBlock.ForegroundProperty, relayBrush);
        foreach (var kv in _stats) kv.Value.ToolTip = kv.Value.Text.Length > 34 ? kv.Value.Text : null;

        RefreshRelay();
        if (++_tick % 6 == 0) DefaultDeviceCheck(); // every 3 s while open; it also refreshes the notices
        else ShowNotices();
    }

    /// <summary>The Discord line on the panel and the fuller one under the switch in Settings.</summary>
    private void RefreshRelay()
    {
        bool on = _app.Settings.KeepDiscordOffSpeakers;
        RelayStatusRow.Visibility = RelayLine.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        var e = _app.Engine;
        if (e is null) return; // window is built (prewarmed) before the engine starts
        (string dot, string line, string full) = e.RelayState switch
        {
            AudioEngine.RelayState.Running => ("Success", "Discord plays in your headphones only",
                $"Active: Discord plays in your headphones only (voice about {e.RelayExtraLatencyMs:F0} ms later)"),
            AudioEngine.RelayState.AppNotRunning => ("TextFaint", "Discord isn't running", "Discord isn't running"),
            AudioEngine.RelayState.PlaysDirect => ("Warning", e.RelayMessage, e.RelayMessage),
            AudioEngine.RelayState.NoSource => ("Warning", e.RelayMessage, e.RelayMessage),
            AudioEngine.RelayState.Error => ("Danger", "Discord: " + e.RelayMessage, "Problem: " + e.RelayMessage),
            _ => ("Accent", "Discord: starting", "Starting"),
        };
        RelayDot.SetResourceReference(Shape_Fill, dot);
        RelayLineDot.SetResourceReference(Shape_Fill, dot);
        if (RelayStatusText.Text != full) RelayStatusText.Text = full;
        if (RelayLineText.Text != line) RelayLineText.Text = line;
    }

    /// <summary>The alignment delay in effect: what the user set, less what the crossover already delays in Bass mode.</summary>
    private static double EffectiveDelayMs(AppSettings s) =>
        s.Mode == SplitMode.Bass ? Math.Max(0, s.AlignDelayMs - Lr4LowPass.GroupDelayAtDc(s.CrossoverHz) * 1000) : s.AlignDelayMs;

    /// <summary>
    /// The speaker-path figure for the status line and the graph. While audio plays: the engine's live estimate. While
    /// nothing plays the buffer is empty, so the live figure reads low (6 ms) and jumps when playback starts:
    /// show what the path settles at instead (the target, without the start cushion that drains away).
    /// </summary>
    internal static double SpeakerPathMs(PipelineStats p, AppSettings s)
    {
        if (p.Playing) return p.EstimatedLatencyMs;
        double settling = Math.Max(0, p.DelayMs - EffectiveDelayMs(s));
        return Math.Max(0, p.TargetLevelMs - settling - p.CapturePacketMs) + p.ResamplerDelayMs + p.RenderBufferMs + p.RenderStreamLatencyMs;
    }

    /// <summary>"None since 21:26" or "2 underruns · 1 output glitch since Fri 21:26": counters restart with the pipeline.</summary>
    private string DropoutText(PipelineStats p)
    {
        static string N(long n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
        var parts = new List<string>();
        if (p.Underruns > 0) parts.Add(N(p.Underruns, "underrun", "underruns"));
        if (p.OutputGlitches > 0) parts.Add(N(p.OutputGlitches, "output glitch", "output glitches"));
        if (p.Resyncs > 0) parts.Add(N(p.Resyncs, "resync", "resyncs"));
        var since = _app.StatsSince;
        string when = since.Date == DateTime.Today ? since.ToString("HH:mm", CultureInfo.InvariantCulture) : since.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
        return (parts.Count == 0 ? "None" : string.Join(" · ", parts)) + $" since {when}";
    }

    /// <summary>One line on the Discord relay for the Diagnostics page and the report, with its text colour.</summary>
    private (string Text, string Brush) RelaySummary()
    {
        if (!_app.Settings.KeepDiscordOffSpeakers) return ("Off", "TextMuted");
        var e = _app.Engine;
        if (e is null) return ("Starting", "Text");
        string drops = e.RelayGlitches > 0 ? $" · {e.RelayGlitches} dropout{(e.RelayGlitches == 1 ? "" : "s")}" : "";
        return e.RelayState switch
        {
            AudioEngine.RelayState.Running => ($"Headphones only · {e.RelayExtraLatencyMs:F0} ms later{drops}", e.RelayGlitches > 0 ? "Warning" : "Text"),
            AudioEngine.RelayState.AppNotRunning => ("Not running", "TextMuted"),
            AudioEngine.RelayState.PlaysDirect => ("Some sound goes straight to the headphones", "Warning"),
            AudioEngine.RelayState.NoSource => ("Waiting for the headphones", "Warning"),
            AudioEngine.RelayState.Error => ("Problem: " + e.RelayMessage, "Danger"),
            _ => ("Starting", "Text"),
        };
    }

    private static readonly DependencyProperty Shape_Fill = System.Windows.Shapes.Shape.FillProperty;

    /// <summary>"48000 Hz, 2 ch, Int32 (exclusive, 3.00 ms period)" -> "48 kHz · 32-bit · stereo · exclusive 3 ms".</summary>
    private static string PrettyFormat(string f)
    {
        var parts = new List<string>();
        var rate = Regex.Match(f, @"(\d{4,6})\s*Hz");
        if (rate.Success) parts.Add($"{double.Parse(rate.Groups[1].Value, CultureInfo.InvariantCulture) / 1000:0.#} kHz");
        var type = Regex.Match(f, @"(Float|Int)(\d+)");
        if (type.Success) parts.Add(type.Groups[1].Value == "Float" ? $"{type.Groups[2].Value}-bit float" : $"{type.Groups[2].Value}-bit");
        var ch = Regex.Match(f, @"(\d+)\s*ch");
        if (ch.Success) parts.Add(ch.Groups[1].Value switch { "1" => "mono", "2" => "stereo", var n => n + " ch" });
        var mode = Regex.Match(f, @"\((exclusive|shared[^,]*),\s*([\d.]+) ms period");
        if (mode.Success)
            parts.Add($"{mode.Groups[1].Value} {double.Parse(mode.Groups[2].Value, CultureInfo.InvariantCulture):0.##} ms");
        return parts.Count > 0 ? string.Join(" · ", parts) : f;
    }

    private void SetHalo(bool on)
    {
        if (on == _haloRunning) return;
        _haloRunning = on;
        if (on) _halo.Begin(this, true);
        else { _halo.Stop(this); StatusHalo.Opacity = 0; }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        // 30 fps is plenty for a meter and halves the redraws of this (layered, see-through) window.
        double dt = Math.Min(_frameClock.Elapsed.TotalSeconds, 0.1);
        _frameClock.Restart();
        var st = _app.Status.Stats;
        float l = 0, rr = 0, lim = 1;
        if (st != null && _app.Status.State == EngineState.Running) (l, rr, lim) = _app.Engine.TakeMeter();
        _meter.Push(l, rr, dt);
        if (lim < 0.98f) _limitHold = 1.2;
        else _limitHold -= dt;
        double want = _limitHold > 0 ? 1 : 0;
        if (Math.Abs(LimitChip.Opacity - want) > 0.01)
        {
            LimitChip.Opacity += Math.Sign(want - LimitChip.Opacity) * Math.Min(Math.Abs(want - LimitChip.Opacity), dt * 6);
            // It only takes room in the status line while it shows.
            var vis = LimitChip.Opacity > 0.01 ? Visibility.Visible : Visibility.Collapsed;
            if (LimitChip.Visibility != vis) LimitChip.Visibility = vis;
        }
    }

    /// <summary>The full report behind "Copy diagnostics" (also served by the control pipe's "report").</summary>
    internal string Report()
    {
        var sb = new StringBuilder();
        var set = _app.Settings;
        var eng = _app.Engine;
        sb.AppendLine($"BassSplit {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Status: {StatusTitle.Text} — {(StatusDetail.Text.Trim().Length > 0 ? StatusDetail.Text : _app.Status.Message)}");
        sb.AppendLine($"Settings: {set.Mode}, crossover {set.CrossoverHz:F0} Hz, volume {GainText(set.GainDb)}{(set.Mute ? " (muted)" : "")}, " +
                      $"delay {set.AlignDelayMs:F1} ms, mono bass {(set.MonoSum ? "on" : "off")}, exclusive {(set.ExclusiveOutput ? "on" : "off")}, " +
                      $"Discord option {(set.KeepDiscordOffSpeakers ? "on" : "off")}");
        sb.AppendLine($"Room correction: {(set.RoomEqEnabled ? "on" : "off")}, " + (set.RoomEq.Count == 0 ? "no cuts" : string.Join(", ", set.RoomEq)) +
                      (set.RoomMeasurement is { } rm ? $"; measured {rm.When:yyyy-MM-dd HH:mm} ({rm.Mode}, {rm.CrossoverHz:F0} Hz, SNR {rm.SnrDb:F0} dB, mic {rm.Mic})" : "; not measured"));
        if (_app.Status.Stats is { } p)
        {
            double delaySet = EffectiveDelayMs(set), cushion = p.DelayMs - delaySet;
            sb.AppendLine($"Speaker path: {SpeakerPathMs(p, set):F1} ms");
            sb.AppendLine(p.Playing ? $"Buffer: {p.LevelMs:F1} ms  (target {p.TargetLevelMs:F1})" : $"Buffer: idle  (target {p.TargetLevelMs - Math.Max(0, cushion):F1} ms)");
            sb.AppendLine($"Output buffer: {p.RenderBufferMs:F1} ms + {p.RenderStreamLatencyMs:F1} ms device");
            // The engine's figure also holds the cushion it adds at every start (drains in ~3 s) and any slide in progress.
            sb.AppendLine(cushion > 0.3 ? $"Speaker delay: {delaySet:F1} ms  (+{cushion:F1} ms settling)" : $"Speaker delay: {p.DelayMs:F1} ms");
            sb.AppendLine($"Clock drift: {p.DriftPpm:+0.0;-0.0;0.0} ppm");
            sb.AppendLine($"Dropouts: {DropoutText(p)}");
            sb.AppendLine($"Source: {PrettyFormat(p.SourceFormat)}");
            sb.AppendLine($"Output: {PrettyFormat(p.OutputFormat)}");
            sb.AppendLine($"Raw formats: {p.SourceFormat} -> {p.OutputFormat}");
            sb.AppendLine($"Correction {p.CorrectionPpm:+0.0;-0.0} ppm, margin {p.MarginMs:F1} ms, max packet gap {p.MaxPacketGapMs:F1} ms, " +
                          $"silence gaps {p.IdleResumes}, discontinuities {p.Discontinuities}");
        }
        sb.AppendLine($"Discord: {RelaySummary().Text}");
        if (set.KeepDiscordOffSpeakers) sb.AppendLine($"Discord relay: {eng.RelayState}, {eng.RelayMessage}, muted {eng.RelayMuted}, dropouts {eng.RelayGlitches}");
        // The engine process must not collect while audio runs: the counts should stay where they were at start.
        sb.AppendLine($"Engine process: collections {eng.EngineGc.Gen0}/{eng.EngineGc.Gen1}/{eng.EngineGc.Gen2}, last pause {eng.EngineLastGcPauseMs:F2} ms, " +
                      $"allocated {eng.EngineAllocBytes / 1024} KB");
        sb.AppendLine($"Source device: {_app.Status.SourceName}");
        sb.AppendLine($"Output device: {_app.Status.OutputName}");
        sb.AppendLine("Events:");
        foreach (var ev in _app.Engine.History.Concat(_app.Status.Stats?.Events ?? Array.Empty<string>()).OrderBy(x => x))
            sb.AppendLine("  " + ev);
        return sb.ToString();
    }

    private void CopyDiagnostics()
    {
        try
        {
            Clipboard.SetText(Report());
            CopyNote.Text = "Copied to clipboard";
        }
        catch { CopyNote.Text = "Clipboard busy, try again"; }
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(150)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(1800)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.FromMilliseconds(2300)));
        CopyNote.BeginAnimation(OpacityProperty, fade);
    }
}
