using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BassSplit.UI;

/// <summary>
/// Segmented control / tab strip with an indicator that glides to the selected item.
/// Pill: filled indicator behind the label (accent, or neutral for items marked neutral).
/// Underline: a short accent bar under the label.
/// </summary>
internal sealed class SlidingSelector : Border
{
    public enum Look { Pill, PillSmall, Underline }

    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly Duration Glide = TimeSpan.FromMilliseconds(240);
    private static readonly Duration Fade = TimeSpan.FromMilliseconds(170);

    private readonly Look _look;
    private readonly Grid _root = new();
    private readonly Grid _cellsGrid = new();
    private readonly Canvas _layer = new() { IsHitTestVisible = false };
    private readonly Grid _indicator = new();
    private readonly Border _accentFill, _neutralFill;
    private readonly TranslateTransform _move = new();
    private readonly List<Cell> _cells = new();
    private readonly bool[] _neutral;
    private int _index = -1;
    private bool _placed;

    private sealed record Cell(Border Host, Border Hover, TextBlock Normal, TextBlock Selected);

    public event Action<int>? SelectionChanged;

    public SlidingSelector(Look look, string[] items, bool[]? neutral = null)
    {
        _look = look;
        _neutral = neutral ?? new bool[items.Length];
        Focusable = true;
        FocusVisualStyle = (Style)Application.Current.FindResource("FocusRing");
        SnapsToDevicePixels = true;

        bool pill = look != Look.Underline;
        double radius = look == Look.Pill ? 9 : 7;
        if (pill)
        {
            CornerRadius = new CornerRadius(radius);
            Padding = new Thickness(3);
            SetResourceReference(BackgroundProperty, "SurfaceAlt");
            SetResourceReference(BorderBrushProperty, "Stroke");
            BorderThickness = new Thickness(1);
            Height = look == Look.Pill ? 42 : 32;
        }

        _accentFill = new Border { CornerRadius = new CornerRadius(radius - 2) };
        _accentFill.SetResourceReference(Border.BackgroundProperty, pill ? "Accent" : "Accent");
        _neutralFill = new Border { CornerRadius = new CornerRadius(radius - 2), Opacity = 0, BorderThickness = new Thickness(1) };
        _neutralFill.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        _neutralFill.SetResourceReference(Border.BorderBrushProperty, "StrokeStrong");
        if (pill)
        {
            _accentFill.Effect = new System.Windows.Media.Effects.DropShadowEffect
            { BlurRadius = 8, ShadowDepth = 1, Direction = 270, Opacity = 0.25, Color = Colors.Black };
        }
        else
        {
            _accentFill.CornerRadius = new CornerRadius(1.5);
        }
        _indicator.Children.Add(_neutralFill);
        _indicator.Children.Add(_accentFill);
        _indicator.RenderTransform = _move;
        _indicator.Opacity = 0;
        _layer.Children.Add(_indicator);

        for (int i = 0; i < items.Length; i++)
        {
            _cellsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = pill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            double fs = look == Look.Pill ? 13.5 : look == Look.PillSmall ? 12.5 : 13.5;
            var normal = new TextBlock { Text = items[i], FontSize = fs, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            normal.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            var selected = new TextBlock
            {
                Text = items[i], FontSize = fs, Opacity = 0,
                FontWeight = pill ? FontWeights.SemiBold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            selected.SetResourceReference(TextBlock.ForegroundProperty, pill && !_neutral[i] ? "OnAccent" : "Text");
            var hover = new Border { CornerRadius = new CornerRadius(pill ? radius - 2 : 6), Opacity = 0 };
            hover.SetResourceReference(Border.BackgroundProperty, "Hover");
            var content = new Grid();
            content.Children.Add(normal);
            content.Children.Add(selected);
            var hostGrid = new Grid();
            hostGrid.Children.Add(hover);
            hostGrid.Children.Add(content);
            if (!pill) content.Margin = new Thickness(12, 0, 12, 0);
            var host = new Border
            {
                Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = hostGrid,
                Padding = pill ? new Thickness(0) : new Thickness(0, 6, 0, 12),
                Margin = !pill && i > 0 ? new Thickness(4, 0, 0, 0) : new Thickness(0),
            };
            Grid.SetColumn(host, i);
            int idx = i;
            var cell = new Cell(host, hover, normal, selected);
            host.MouseLeftButtonDown += (_, e) => { Select(idx, true); e.Handled = true; };
            host.MouseEnter += (_, _) => Hover(cell, idx, true);
            host.MouseLeave += (_, _) => Hover(cell, idx, false);
            _cells.Add(cell);
            _cellsGrid.Children.Add(host);
        }
        if (!pill) _cellsGrid.HorizontalAlignment = HorizontalAlignment.Left;

        _root.Children.Add(_layer);
        _root.Children.Add(_cellsGrid);
        Child = _root;
        _cellsGrid.SizeChanged += (_, _) => Place(false);
        KeyDown += OnKey;
    }

    public int SelectedIndex
    {
        get => _index;
        set => Select(value, false);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        int n = _cells.Count;
        if (e.Key is Key.Left or Key.Up) { Select((_index - 1 + n) % n, true); e.Handled = true; }
        else if (e.Key is Key.Right or Key.Down) { Select((_index + 1) % n, true); e.Handled = true; }
    }

    private void Hover(Cell c, int idx, bool on)
    {
        bool show = on && idx != _index;
        c.Hover.BeginAnimation(OpacityProperty, new DoubleAnimation(show ? 1 : 0, show ? Fade : TimeSpan.FromMilliseconds(220)));
        if (idx != _index) c.Normal.SetResourceReference(TextBlock.ForegroundProperty, on ? "Text" : "TextMuted");
    }

    private void Select(int i, bool user)
    {
        if (i < 0 || i >= _cells.Count || i == _index) return;
        int old = _index;
        _index = i;
        for (int k = 0; k < _cells.Count; k++)
        {
            var c = _cells[k];
            bool sel = k == i;
            c.Selected.BeginAnimation(OpacityProperty, new DoubleAnimation(sel ? 1 : 0, Fade));
            c.Normal.BeginAnimation(OpacityProperty, new DoubleAnimation(sel ? 0 : 1, Fade));
            if (sel) c.Hover.BeginAnimation(OpacityProperty, new DoubleAnimation(0, Fade));
            c.Normal.SetResourceReference(TextBlock.ForegroundProperty, !sel && c.Host.IsMouseOver ? "Text" : "TextMuted");
        }
        bool neutral = _neutral[i];
        _accentFill.BeginAnimation(OpacityProperty, new DoubleAnimation(neutral ? 0 : 1, Glide));
        _neutralFill.BeginAnimation(OpacityProperty, new DoubleAnimation(neutral ? 1 : 0, Glide));
        Place(old >= 0 && _placed && IsLoaded);
        if (user) SelectionChanged?.Invoke(i);
    }

    private void Place(bool animate)
    {
        if (_index < 0 || _cellsGrid.ActualWidth <= 0) return;
        var cell = _cells[_index];
        var host = cell.Host;
        Point p = host.TranslatePoint(new Point(0, 0), _cellsGrid);
        double x, w, h, y;
        if (_look == Look.Underline)
        {
            w = 18;
            h = 3;
            x = p.X + (host.ActualWidth - w) / 2;
            y = _cellsGrid.ActualHeight - h;
        }
        else
        {
            w = host.ActualWidth;
            h = _cellsGrid.ActualHeight;
            x = p.X;
            y = 0;
        }
        _indicator.Height = h;
        Canvas.SetTop(_indicator, y);
        if (animate)
        {
            _move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, Glide) { EasingFunction = Ease });
            _indicator.BeginAnimation(WidthProperty, new DoubleAnimation(w, Glide) { EasingFunction = Ease });
        }
        else
        {
            _move.BeginAnimation(TranslateTransform.XProperty, null);
            _indicator.BeginAnimation(WidthProperty, null);
            _move.X = x;
            _indicator.Width = w;
        }
        if (!_placed) { _placed = true; _indicator.Opacity = 1; }
    }
}
