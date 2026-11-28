using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using BassSplit.Audio;

namespace BassSplit.UI;

/// <summary>
/// Small pop-up above the tray that says what just changed when the mode or mute is switched without the
/// window open (global shortcut, middle-click on the tray icon). Without it the shortcut cycles blind: the
/// only feedback is a 16 px tray icon. It never takes focus and lets clicks through, so it can't disturb a
/// game or whatever is in front.
/// </summary>
internal sealed class ModeToast : Window
{
    private const double ShadowMargin = 16;
    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    private readonly TextBlock _title = new() { FontSize = 14, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _sub = new() { FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
    private readonly Rectangle[] _bars = new Rectangle[3];
    private readonly Line _slash;
    private readonly DropShadowEffect _shadow = new() { BlurRadius = 22, ShadowDepth = 4, Direction = 270, Color = Colors.Black };
    private readonly TranslateTransform _shift = new();
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private bool _leaving;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int index, int value);

    public ModeToast()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = "BassSplit mode";
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        // The app mark: three bars, drawn like the tray icon so the two read as the same thing.
        var mark = new Canvas { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < 3; i++)
        {
            _bars[i] = new Rectangle { Width = 5, RadiusX = 1.6, RadiusY = 1.6 };
            Canvas.SetLeft(_bars[i], i * 7.5);
            mark.Children.Add(_bars[i]);
        }
        _slash = new Line { X1 = 2, Y1 = 18, X2 = 18, Y2 = 2, StrokeThickness = 2.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        _slash.SetResourceReference(Shape.StrokeProperty, "Danger");
        mark.Children.Add(_slash);

        _title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        _sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        var text = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { _title, _sub } };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 13, 22, 14), Children = { mark, text } };

        var caster = new Border { CornerRadius = new CornerRadius(11), Effect = _shadow };
        caster.SetResourceReference(Border.BackgroundProperty, "Surface");
        var frame = new Border { CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), MinWidth = 210, Child = row };
        frame.SetResourceReference(Border.BackgroundProperty, "Surface");
        frame.SetResourceReference(Border.BorderBrushProperty, "StrokeStrong");
        Content = new Grid { Margin = new Thickness(ShadowMargin), RenderTransform = _shift, Children = { caster, frame } };

        _hold.Tick += (_, _) => Leave();
        Theme.Changed += ApplyShadow;
        ApplyShadow();
    }

    private void ApplyShadow() => _shadow.Opacity = Theme.IsDark ? 0.55 : 0.22;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Never activate, stay out of Alt+Tab, and let the mouse through.
        var h = new WindowInteropHelper(this).Handle;
        const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
    }

    /// <summary>Builds the window and its visuals once, hidden, so the first real pop-up is instant.</summary>
    public void Prewarm()
    {
        new WindowInteropHelper(this).EnsureHandle();
        Set(SplitMode.Bass, false, 100, false);
        UpdateLayout();
    }

    /// <param name="muteChanged">True when mute was toggled (then that is the headline), false for a mode change.</param>
    public void Announce(SplitMode mode, bool muted, double crossoverHz, bool muteChanged)
    {
        Set(mode, muted, crossoverHz, muteChanged);
        _hold.Stop();
        _hold.Start();
        bool fresh = !IsVisible;
        if (fresh)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            Show();
        }
        UpdateLayout();
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth + ShadowMargin - 12;
        Top = wa.Bottom - ActualHeight + ShadowMargin - 12;
        if (fresh || _leaving)
        {
            _leaving = false;
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)));
            _shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fresh ? 8 : _shift.Y, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = Ease });
        }
    }

    private void Leave()
    {
        _hold.Stop();
        if (!IsVisible || _leaving) return;
        _leaving = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
        fade.Completed += (_, _) => { if (_leaving) { _leaving = false; Hide(); } };
        BeginAnimation(OpacityProperty, fade);
        _shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, TimeSpan.FromMilliseconds(220)));
    }

    private void Set(SplitMode mode, bool muted, double crossoverHz, bool muteChanged)
    {
        string name = mode switch { SplitMode.Bass => "Bass only", SplitMode.Full => "Full range", _ => "Off" };
        string what = mode switch
        {
            SplitMode.Bass => $"Speakers play below {crossoverHz:F0} Hz",
            SplitMode.Full => "Speakers play everything",
            _ => "Speakers released",
        };
        if (muteChanged)
        {
            _title.Text = muted ? "Speakers muted" : "Speakers unmuted";
            _sub.Text = mode == SplitMode.Off ? "BassSplit is off" : name;
        }
        else
        {
            _title.Text = name;
            _sub.Text = muted && mode != SplitMode.Off ? what + ", muted" : what;
        }

        // Same shapes and colours as the tray icon: falling teal bars = Bass, level amber bars = Full, dim = Off.
        double[] heights = mode == SplitMode.Full ? new[] { 0.86, 0.86, 0.86 } : new[] { 1.0, 0.62, 0.34 };
        double[] alphas = mode switch
        {
            SplitMode.Bass => new[] { 1.0, 0.85, 0.67 },
            SplitMode.Full => new[] { 1.0, 1.0, 1.0 },
            _ => new[] { 0.9, 0.7, 0.55 },
        };
        string brush = mode switch { SplitMode.Bass => "Accent", SplitMode.Full => "Warning", _ => "TextFaint" };
        bool dim = muted && mode != SplitMode.Off;
        for (int i = 0; i < 3; i++)
        {
            double h = Math.Round(20 * heights[i]);
            _bars[i].Height = h;
            Canvas.SetTop(_bars[i], 20 - h);
            _bars[i].Opacity = alphas[i] * (dim ? 0.45 : 1);
            _bars[i].SetResourceReference(Shape.FillProperty, brush);
        }
        _slash.Visibility = dim ? Visibility.Visible : Visibility.Collapsed;
    }
}
