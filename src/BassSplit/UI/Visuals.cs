using System.Windows;
using System.Windows.Media;

namespace BassSplit.UI;

/// <summary>Stereo output meter: two slim bars, -48..0 dBFS, with peak-hold ticks.</summary>
internal sealed class LevelMeter : FrameworkElement
{
    private const double FloorDb = -48, HotDb = -6;
    private const double ReleaseDbPerSec = 26, HoldSec = 1.0, PeakFallDbPerSec = 14;
    private readonly double[] _level = { FloorDb, FloorDb };
    private readonly double[] _peak = { FloorDb, FloorDb };
    private readonly double[] _hold = { 0, 0 };
    private bool _wasMoving = true;

    public double BarHeight { get; set; } = 4;
    public double Gap { get; set; } = 4;

    public LevelMeter()
    {
        Height = 2 * 4 + 4;
        SnapsToDevicePixels = true;
        Theme.Changed += InvalidateVisual;
    }

    /// <summary>Feed linear peaks since the last frame. Returns true while anything is still moving.</summary>
    public bool Push(float l, float r, double dt)
    {
        bool moving = Step(0, l, dt);
        moving |= Step(1, r, dt);
        if (moving || _wasMoving) InvalidateVisual(); // nothing to redraw while silent
        _wasMoving = moving;
        return moving;
    }

    public void Reset()
    {
        for (int c = 0; c < 2; c++) { _level[c] = FloorDb; _peak[c] = FloorDb; _hold[c] = 0; }
        InvalidateVisual();
    }

    private bool Step(int c, float lin, double dt)
    {
        double db = lin > 1e-6 ? 20 * Math.Log10(lin) : -120;
        _level[c] = db >= _level[c] ? db : Math.Max(db, _level[c] - ReleaseDbPerSec * dt);
        if (_level[c] < FloorDb) _level[c] = FloorDb;
        if (_level[c] >= _peak[c]) { _peak[c] = _level[c]; _hold[c] = HoldSec; }
        else if ((_hold[c] -= dt) <= 0) _peak[c] = Math.Max(FloorDb, _peak[c] - PeakFallDbPerSec * dt);
        return _level[c] > FloorDb || _peak[c] > FloorDb;
    }

    private static double Frac(double db) => Math.Clamp((db - FloorDb) / -FloorDb, 0, 1);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        if (w <= 0) return;
        var track = (Brush)FindResource("MeterTrack");
        var fill = (Brush)FindResource("Accent");
        var hot = (Brush)FindResource("Warning");
        double r = BarHeight / 2;
        double hotX = Frac(HotDb) * w;
        for (int c = 0; c < 2; c++)
        {
            double y = c * (BarHeight + Gap);
            dc.DrawRoundedRectangle(track, null, new Rect(0, y, w, BarHeight), r, r);
            double lx = Frac(_level[c]) * w;
            if (lx > 0.5)
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, y, lx, BarHeight), r, r));
                dc.DrawRectangle(fill, null, new Rect(0, y, Math.Min(lx, hotX), BarHeight));
                if (lx > hotX) dc.DrawRectangle(hot, null, new Rect(hotX, y, lx - hotX, BarHeight));
                dc.Pop();
            }
            double px = Frac(_peak[c]) * w;
            if (px > 2)
                dc.DrawRectangle(_peak[c] > HotDb ? hot : fill, null, new Rect(Math.Min(px, w) - 2, y, 2, BarHeight));
        }
    }
}

/// <summary>
/// Shows its child through a window of animatable height. The child is always laid out at its natural
/// height (so nothing reflows or scrolls while the opening moves); only the height this element reports,
/// and clips to, changes. <see cref="Shown"/> = NaN means "as tall as the child".
/// </summary>
internal sealed class Reveal : System.Windows.Controls.Decorator
{
    public static readonly DependencyProperty ShownProperty = DependencyProperty.Register(nameof(Shown), typeof(double), typeof(Reveal),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public Reveal() => ClipToBounds = true;

    public double Shown { get => (double)GetValue(ShownProperty); set => SetValue(ShownProperty, value); }

    /// <summary>The child's natural height at the current width.</summary>
    public double Natural => Child?.DesiredSize.Height ?? 0;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child == null) return default;
        Child.Measure(new Size(constraint.Width, double.PositiveInfinity));
        double h = double.IsNaN(Shown) ? Child.DesiredSize.Height : Math.Max(0, Shown);
        return new Size(Child.DesiredSize.Width, h);
    }

    protected override Size ArrangeOverride(Size size)
    {
        Child?.Arrange(new Rect(0, 0, size.Width, Child.DesiredSize.Height));
        return size;
    }
}

/// <summary>Small line chart of recent values with a soft area fill.</summary>
internal sealed class Sparkline : FrameworkElement
{
    private readonly double[] _v;
    private int _count, _head;

    public Sparkline(int capacity = 120)
    {
        _v = new double[capacity];
        Theme.Changed += InvalidateVisual;
    }

    public void Add(double value)
    {
        _v[_head] = value;
        _head = (_head + 1) % _v.Length;
        if (_count < _v.Length) _count++;
        InvalidateVisual();
    }

    public void Clear() { _count = 0; _head = 0; InvalidateVisual(); }

    public (double Min, double Max) Range()
    {
        if (_count == 0) return (0, 0);
        double lo = double.MaxValue, hi = double.MinValue;
        for (int i = 0; i < _count; i++) { var x = At(i); lo = Math.Min(lo, x); hi = Math.Max(hi, x); }
        return (lo, hi);
    }

    private double At(int i) => _v[(_head - _count + i + _v.Length) % _v.Length];

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        var grid = new Pen((Brush)FindResource("Divider"), 1);
        for (int g = 0; g <= 2; g++)
        {
            double gy = Math.Round(g * (h - 1) / 2) + 0.5;
            dc.DrawLine(grid, new Point(0, gy), new Point(w, gy));
        }
        if (_count < 2 || w <= 0) return;
        var (lo, hi) = Range();
        double span = Math.Max(hi - lo, 2);        // at least 2 ms of scale, so a flat line looks flat
        double mid = (hi + lo) / 2;
        lo = mid - span / 2 - span * 0.15;
        hi = mid + span / 2 + span * 0.15;
        double step = w / (_v.Length - 1);
        double x0 = w - (_count - 1) * step;
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var l = line.Open())
        using (var a = area.Open())
        {
            for (int i = 0; i < _count; i++)
            {
                var p = new Point(x0 + i * step, h - (At(i) - lo) / (hi - lo) * h);
                if (i == 0)
                {
                    l.BeginFigure(p, false, false);
                    a.BeginFigure(new Point(p.X, h), true, true);
                    a.LineTo(p, false, false);
                }
                else { l.LineTo(p, true, true); a.LineTo(p, false, false); }
            }
            a.LineTo(new Point(w, h), false, false);
        }
        line.Freeze();
        area.Freeze();
        var accent = ((SolidColorBrush)FindResource("Accent")).Color;
        var fill = new LinearGradientBrush(Color.FromArgb(70, accent.R, accent.G, accent.B), Color.FromArgb(0, accent.R, accent.G, accent.B), 90);
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(accent), 1.5) { LineJoin = PenLineJoin.Round }, line);
    }
}
