using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
namespace NovaTune;

public sealed class VfPoint
{
    public int Index { get; init; }
    public double Mv { get; init; }
    public double BaseMhz { get; init; }   // stock frequency at this voltage
    public double TargetMhz { get; set; }  // edited frequency at this voltage
    public bool Editable { get; init; } = true;
    public int CurrentDeltaKHz { get; init; }
}

public static class VfMath
{
    // Classic undervolt: nothing above the chosen voltage may clock higher than the chosen frequency.
    public static void Flatten(List<VfPoint> pts, double mv, double mhz)
    {
        foreach (var p in pts) p.TargetMhz = p.Mv >= mv - 0.5 ? mhz : Math.Min(p.BaseMhz, mhz);
    }
    public static void Offset(List<VfPoint> pts, double d) { foreach (var p in pts) p.TargetMhz = p.BaseMhz + d; }
    public static void Reset(List<VfPoint> pts) { foreach (var p in pts) p.TargetMhz = p.BaseMhz; }
}

// Draggable voltage/frequency curve. Drag a point up or down to change its frequency.
public sealed class CurveEditor : FrameworkElement
{
    const double L = 62, R = 20, T = 22, B = 40;
    double _x0 = 600, _x1 = 1100, _y0 = 300, _y1 = 2100;
    bool _drag;
    public List<VfPoint> Points { get; private set; } = new();
    public int Selected { get; set; } = -1;
    public double? LiveMv { get; set; }
    public double? LockMv { get; set; }
    public Func<bool>? ShiftProvider { get; set; }
    public event Action? Changed;

    public CurveEditor() { Focusable = true; FocusVisualStyle = null; }
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    public void SetPoints(List<VfPoint> p)
    {
        Points = p; Selected = p.Count > 0 ? p.Count / 2 : -1;
        InvalidateVisual(); Changed?.Invoke();
    }
    public void Refresh() { InvalidateVisual(); Changed?.Invoke(); }

    // Sets the selected point to an exact speed (typed in a box).
    public void SetSelectedTarget(double mhz)
    {
        if (Selected < 0 || Selected >= Points.Count) return;
        Move(Selected, mhz, false);
        Refresh();
    }

    void Range()
    {
        if (Points.Count == 0) return;
        _x0 = Math.Floor(Points.Min(p => p.Mv) / 50) * 50;
        _x1 = Math.Ceiling(Points.Max(p => p.Mv) / 50) * 50;
        if (_x1 <= _x0) _x1 = _x0 + 50;
        _y0 = Math.Floor((Points.Min(p => p.BaseMhz) - 300) / 100) * 100;
        _y1 = Math.Ceiling((Points.Max(p => p.BaseMhz) + 300) / 100) * 100;
    }
    double X(double mv) => L + (mv - _x0) / (_x1 - _x0) * (ActualWidth - L - R);
    double Y(double f) => T + (1 - (f - _y0) / (_y1 - _y0)) * (ActualHeight - T - B);

    StreamGeometry Line(Func<VfPoint, double> f)
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(new Point(X(Points[0].Mv), Y(f(Points[0]))), false, false);
        foreach (var p in Points.Skip(1)) c.LineTo(new Point(X(p.Mv), Y(f(p))), true, true);
        return g;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (w < 240 || h < 160) return;
        if (Points.Count < 2)
        {
            dc.DrawText(Ui.Text(this, "No curve loaded. Press Reload (NVIDIA GPU with NVAPI access required).", 13, Ui.Muted), new Point(L + 20, T + 40));
            return;
        }
        Range();
        var grid = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)), 1);
        for (double mv = _x0; mv <= _x1; mv += 50)
        {
            double x = X(mv); var t = Ui.Text(this, $"{mv:0}", 10, Ui.Muted);
            dc.DrawLine(grid, new Point(x, T), new Point(x, h - B));
            dc.DrawText(t, new Point(x - t.Width / 2, h - B + 6));
        }
        double fs = _y1 - _y0 > 2500 ? 500 : _y1 - _y0 > 1200 ? 200 : 100; // fewer labels on tall ranges
        for (double f = Math.Ceiling(_y0 / fs) * fs; f <= _y1; f += fs)
        {
            double y = Y(f); var t = Ui.Text(this, $"{f:0}", 10, Ui.Muted);
            dc.DrawLine(grid, new Point(L, y), new Point(w - R, y));
            dc.DrawText(t, new Point(L - 8 - t.Width, y - t.Height / 2));
        }
        dc.DrawText(Ui.Text(this, "Voltage (mV)", 11, Ui.Muted, true), new Point(L, h - 20));
        dc.DrawText(Ui.Text(this, "Frequency (MHz)", 11, Ui.Muted, true), new Point(L, 2));

        var accent = new SolidColorBrush(Color.FromRgb(0x4F, 0x8C, 0xFF));
        dc.DrawGeometry(null, new Pen(Ui.Muted, 1.5) { DashStyle = DashStyles.Dash }, Line(p => p.BaseMhz));
        dc.DrawGeometry(null, new Pen(accent, 2.6) { LineJoin = PenLineJoin.Round }, Line(p => p.TargetMhz));

        if (LiveMv is double lv && lv >= _x0 && lv <= _x1)
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)), 1.5) { DashStyle = DashStyles.Dash }, new Point(X(lv), T), new Point(X(lv), h - B));
        if (LockMv is double km && km >= _x0 && km <= _x1)
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)), 2), new Point(X(km), T), new Point(X(km), h - B));

        for (int i = 0; i < Points.Count; i++)
        {
            var c = new Point(X(Points[i].Mv), Y(Points[i].TargetMhz));
            if (i == Selected) dc.DrawEllipse(accent, new Pen(Brushes.White, 2.5), c, 7, 7);
            else dc.DrawEllipse(accent, null, c, 3.2, 3.2);
        }

        // A small note that follows the selected point and shows its clock speed.
        if (Selected >= 0 && Selected < Points.Count)
        {
            var sp = Points[Selected]; var pt = new Point(X(sp.Mv), Y(sp.TargetMhz));
            var big = Ui.Text(this, $"{sp.TargetMhz:0} MHz", 16, Brushes.White, true);
            var small = Ui.Text(this, $"{sp.Mv:0} mV  ·  {sp.TargetMhz - sp.BaseMhz:+0;-0;0} MHz", 11, Ui.Muted);
            double bw = Math.Max(big.Width, small.Width) + 22, bh = big.Height + small.Height + 14;
            double bx = pt.X + 18, by = pt.Y - bh - 16;
            if (bx + bw > w - R) bx = pt.X - 18 - bw;
            if (by < T) by = pt.Y + 18;
            if (by + bh > h - B) by = h - B - bh;
            dc.DrawLine(new Pen(accent, 1) { DashStyle = DashStyles.Dot }, pt, new Point(bx < pt.X ? bx + bw : bx, by < pt.Y ? by + bh : by));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xF2, 0x15, 0x19, 0x22)), new Pen(accent, 1.3), new Rect(bx, by, bw, bh), 9, 9);
            dc.DrawText(big, new Point(bx + 11, by + 6));
            dc.DrawText(small, new Point(bx + 11, by + 7 + big.Height));
        }
        if (IsKeyboardFocused)
            dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0x4F, 0x8C, 0xFF)), 1.5), new Rect(L - 3, T - 3, w - L - R + 6, h - T - B + 6), 6, 6);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (Points.Count == 0) return;
        Range();
        var m = e.GetPosition(this); int best = -1; double bd = 16 * 16;
        for (int i = 0; i < Points.Count; i++)
        {
            double dx = X(Points[i].Mv) - m.X, dy = Y(Points[i].TargetMhz) - m.Y, d = dx * dx + dy * dy;
            if (d < bd) { bd = d; best = i; }
        }
        if (best < 0)
        { // click anywhere: select the nearest point by voltage
            double mv = _x0 + (m.X - L) / (ActualWidth - L - R) * (_x1 - _x0);
            best = Enumerable.Range(0, Points.Count).OrderBy(i => Math.Abs(Points[i].Mv - mv)).First();
        }
        Selected = best; _drag = true; CaptureMouse(); Refresh();
    }

    // Moves one point (and, if enabled, everything to its right) and keeps the curve rising.
    void Move(int idx, double mhz, bool snap)
    {
        Range();
        mhz = Math.Clamp(mhz, _y0, _y1);
        if (snap) mhz = Math.Round(mhz / 15) * 15; // GPU clocks move in 15 MHz bins
        var p = Points[idx]; double d = mhz - p.TargetMhz; p.TargetMhz = mhz;
        if (ShiftProvider?.Invoke() == true)
            for (int j = idx + 1; j < Points.Count; j++) Points[j].TargetMhz += d;
        for (int j = idx + 1; j < Points.Count; j++)
            if (Points[j].TargetMhz < Points[j - 1].TargetMhz) Points[j].TargetMhz = Points[j - 1].TargetMhz;
        for (int j = idx - 1; j >= 0; j--)
            if (Points[j].TargetMhz > Points[j + 1].TargetMhz) Points[j].TargetMhz = Points[j + 1].TargetMhz;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_drag || Selected < 0) return;
        Range();
        double mhz = _y0 + (1 - (e.GetPosition(this).Y - T) / (ActualHeight - T - B)) * (_y1 - _y0);
        Move(Selected, mhz, true);
        Refresh();
    }

    // Left/Right pick a point, Up/Down change its speed by one 15 MHz step (Shift = bigger steps).
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Points.Count == 0) return;
        if (Selected < 0) Selected = Points.Count / 2;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        switch (e.Key)
        {
            case Key.Left: Selected = Math.Max(0, Selected - (shift ? 5 : 1)); break;
            case Key.Right: Selected = Math.Min(Points.Count - 1, Selected + (shift ? 5 : 1)); break;
            case Key.Home: Selected = 0; break;
            case Key.End: Selected = Points.Count - 1; break;
            case Key.Up: Move(Selected, Points[Selected].TargetMhz + (shift ? 75 : 15), false); break;
            case Key.Down: Move(Selected, Points[Selected].TargetMhz - (shift ? 75 : 15), false); break;
            default: return;
        }
        e.Handled = true;
        Refresh();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag) { _drag = false; ReleaseMouseCapture(); }
    }
}
