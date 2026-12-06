using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ID14.Panel;

static class Theme
{
    public static readonly Brush Bg = Hex("#17181b"), Panel = Hex("#1f2124"), Strip = Hex("#26282c"), StripAlt = Hex("#2b2e33"),
        Line = Hex("#3a3d43"), Text = Hex("#dfe1e5"), Dim = Hex("#8a8f98"), Faint = Hex("#5c6068"), Accent = Hex("#e8a23a"),
        Solo = Hex("#e8c93a"), Mute = Hex("#d9483b"), Link = Hex("#4aa3df"), Green = Hex("#46c46e"), Well = Hex("#111214"),
        // channel type colours, as in the iD mixer: analogue blue, digital green, DAW purple
        Analogue = Hex("#3d8fe0"), Digital = Hex("#3fb36b"), Daw = Hex("#9a6be0"),
        Tape = Hex("#e8e0c4"), TapeInk = Hex("#23201a");
    public static SolidColorBrush Hex(string h) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(h)); b.Freeze(); return b; }
    public static readonly Typeface Face = new("Segoe UI Semibold");
}

/// <summary>Where hovered controls report their current value (the iD mixer's "parameter info box").</summary>
static class Hover
{
    public static event Action<string>? Show;
    /// <summary>Shows a one-off message in the info line.</summary>
    public static void Say(string text) => Show?.Invoke(text);
    public static void Attach(FrameworkElement e, Func<string> text)
    {
        e.MouseEnter += (_, _) => Show?.Invoke(text());
        e.MouseLeave += (_, _) => Show?.Invoke("");
        e.PreviewMouseMove += (_, me) => { if (me.LeftButton == MouseButtonState.Pressed) Show?.Invoke(text()); };
        e.PreviewMouseWheel += (_, _) => e.Dispatcher.BeginInvoke(() => Show?.Invoke(text()));
    }
}

/// <summary>Fader taper: position 0..1 &lt;-&gt; dB, -inf at the bottom, 0 dB at 75 % (or at the top when max is 0 dB).</summary>
static class Taper
{
    static readonly (double pos, double db)[] T = { (0, -96), (0.05, -60), (0.25, -36), (0.5, -15), (0.75, 0), (1, 6) };
    static double Scale(double max) => max >= 6 ? 1 : 0.75;
    public static double ToDb(double p, double max = 6)
    {
        p = Math.Clamp(p, 0, 1) * Scale(max);
        for (int i = 1; i < T.Length; i++)
            if (p <= T[i].pos) return T[i - 1].db + (p - T[i - 1].pos) / (T[i].pos - T[i - 1].pos) * (T[i].db - T[i - 1].db);
        return 6;
    }
    public static double ToPos(double db, double max = 6)
    {
        db = Math.Clamp(db, -96, max);
        for (int i = 1; i < T.Length; i++)
            if (db <= T[i].db) return (T[i - 1].pos + (db - T[i - 1].db) / (T[i].db - T[i - 1].db) * (T[i].pos - T[i - 1].pos)) / Scale(max);
        return 1;
    }
    public static string Label(double db) => db <= -95.9 ? "-∞" : db.ToString(db > -10 && db < 10 ? "+0.0;-0.0;0.0" : "+0;-0;0", CultureInfo.InvariantCulture);
    public static string Pan(double p) => Math.Abs(p) < 0.005 ? "C" : p < 0 ? $"L{Math.Round(-p * 100)}" : $"R{Math.Round(p * 100)}";
}

/// <summary>
/// Vertical fader with an optional level meter and peak hold. Double-click or Alt+click resets to 0 dB;
/// wheel steps 1 dB (Shift: 0.1 dB); Shift+drag is fine control. Clicking the meter clears its peak.
/// </summary>
sealed class Fader : FrameworkElement
{
    double _pos = 0.75, _meter, _peak;
    bool _drag; double _dragStartY, _dragStartPos;
    public event Action<double>? Changed;           // dB
    public event Action? PeakClearRequested;        // Alt+click on the meter: clear every peak
    public bool Dragging => _drag;
    public bool ShowMeter { get; set; } = true;
    public double MaxDb { get; set; } = 6;

    public double Db
    {
        get => Taper.ToDb(_pos, MaxDb);
        set { if (!_drag) { _pos = Taper.ToPos(value, MaxDb); InvalidateVisual(); } }
    }
    /// <summary>Meter level 0..1.</summary>
    public double Meter
    {
        set
        {
            if (value > _peak) _peak = value;
            if (Math.Abs(value - _meter) > 0.004) { _meter = value; InvalidateVisual(); }
        }
    }
    public void ClearPeak() { _peak = 0; InvalidateVisual(); }

    public Fader() { Width = 46; Height = 250; Cursor = Cursors.SizeNS; Focusable = true; }

    const double Pad = 12;
    double TrackH => ActualHeight - 2 * Pad;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));
        double cx = ShowMeter ? w * 0.38 : w / 2;
        dc.DrawRoundedRectangle(Theme.Well, null, new Rect(cx - 2, Pad, 4, TrackH), 2, 2);
        var tick = new Pen(Theme.Line, 1);
        foreach (var db in new[] { 6, 0, -6, -12, -24, -36, -60 })
        {
            if (db > MaxDb) continue;
            double y = Pad + (1 - Taper.ToPos(db, MaxDb)) * TrackH;
            dc.DrawLine(db == 0 ? new Pen(Theme.Dim, 1) : tick, new Point(cx - 11, y), new Point(cx - 6, y));
        }
        if (ShowMeter)
        {
            var mr = new Rect(w - 9, Pad, 5, TrackH);
            dc.DrawRectangle(Theme.Well, null, mr);
            double mh = Math.Clamp(_meter, 0, 1) * TrackH;
            var grad = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromRgb(0x46, 0xc4, 0x6e), 0), new(Color.FromRgb(0x46, 0xc4, 0x6e), 0.7),
                new(Color.FromRgb(0xe8, 0xc9, 0x3a), 0.88), new(Color.FromRgb(0xd9, 0x48, 0x3b), 1)
            }, new Point(0, 1), new Point(0, 0));
            dc.PushClip(new RectangleGeometry(new Rect(mr.X, mr.Bottom - mh, mr.Width, mh)));
            dc.DrawRectangle(grad, null, mr);
            dc.Pop();
            if (_peak > 0.01)
            {
                double py = mr.Bottom - Math.Clamp(_peak, 0, 1) * TrackH;
                dc.DrawRectangle(_peak >= 0.995 ? Theme.Mute : Theme.Text, null, new Rect(mr.X, py, mr.Width, 2));
            }
        }
        double cy = Pad + (1 - _pos) * TrackH;
        var cap = new Rect(cx - 13, cy - 9, 26, 18);
        dc.DrawRoundedRectangle(new LinearGradientBrush(Color.FromRgb(0x5a, 0x5e, 0x66), Color.FromRgb(0x33, 0x36, 0x3b), 90), new Pen(Brushes.Black, 1), cap, 3, 3);
        dc.DrawLine(new Pen(IsEnabled ? Theme.Accent : Theme.Faint, 2), new Point(cap.Left + 3, cy), new Point(cap.Right - 3, cy));
    }

    void Set(double pos) { _pos = Math.Clamp(pos, 0, 1); InvalidateVisual(); Changed?.Invoke(Db); }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        if (ShowMeter && p.X >= ActualWidth - 12)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) PeakClearRequested?.Invoke(); else ClearPeak();
            e.Handled = true; return;
        }
        if (e.ClickCount == 2 || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) { Set(Taper.ToPos(0, MaxDb)); e.Handled = true; return; }
        _drag = true; _dragStartY = p.Y; _dragStartPos = _pos;
        double cy = Pad + (1 - _pos) * TrackH;
        if (Math.Abs(_dragStartY - cy) > 12) { Set(1 - (_dragStartY - Pad) / TrackH); _dragStartPos = _pos; }
        CaptureMouse(); Focus(); e.Handled = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_drag) return;
        double fine = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0.2 : 1;
        Set(_dragStartPos - (e.GetPosition(this).Y - _dragStartY) / TrackH * fine);
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { _drag = false; ReleaseMouseCapture(); }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        double db = Db + Math.Sign(e.Delta) * (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0.1 : 1);
        if (Db <= -95.9 && e.Delta > 0) db = -60;
        Set(Taper.ToPos(Math.Clamp(db, -96, MaxDb), MaxDb)); e.Handled = true;
    }
}

/// <summary>
/// Rotary knob: drag vertically, wheel, double-click or Alt+click resets to <see cref="Default"/>.
/// With <see cref="Tapered"/> the value is in dB and follows the fader taper (top = <see cref="Max"/>).
/// </summary>
sealed class Knob : FrameworkElement
{
    double _v; bool _drag; double _y0, _p0;
    public double Min { get; set; } = -1;
    public double Max { get; set; } = 1;
    public double Default { get; set; }
    public bool Bipolar { get; set; } = true;
    public bool Tapered { get; set; }
    public Brush Arc { get; set; } = Theme.Accent;
    public event Action<double>? Changed;
    public bool Dragging => _drag;
    public double Value { get => _v; set { if (!_drag) { _v = Math.Clamp(value, Min, Max); InvalidateVisual(); } } }

    public Knob(double size = 34) { Width = size; Height = size; Cursor = Cursors.SizeNS; }

    double Pos(double v) => Tapered ? Taper.ToPos(v, Max) : (v - Min) / (Max - Min);
    double Val(double p) => Tapered ? Taper.ToDb(p, Max) : Min + Math.Clamp(p, 0, 1) * (Max - Min);

    protected override void OnRender(DrawingContext dc)
    {
        double r = Math.Min(ActualWidth, ActualHeight) / 2 - 2;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        dc.DrawEllipse(Brushes.Transparent, null, c, r + 2, r + 2);
        double a0 = 135, span = 270, frac = Math.Clamp(Pos(_v), 0, 1);
        double stroke = r > 20 ? 4 : 3;
        DrawArc(dc, c, r, a0, a0 + span, new Pen(Theme.Line, stroke));
        double from = Bipolar ? a0 + span / 2 : a0, to = a0 + span * frac;
        if (Math.Abs(to - from) > 0.5) DrawArc(dc, c, r, Math.Min(from, to), Math.Max(from, to), new Pen(IsEnabled ? Arc : Theme.Faint, stroke));
        dc.DrawEllipse(new LinearGradientBrush(Color.FromRgb(0x4a, 0x4e, 0x55), Color.FromRgb(0x2a, 0x2c, 0x30), 90), new Pen(Brushes.Black, 1), c, r - stroke - 1, r - stroke - 1);
        double a = (a0 + span * frac) * Math.PI / 180, inner = r * 0.35, outer = r - stroke - 3;
        dc.DrawLine(new Pen(IsEnabled ? Theme.Text : Theme.Faint, r > 20 ? 3 : 2), new Point(c.X + Math.Cos(a) * inner, c.Y + Math.Sin(a) * inner), new Point(c.X + Math.Cos(a) * outer, c.Y + Math.Sin(a) * outer));
    }

    static void DrawArc(DrawingContext dc, Point c, double r, double a1, double a2, Pen pen)
    {
        Point P(double deg) => new(c.X + r * Math.Cos(deg * Math.PI / 180), c.Y + r * Math.Sin(deg * Math.PI / 180));
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(P(a1), false, false);
            ctx.ArcTo(P(a2), new Size(r, r), 0, a2 - a1 > 180, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, pen, g);
    }

    void Set(double v) { _v = Math.Clamp(v, Min, Max); InvalidateVisual(); Changed?.Invoke(_v); }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) { Set(Default); e.Handled = true; return; }
        _drag = true; _y0 = e.GetPosition(this).Y; _p0 = Pos(_v); CaptureMouse(); e.Handled = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_drag) return;
        double fine = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0.2 : 1;
        Set(Val(_p0 - (e.GetPosition(this).Y - _y0) / 160 * fine));
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { _drag = false; ReleaseMouseCapture(); }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0.005 : 0.025;
        Set(Val(Pos(_v) + Math.Sign(e.Delta) * step)); e.Handled = true;
    }
}

/// <summary>Small latching button. <see cref="Clicked"/> carries the keyboard modifiers.</summary>
sealed class Toggle : Border
{
    bool _on;
    readonly TextBlock _t;
    readonly Brush _onBrush;
    public event Action<bool>? Changed;
    /// <summary>Raised instead of toggling when set: lets the owner implement Ctrl+click behaviours.</summary>
    public Func<ModifierKeys, bool>? Intercept { get; set; }
    public bool IsOn { get => _on; set { _on = value; Paint(); } }
    public string Text { get => _t.Text; set => _t.Text = value; }

    public Toggle(string text, Brush onBrush, double width = 40, double height = 20)
    {
        _onBrush = onBrush;
        _t = new TextBlock { Text = text, FontSize = 10, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Child = _t; Width = width; Height = height; CornerRadius = new CornerRadius(3); Margin = new Thickness(2);
        BorderThickness = new Thickness(1); Cursor = Cursors.Hand;
        MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (!IsEnabled) return;
            if (Intercept?.Invoke(Keyboard.Modifiers) == true) return;
            IsOn = !_on; Changed?.Invoke(_on);
        };
        IsEnabledChanged += (_, _) => Paint();
        Paint();
    }
    void Paint()
    {
        Background = _on && IsEnabled ? _onBrush : Theme.Hex("#1d1e21");
        BorderBrush = _on && IsEnabled ? _onBrush : Theme.Line;
        _t.Foreground = !IsEnabled ? Theme.Faint : _on ? Brushes.Black : Theme.Dim;
        Opacity = IsEnabled ? 1 : 0.55;
    }
}

/// <summary>Radio group of <see cref="Toggle"/>s.</summary>
sealed class Segments<T> : WrapPanel where T : notnull
{
    readonly List<(T value, Toggle t)> _items = new();
    public event Action<T>? Selected;
    public Segments(IEnumerable<(T value, string text)> items, Brush on, double width = 56)
    {
        foreach (var (v, text) in items)
        {
            var t = new Toggle(text, on, width);
            t.Intercept = _ => { Select(v); Selected?.Invoke(v); return true; };
            _items.Add((v, t)); Children.Add(t);
        }
    }
    public void Select(T? v) { foreach (var (value, t) in _items) t.IsOn = v is not null && value.Equals(v); }
    public Toggle this[T v] => _items.First(i => i.value.Equals(v)).t;
}

/// <summary>Console-tape scribble strip: double-click to rename (up to 8 characters).</summary>
sealed class TapeLabel : Border
{
    readonly TextBlock _t;
    TextBox? _edit;
    public event Action<string>? Renamed;
    public string Text { get => _t.Text; set { if (_edit == null) _t.Text = value; } }

    public TapeLabel()
    {
        Background = Theme.Tape; CornerRadius = new CornerRadius(1); Height = 22; Margin = new Thickness(0, 2, 0, 4);
        RenderTransformOrigin = new Point(0.5, 0.5); RenderTransform = new RotateTransform(-0.8);
        _t = new TextBlock { Foreground = Theme.TapeInk, FontFamily = new FontFamily("Segoe Print, Ink Free, Segoe UI"), FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Child = _t; ToolTip = "Double-click to rename";
        MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) { BeginEdit(); e.Handled = true; } };
    }

    void BeginEdit()
    {
        _edit = new TextBox { Text = _t.Text, MaxLength = 8, FontSize = 11, FontWeight = FontWeights.Bold, Background = Theme.Tape, Foreground = Theme.TapeInk, BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        Child = _edit;
        _edit.SelectAll(); _edit.Focus(); Keyboard.Focus(_edit);
        void Commit(bool keep)
        {
            if (_edit == null) return;
            var v = _edit.Text.Trim(); _edit = null; Child = _t;
            if (keep && v.Length > 0 && v != _t.Text) { _t.Text = v; Renamed?.Invoke(v); }
        }
        _edit.KeyDown += (_, k) => { if (k.Key == Key.Enter) Commit(true); else if (k.Key == Key.Escape) Commit(false); };
        _edit.LostKeyboardFocus += (_, _) => Commit(true);
    }
}

/// <summary>Status lamp: green / amber / red / off.</summary>
sealed class Led : FrameworkElement
{
    Brush _b = Theme.Faint;
    public Brush Color { get => _b; set { _b = value; InvalidateVisual(); } }
    public Led(double size = 10) { Width = size; Height = size; }
    protected override void OnRender(DrawingContext dc)
    {
        double r = Math.Min(ActualWidth, ActualHeight) / 2;
        dc.DrawEllipse(_b, new Pen(Brushes.Black, 1), new Point(ActualWidth / 2, ActualHeight / 2), r - 0.5, r - 0.5);
    }
}

/// <summary>Output icon (speaker or headphones). Click toggles mute; muted draws white, as in the iD mixer.</summary>
sealed class OutputIcon : FrameworkElement
{
    readonly bool _phones;
    bool _muted;
    public event Action<bool>? MuteChanged;
    public bool Muted { get => _muted; set { _muted = value; InvalidateVisual(); } }
    public OutputIcon(bool phones) { _phones = phones; Width = 34; Height = 30; Cursor = Cursors.Hand; IsEnabledChanged += (_, _) => InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        var bg = _muted && IsEnabled ? Brushes.White : Theme.Hex("#1d1e21");
        var fg = !IsEnabled ? Theme.Faint : _muted ? Brushes.Black : Theme.Text;
        dc.DrawRoundedRectangle(bg, new Pen(Theme.Line, 1), new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), 4, 4);
        var pen = new Pen(fg, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        double cx = ActualWidth / 2, cy = ActualHeight / 2;
        if (_phones)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(cx - 8, cy + 3), false, false);
                c.ArcTo(new Point(cx + 8, cy + 3), new Size(8, 8), 0, false, SweepDirection.Clockwise, true, true);
            }
            dc.DrawGeometry(null, pen, g);
            dc.DrawRoundedRectangle(fg, null, new Rect(cx - 10, cy + 1, 4, 8), 1.5, 1.5);
            dc.DrawRoundedRectangle(fg, null, new Rect(cx + 6, cy + 1, 4, 8), 1.5, 1.5);
        }
        else
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(cx - 9, cy - 3), true, true);
                c.LineTo(new Point(cx - 5, cy - 3), true, true);
                c.LineTo(new Point(cx, cy - 8), true, true);
                c.LineTo(new Point(cx, cy + 8), true, true);
                c.LineTo(new Point(cx - 5, cy + 3), true, true);
                c.LineTo(new Point(cx - 9, cy + 3), true, true);
            }
            dc.DrawGeometry(fg, null, g);
            if (_muted) { dc.DrawLine(pen, new Point(cx + 3, cy - 4), new Point(cx + 9, cy + 4)); dc.DrawLine(pen, new Point(cx + 9, cy - 4), new Point(cx + 3, cy + 4)); }
            else
            {
                var w = new StreamGeometry();
                using (var c = w.Open())
                {
                    c.BeginFigure(new Point(cx + 3, cy - 4), false, false);
                    c.ArcTo(new Point(cx + 3, cy + 4), new Size(5, 5), 0, false, SweepDirection.Clockwise, true, true);
                    c.BeginFigure(new Point(cx + 6, cy - 7), false, false);
                    c.ArcTo(new Point(cx + 6, cy + 7), new Size(9, 9), 0, false, SweepDirection.Clockwise, true, true);
                }
                dc.DrawGeometry(null, pen, w);
            }
        }
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!IsEnabled) return;
        Muted = !_muted; MuteChanged?.Invoke(_muted);
    }
}
