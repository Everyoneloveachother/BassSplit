using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BassSplit.Audio;

namespace BassSplit.UI;

/// <summary>
/// The Room correction graph: the measured bass response at the seat (faint), the same with the correction
/// (accent), the 0 dB line the cuts aim for (in Bass only mode it follows the crossover), and one handle per
/// band. A handle can be dragged: sideways = frequency, down = deeper cut. Log frequency axis, 15-300 Hz.
/// </summary>
internal sealed class RoomGraph : FrameworkElement
{
    private const double FLo = 15, FHi = 300;
    private const double PadL = 30, PadR = 6, PadT = 8, PadB = 18;
    private static readonly double[] FreqTicks = { 20, 30, 50, 100, 200 };

    private RoomCurve? _curve;
    private double[] _baseline = Array.Empty<double>();
    private RoomCurve? _baselineOf;
    private IReadOnlyList<EqBand> _bands = Array.Empty<EqBand>();
    private bool _eqOn = true, _bass = true;
    private double _fc = 100;
    private int _selected = -1, _drag = -1;
    private double _dragDb0, _dragY0;
    private double _yLo = -18, _yHi = 12;

    public event Action<int>? BandPicked;
    /// <summary>Band index, new frequency, new cut (dB). Raised while dragging.</summary>
    public event Action<int, double, double>? BandDragged;
    public event Action? DragEnded;

    public RoomGraph()
    {
        Theme.Changed += InvalidateVisual;
        Cursor = Cursors.Arrow;
    }

    public void Set(RoomCurve? curve, IReadOnlyList<EqBand> bands, bool eqOn, bool bassMode, double fc, int selected)
    {
        _curve = curve;
        if (curve != null && !ReferenceEquals(curve, _baselineOf)) { _baseline = RoomAnalysis.Baseline(curve); _baselineOf = curve; }
        _bands = bands;
        _eqOn = eqOn;
        _bass = bassMode;
        _fc = fc;
        _selected = selected;
        // Scale: fixed steps so the picture doesn't jump while dragging; widens for big peaks or dips.
        if (_drag < 0)
        {
            double lo = -18, hi = 12;
            if (curve != null)
                for (int i = 0; i < curve.Hz.Length; i++)
                    if (curve.Valid[i] && curve.Hz[i] <= FHi) { lo = Math.Min(lo, curve.Db[i] + Lr4(curve.Hz[i]) - 3); hi = Math.Max(hi, curve.Db[i] + 3); }
            _yLo = Math.Max(-36, Math.Floor(lo / 6) * 6);
            _yHi = Math.Min(24, Math.Ceiling(hi / 6) * 6);
        }
        InvalidateVisual();
    }

    private double Lr4(double f) => _bass ? RoomAnalysis.Lr4Db(f, _fc) : 0;
    private double Eq(double f) => _eqOn ? RoomAnalysis.EqDb(f, _bands) : 0;

    private double X(double f) => PadL + Math.Log(f / FLo) / Math.Log(FHi / FLo) * (ActualWidth - PadL - PadR);
    private double F(double x) => FLo * Math.Pow(FHi / FLo, Math.Clamp((x - PadL) / (ActualWidth - PadL - PadR), 0, 1));
    private double Y(double db) => PadT + (_yHi - Math.Clamp(db, _yLo - 60, _yHi + 60)) / (_yHi - _yLo) * (ActualHeight - PadT - PadB);
    private double DbPerPx => (_yHi - _yLo) / (ActualHeight - PadT - PadB);

    /// <summary>Where a band's handle sits: on the corrected curve if measured, else on the EQ curve.</summary>
    private Point Handle(int i)
    {
        var b = _bands[i];
        double y = _curve != null && TryCurveAt(b.Hz, out double c) ? c + Lr4(b.Hz) + Eq(b.Hz) : Lr4(b.Hz) + Eq(b.Hz);
        return new Point(X(b.Hz), Math.Clamp(Y(y), PadT, ActualHeight - PadB)); // stays grabbable when the curve runs off the plot
    }

    private bool TryCurveAt(double f, out double db)
    {
        db = 0;
        var c = _curve!;
        for (int i = 1; i < c.Hz.Length; i++)
        {
            if (c.Hz[i] < f) continue;
            if (!c.Valid[i] || !c.Valid[i - 1]) return false;
            double t = (f - c.Hz[i - 1]) / (c.Hz[i] - c.Hz[i - 1]);
            db = c.Db[i - 1] + t * (c.Db[i] - c.Db[i - 1]);
            return true;
        }
        return false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < PadL + PadR + 10 || h < PadT + PadB + 10) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        var divider = (Brush)FindResource("Divider");
        var faint = (Brush)FindResource("TextFaint");
        var muted = (Brush)FindResource("TextMuted");
        var accent = ((SolidColorBrush)FindResource("Accent")).Color;
        var accentBrush = new SolidColorBrush(accent);
        var grid = new Pen(divider, 1);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var face = new Typeface((FontFamily)FindResource("UiFont"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        FormattedText Label(string s, Brush b) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 10.5, b, dpi);

        // Grid: dB every 6 (0 dB stronger), frequencies.
        double step = _yHi - _yLo > 36 ? 12 : 6;
        for (double db = Math.Ceiling(_yLo / step) * step; db <= _yHi + 0.01; db += step) // always through 0 dB
        {
            double y = Math.Round(Y(db)) + 0.5;
            dc.DrawLine(Math.Abs(db) < 0.01 ? new Pen(faint, 1) : grid, new Point(PadL, y), new Point(w - PadR, y));
            var t = Label(db > 0 ? $"+{db:F0}" : $"{db:F0}", faint);
            dc.DrawText(t, new Point(PadL - 6 - t.Width, y - t.Height / 2));
        }
        foreach (double f in FreqTicks)
        {
            double x = Math.Round(X(f)) + 0.5;
            dc.DrawLine(grid, new Point(x, PadT), new Point(x, h - PadB));
            var t = Label(f.ToString(CultureInfo.InvariantCulture), faint);
            dc.DrawText(t, new Point(x - t.Width / 2, h - PadB + 3));
        }
        var hzText = Label("Hz", faint);
        dc.DrawText(hzText, new Point(w - PadR - hzText.Width, h - PadB + 3));
        if (_bass && _fc > FLo && _fc < FHi)
        {
            double x = Math.Round(X(_fc)) + 0.5;
            var dash = new Pen(faint, 1) { DashStyle = new DashStyle(new double[] { 2, 3 }, 0) };
            dc.DrawLine(dash, new Point(x, PadT), new Point(x, h - PadB));
        }

        // Curves are clipped to the plot area (a crossover slope runs off the bottom instead of piling up there).
        dc.PushClip(new RectangleGeometry(new Rect(PadL, PadT - 1, w - PadL - PadR, h - PadT - PadB + 2)));
        // Target: what the cuts aim for. Measured: the response's own trend (RoomAnalysis.Baseline) through the
        // crossover, never above the measured curve (nothing is boosted, so a dip is its own target; at a steep rise
        // the trend leans to the higher side and ran above the curve, which read as "bass missing here");
        // not measured: flat through the crossover.
        var targetPen = new Pen(muted, 1) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) };
        if (_curve != null) dc.DrawGeometry(null, targetPen, Trend(_curve));
        else dc.DrawGeometry(null, targetPen, Line(f => Lr4(f), _ => true));

        if (_curve != null)
        {
            var c = _curve;
            dc.DrawGeometry(null, new Pen(faint, 1.5) { LineJoin = PenLineJoin.Round }, Curve(c, f => 0));
            dc.DrawGeometry(null, new Pen(accentBrush, 2) { LineJoin = PenLineJoin.Round }, Curve(c, Eq));
        }
        else if (_bands.Count > 0)
        {
            // Not measured: show what the bands do on their own.
            dc.DrawGeometry(null, new Pen(accentBrush, 2) { LineJoin = PenLineJoin.Round }, Line(f => Lr4(f) + Eq(f), _ => true));
        }
        dc.Pop();
        if (_curve == null && _bands.Count == 0)
        {
            var t = Label("Not measured yet", muted);
            dc.DrawText(t, new Point(PadL + (X(50) - PadL - t.Width) / 2, Y(_yLo + (_yHi - _yLo) * 0.3) - t.Height / 2));
        }

        // Band handles.
        var bg = (Brush)FindResource("Surface");
        for (int i = 0; i < _bands.Count; i++)
        {
            var p = Handle(i);
            bool sel = i == _selected;
            if (sel) dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(60, accent.R, accent.G, accent.B)), null, p, 9, 9);
            dc.DrawEllipse(sel ? accentBrush : bg, new Pen(accentBrush, 1.5), p, 4.5, 4.5);
        }
    }

    /// <summary>Measured curve (+ crossover + extra), broken where the measurement was too noisy.</summary>
    private StreamGeometry Curve(RoomCurve c, Func<double, double> extra)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            bool open = false;
            for (int i = 0; i < c.Hz.Length; i++)
            {
                double f = c.Hz[i];
                if (!c.Valid[i] || f < FLo || f > FHi) { open = false; continue; }
                var p = new Point(X(f), Y(c.Db[i] + Lr4(f) + extra(f)));
                if (!open) { ctx.BeginFigure(p, false, false); open = true; }
                else ctx.LineTo(p, true, true);
            }
        }
        g.Freeze();
        return g;
    }

    private StreamGeometry Trend(RoomCurve c)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            bool open = false;
            for (int i = 0; i < c.Hz.Length && i < _baseline.Length; i++)
            {
                double f = c.Hz[i];
                if (double.IsNaN(_baseline[i]) || !c.Valid[i] || f < FLo || f > FHi) { open = false; continue; }
                var p = new Point(X(f), Y(Math.Min(_baseline[i], c.Db[i]) + Lr4(f)));
                if (!open) { ctx.BeginFigure(p, false, false); open = true; }
                else ctx.LineTo(p, true, true);
            }
        }
        g.Freeze();
        return g;
    }

    private StreamGeometry Line(Func<double, double> db, Func<double, bool> ok)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            bool open = false;
            for (double x = PadL; x <= ActualWidth - PadR + 0.01; x += 2)
            {
                double f = F(x);
                if (!ok(f)) { open = false; continue; }
                var p = new Point(x, Y(db(f)));
                if (!open) { ctx.BeginFigure(p, false, false); open = true; }
                else ctx.LineTo(p, true, true);
            }
        }
        g.Freeze();
        return g;
    }

    // ---------- dragging a band ----------

    private int HitBand(Point p)
    {
        int best = -1;
        double bestD = 12;
        for (int i = 0; i < _bands.Count; i++)
        {
            double d = (Handle(i) - p).Length;
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_drag >= 0 && e.LeftButton == MouseButtonState.Pressed)
        {
            double hz = Math.Clamp(F(p.X), 20, 250);
            double db = Math.Clamp(_dragDb0 + (_dragY0 - p.Y) * DbPerPx, PeakingEq.MinDb, PeakingEq.MaxDb);
            BandDragged?.Invoke(_drag, hz, db);
            return;
        }
        Cursor = HitBand(p) >= 0 ? Cursors.SizeAll : Cursors.Arrow;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        int i = HitBand(e.GetPosition(this));
        if (i < 0) return;
        BandPicked?.Invoke(i);
        _drag = i;
        _dragDb0 = _bands[i].Db;
        _dragY0 = e.GetPosition(this).Y;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag < 0) return;
        _drag = -1;
        ReleaseMouseCapture();
        DragEnded?.Invoke();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag >= 0) { _drag = -1; DragEnded?.Invoke(); }
    }
}
