using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BassSplit.Audio;

namespace BassSplit.UI;

/// <summary>The Room correction page (from Settings): graph, on/off, band editor, measurement.</summary>
public partial class MainWindow
{
    private const double BandHzLo = 20, BandHzHi = 250;
    private readonly RoomGraph _roomGraph = new();
    private int _band = -1;            // selected band
    private bool _roomLoading;

    private void InitRoom()
    {
        RoomGraphHost.Child = _roomGraph;
        _roomGraph.BandPicked += i => { _band = i; RefreshRoom(); };
        _roomGraph.BandDragged += (i, hz, db) =>
        {
            if (i >= _app.Settings.RoomEq.Count) return;
            var b = _app.Settings.RoomEq[i];
            b.Hz = Math.Round(hz, 1);
            b.Db = Math.Round(db * 2) / 2;
            _band = i;
            _app.Changed();
        };
        RoomEqToggle.Click += (_, _) => { _app.Settings.RoomEqEnabled = RoomEqToggle.IsChecked == true; _app.Changed(); };
        BandHzSlider.ValueChanged += (_, e) => EditBand(b => b.Hz = Math.Round(SliderToHz(e.NewValue), 1));
        BandDbSlider.ValueChanged += (_, e) => EditBand(b => b.Db = -e.NewValue); // the slider shows the depth: fill = how much is cut
        BandQSlider.ValueChanged += (_, e) => EditBand(b => b.Q = Math.Round(SliderToQ(e.NewValue), 2));
        BandRemove.Click += (_, _) =>
        {
            if (_band < 0 || _band >= _app.Settings.RoomEq.Count) return;
            _app.Settings.RoomEq.RemoveAt(_band);
            _band = Math.Min(_band, _app.Settings.RoomEq.Count - 1);
            _app.Changed();
        };
        MeasureButton.Click += (_, _) => _ = _app.Room.MeasureAsync(verify: false);
        VerifyButton.Click += (_, _) => _ = _app.Room.MeasureAsync(verify: true);
        MicCombo.SelectionChanged += (_, _) =>
        {
            if (_roomLoading || MicCombo.SelectedItem is not DeviceItem it) return;
            _app.Settings.Mic = it.Ref.Id.Length == 0 ? null : it.Ref;
            _app.Changed();
        };
        MicCombo.PreviewMouseLeftButtonDown += (_, _) => { if (!MicCombo.IsDropDownOpen) LoadMics(); };
        PageRoom.PreviewMouseWheel += (_, e) =>
        {
            if (MicCombo.IsDropDownOpen) return;
            PageRoom.ScrollToVerticalOffset(PageRoom.VerticalOffset - e.Delta * 0.5);
            e.Handled = true;
        };
        _app.Room.Changed += () => { if (_page == RoomPage) RefreshRoom(); };
        _app.StatusUpdated += UpdateRoomButtonNote;
        UpdateRoomButtonNote();
    }

    private static double SliderToHz(double v) => BandHzLo * Math.Pow(BandHzHi / BandHzLo, v);
    private static double HzToSlider(double hz) => Math.Log(Math.Clamp(hz, BandHzLo, BandHzHi) / BandHzLo) / Math.Log(BandHzHi / BandHzLo);
    // Width slider: left = narrow (high Q), right = wide (low Q), so the fill grows with the width.
    private static double SliderToQ(double v) => PeakingEq.MinQ * Math.Pow(PeakingEq.MaxQ / PeakingEq.MinQ, 1 - v);
    private static double QToSlider(double q) => 1 - Math.Log(Math.Clamp(q, PeakingEq.MinQ, PeakingEq.MaxQ) / PeakingEq.MinQ) / Math.Log(PeakingEq.MaxQ / PeakingEq.MinQ);

    private void EditBand(Action<EqBand> change)
    {
        if (_roomLoading || _band < 0 || _band >= _app.Settings.RoomEq.Count) return;
        change(_app.Settings.RoomEq[_band]);
        _app.Changed();
    }

    private void LoadRoom()
    {
        if (_band >= _app.Settings.RoomEq.Count) _band = -1;
        if (_band < 0 && _app.Settings.RoomEq.Count > 0) _band = 0;
        LoadMics();
        RefreshRoom();
    }

    private void LoadMics()
    {
        bool was = _roomLoading;
        _roomLoading = true;
        try
        {
            var items = new List<DeviceItem> { new(new DeviceRef("", "", "Windows default microphone"), false) };
            DeviceItem sel = items[0];
            var want = _app.Settings.Mic;
            foreach (var d in DeviceCatalog.ListCapture())
            {
                var it = new DeviceItem(d, false);
                items.Add(it);
                if (want != null && (d.Id == want.Id || (sel == items[0] && DeviceCatalog.SameName(d, want)))) sel = it;
            }
            if (want != null && sel == items[0]) { sel = new DeviceItem(want, true); items.Add(sel); }
            MicCombo.ItemsSource = items;
            MicCombo.SelectedItem = sel;
        }
        catch { }
        finally { _roomLoading = was; }
    }

    /// <summary>Everything on the page from the settings and the measurement state.</summary>
    private void RefreshRoom()
    {
        var s = _app.Settings;
        var room = _app.Room;
        var bands = s.RoomEq;
        if (_band >= bands.Count) _band = bands.Count - 1;
        bool was = _roomLoading;
        _roomLoading = true;
        try
        {
            RoomEqToggle.IsChecked = s.RoomEqEnabled;
            bool bass = s.Mode != SplitMode.Full;
            _roomGraph.Set(s.RoomMeasurement, bands, s.RoomEqEnabled, bass, s.CrossoverHz, _band);
            var m = s.RoomMeasurement;
            RoomGraphNote.Text = m == null ? "" : $"Measured {When(m.When)}";
            RoomGraphNote.ToolTip = m == null ? null : $"Mic: {m.Mic}. Signal {m.SnrDb:F0} dB above the room noise.";

            BuildChips(bands);
            bool has = _band >= 0;
            BandEditor.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            BandEditor.Opacity = s.RoomEqEnabled ? 1 : 0.5;
            if (has)
            {
                var b = bands[_band];
                if (Math.Abs(SliderToHz(BandHzSlider.Value) - b.Hz) > 0.05) BandHzSlider.Value = HzToSlider(b.Hz);
                if (Math.Abs(BandDbSlider.Value + b.Db) > 0.01) BandDbSlider.Value = -b.Db;
                if (Math.Abs(SliderToQ(BandQSlider.Value) - b.Q) > 0.005) BandQSlider.Value = QToSlider(b.Q);
                BandHzValue.Text = $"{b.Hz:F0} Hz";
                BandDbValue.Text = $"{b.Db:F1} dB";
                BandQValue.Text = b.Q >= 10 ? $"narrow · Q {b.Q:F0}" : b.Q < 1.5 ? $"wide · Q {b.Q:F1}" : $"Q {b.Q:F1}";
            }
            NoBandsNote.Text = bands.Count > 0 ? ""
                : m != null ? "No cuts: your room adds no peak worth cutting here. Add one by hand if a note still booms."
                : "Measure your room below, or add a cut by hand.";
            NoBandsNote.Visibility = NoBandsNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            // Measurement
            bool busy = room.Measuring;
            MeasureButton.IsEnabled = VerifyButton.IsEnabled = !busy;
            VerifyButton.Visibility = bands.Count > 0 && s.RoomEqEnabled ? Visibility.Visible : Visibility.Collapsed;
            MeasureLabel.Text = busy ? "Measuring…" : m == null ? "Measure" : "Measure again";
            MicCombo.IsEnabled = !busy;
            RoomProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (busy) RoomProgressFill.Width = Math.Max(0, RoomProgress.ActualWidth * room.Progress);
            string msg = busy ? (room.Progress >= 1 ? "Working it out…" : "Listening… keep quiet for a few seconds.") : room.Message;
            if (RoomMessage.Text != msg) RoomMessage.Text = msg;
            RoomMessage.Visibility = msg.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            RoomMessage.SetResourceReference(TextBlock.ForegroundProperty, !busy && room.MessageIsProblem ? "Warning" : "TextMuted");
        }
        finally { _roomLoading = was; }
        UpdateRoomButtonNote();
    }

    private static string When(DateTime t) =>
        t.Date == DateTime.Today ? "today " + t.ToString("HH:mm", CultureInfo.InvariantCulture)
        : t.Date == DateTime.Today.AddDays(-1) ? "yesterday"
        : t.ToString("d MMM", CultureInfo.InvariantCulture);

    private void BuildChips(List<EqBand> bands)
    {
        BandChips.Children.Clear();
        for (int i = 0; i < bands.Count; i++)
        {
            int k = i;
            BandChips.Children.Add(Chip($"{bands[i].Hz:F0} Hz", i == _band, () => { _band = k; RefreshRoom(); }, $"Cut {bands[i].Db:F1} dB at {bands[i].Hz:F0} Hz"));
        }
        if (bands.Count < PeakingEq.MaxBands)
            BandChips.Children.Add(Chip("+ Add", false, AddBand, "Add a cut by hand"));
    }

    private Border Chip(string text, bool selected, Action click, string tip)
    {
        var t = new TextBlock { Text = text, FontSize = 12, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal };
        t.SetResourceReference(TextBlock.ForegroundProperty, selected ? "Accent" : "Text");
        var b = new Border
        {
            CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 3, 9, 4), Margin = new Thickness(0, 0, 6, 4),
            BorderThickness = new Thickness(1), Child = t, Cursor = Cursors.Hand, ToolTip = tip,
        };
        b.SetResourceReference(Border.BackgroundProperty, selected ? "AccentSoft" : "SurfaceAlt");
        b.SetResourceReference(Border.BorderBrushProperty, selected ? "Accent" : "StrokeStrong");
        b.MouseLeftButtonUp += (_, e) => { click(); e.Handled = true; };
        return b;
    }

    /// <summary>A new cut: at the highest peak still standing if measured, else a gentle one at 50 Hz.</summary>
    private void AddBand()
    {
        var s = _app.Settings;
        if (s.RoomEq.Count >= PeakingEq.MaxBands) return;
        var band = new EqBand(50, -3, 4);
        if (s.RoomMeasurement is { } c)
        {
            var (lo, hi) = _app.Room.FitRange();
            double best = double.NegativeInfinity;
            var bl = RoomAnalysis.Baseline(c);
            for (int i = 0; i < c.Hz.Length; i++)
            {
                if (!c.Valid[i] || double.IsNaN(bl[i]) || c.Hz[i] < lo || c.Hz[i] > hi) continue;
                double v = c.Db[i] - bl[i] + RoomAnalysis.EqDb(c.Hz[i], s.RoomEq);
                if (v > best) { best = v; band.Hz = Math.Round(c.Hz[i], 1); }
            }
            if (best > 1) band.Db = -Math.Round(Math.Min(best, 12) * 2) / 2;
        }
        s.RoomEq.Add(band);
        _band = s.RoomEq.Count - 1;
        _app.Changed();
    }

    private void UpdateRoomButtonNote()
    {
        var s = _app.Settings;
        string t = s.RoomEq.Count == 0 ? (s.RoomMeasurement == null ? "Measure your room, tame boomy bass" : "Measured · no cuts needed")
            : !s.RoomEqEnabled ? $"Off · {s.RoomEq.Count} cut{(s.RoomEq.Count == 1 ? "" : "s")} saved"
            : $"On · {string.Join(", ", s.RoomEq.Select(b => $"{b.Hz:F0} Hz"))}";
        if (RoomButtonNote.Text != t) RoomButtonNote.Text = t;
    }
}
