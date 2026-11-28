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
    public int? ForceDeltaKhz { get; set; } // "drop tail": the offset really written; the point is drawn at the plateau
}

public static class VfMath
{
    // Classic undervolt by recipe: nothing above the chosen voltage may clock higher than the chosen frequency.
    public static void Flatten(List<VfPoint> pts, double mv, double mhz)
    {
        foreach (var p in pts) { p.TargetMhz = p.Mv >= mv - 0.5 ? mhz : Math.Min(p.BaseMhz, mhz); p.ForceDeltaKhz = null; }
    }
    public static void Offset(List<VfPoint> pts, double d) { foreach (var p in pts) { p.TargetMhz = p.BaseMhz + d; p.ForceDeltaKhz = null; } }
    public static void Reset(List<VfPoint> pts) { foreach (var p in pts) { p.TargetMhz = p.BaseMhz; p.ForceDeltaKhz = null; } }

    // Match tail: every later point gets its own exact offset so it sits on the plateau now.
    public static void FlattenFrom(List<VfPoint> pts, int idx)
    {
        for (int i = idx + 1; i < pts.Count; i++) { pts[i].TargetMhz = pts[idx].TargetMhz; pts[i].ForceDeltaKhz = null; }
    }

    // Drop tail: every later point is pushed far below the plateau (at least -1000 MHz) so the driver holds them flat.
    public static void DropTail(List<VfPoint> pts, int idx)
    {
        double plateau = pts[idx].TargetMhz;
        for (int i = idx + 1; i < pts.Count; i++)
        {
            var p = pts[i];
            p.TargetMhz = plateau;
            p.ForceDeltaKhz = -(int)Math.Round(Math.Max(1000, p.BaseMhz - plateau + 15) * 1000);
        }
    }
}

// Voltage/frequency curve editor. Click or drag points, drag empty space to select a region, wheel to zoom,
// right-drag to pan, arrow keys to select and move, Ctrl+Z / Ctrl+Y to undo and redo, F to fit.
public sealed class CurveEditor : FrameworkElement
{
    const double L = 62, R = 20, T = 22, B = 40;
    enum Mode { None, Drag, Region, Pan }
    Mode _mode;
    double _x0 = 600, _x1 = 1100, _y0 = 300, _y1 = 2100;
    bool _zoomed, _moved;
    int _active = -1, _anchor = -1, _dragHit = -1;
    Point _down, _last;
    double[]? _dragStart; double _dragStartMhz;
    readonly List<double[]> _undo = new(), _redo = new();

    public List<VfPoint> Points { get; private set; } = new();
    public int Selected { get => _active; set { _active = value; _anchor = value; } }
    int Lo => Math.Min(_anchor, _active);
    int Hi => Math.Max(_anchor, _active);
    public double? LiveMv { get; set; }
    public double? LiveMhz { get; set; }
    public double? LockMv { get; set; }
    public double? CeilingMhz { get; set; }
    public Func<bool>? ShiftProvider { get; set; }
    public Func<bool>? ShowOriginalProvider { get; set; }
    public event Action? Changed;

    public CurveEditor() { Focusable = true; FocusVisualStyle = null; ClipToBounds = true; }
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    public void SetPoints(List<VfPoint> p)
    {
        Points = p; _undo.Clear(); _redo.Clear();
        int sel = p.Count > 0 ? p.Count / 2 : -1;
        _active = _anchor = sel;
        InvalidateVisual(); Changed?.Invoke();
    }
    public void Refresh() { InvalidateVisual(); Changed?.Invoke(); }
    public void Fit() { _zoomed = false; InvalidateVisual(); }

    // ---- history ----
    double[] Cur() => Points.Select(p => p.TargetMhz).ToArray();
    void PushUndo() { _undo.Add(Cur()); if (_undo.Count > 100) _undo.RemoveAt(0); _redo.Clear(); }
    public void Snapshot() => PushUndo();
    void Restore(double[] t) { if (t.Length != Points.Count) return; for (int i = 0; i < t.Length; i++) { Points[i].TargetMhz = t[i]; Points[i].ForceDeltaKhz = null; } }
    public bool Undo() { if (_undo.Count == 0) return false; _redo.Add(Cur()); Restore(_undo[^1]); _undo.RemoveAt(_undo.Count - 1); Refresh(); return true; }
    public bool Redo() { if (_redo.Count == 0) return false; _undo.Add(Cur()); Restore(_redo[^1]); _redo.RemoveAt(_redo.Count - 1); Refresh(); return true; }

    // ---- selection and edits ----
    public (int Lo, int Hi) Selection => _active < 0 ? (-1, -1) : (Lo, Hi);

    // Moves the whole selection so the active point reaches the typed speed.
    public void SetSelectedTarget(double mhz)
    {
        if (_active < 0 || _active >= Points.Count) return;
        PushUndo(); MoveRange(mhz - Points[_active].TargetMhz); Refresh();
    }

    // Sets every selected point's offset from stock.
    public void SetSelectedOffset(double offsetMhz)
    {
        if (_active < 0 || _active >= Points.Count) return;
        PushUndo();
        for (int i = Lo; i <= Hi; i++) { Points[i].TargetMhz = Points[i].BaseMhz + offsetMhz; Points[i].ForceDeltaKhz = null; }
        MoveRange(0); Refresh();
    }

    void MoveRange(double delta)
    {
        int lo = Lo, hi = Hi;
        for (int i = lo; i <= hi; i++) { Points[i].TargetMhz += delta; Points[i].ForceDeltaKhz = null; }
        if (ShiftProvider?.Invoke() == true)
            for (int j = hi + 1; j < Points.Count; j++) { Points[j].TargetMhz += delta; Points[j].ForceDeltaKhz = null; }
        foreach (var p in Points) p.TargetMhz = Math.Clamp(p.TargetMhz, p.BaseMhz - 1000, p.BaseMhz + 1000);
        for (int j = hi + 1; j < Points.Count; j++)
            if (Points[j].TargetMhz < Points[j - 1].TargetMhz) Points[j].TargetMhz = Points[j - 1].TargetMhz;
        for (int j = lo - 1; j >= 0; j--)
            if (Points[j].TargetMhz > Points[j + 1].TargetMhz) Points[j].TargetMhz = Points[j + 1].TargetMhz;
    }

    // ---- view ----
    void Range()
    {
        if (_zoomed || Points.Count == 0) return;
        _x0 = Math.Floor(Points.Min(p => p.Mv) / 50) * 50;
        _x1 = Math.Ceiling(Points.Max(p => p.Mv) / 50) * 50;
        if (_x1 <= _x0) _x1 = _x0 + 50;
        _y0 = Math.Floor((Points.Min(p => p.BaseMhz) - 300) / 100) * 100;
        _y1 = Math.Ceiling((Points.Max(p => p.BaseMhz) + 300) / 100) * 100;
    }
    double X(double mv) => L + (mv - _x0) / (_x1 - _x0) * (ActualWidth - L - R);
    double Y(double f) => T + (1 - (f - _y0) / (_y1 - _y0)) * (ActualHeight - T - B);
    double MvAt(double x) => _x0 + (x - L) / (ActualWidth - L - R) * (_x1 - _x0);
    double MhzAt(double y) => _y0 + (1 - (y - T) / (ActualHeight - T - B)) * (_y1 - _y0);

    static double NiceStep(double span, int maxCount)
    {
        foreach (var s in new[] { 5.0, 10, 20, 25, 50, 100, 200, 250, 500, 1000, 2000 }) if (span / s <= maxCount) return s;
        return 5000;
    }

    int HitTest(Point m)
    {
        int best = -1; double bd = 16 * 16;
        for (int i = 0; i < Points.Count; i++)
        {
            double dx = X(Points[i].Mv) - m.X, dy = Y(Points[i].TargetMhz) - m.Y, d = dx * dx + dy * dy;
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    void SelectNearest(Point m)
    {
        double mv = MvAt(m.X);
        _anchor = _active = Enumerable.Range(0, Points.Count).OrderBy(i => Math.Abs(Points[i].Mv - mv)).First();
    }

    void SelectRegion(double x1, double x2)
    {
        double a = MvAt(Math.Min(x1, x2)), b = MvAt(Math.Max(x1, x2));
        var idx = Enumerable.Range(0, Points.Count).Where(i => Points[i].Mv >= a && Points[i].Mv <= b).ToList();
        if (idx.Count > 0) { _anchor = idx.Min(); _active = idx.Max(); }
    }

    void EnsureVisible(int n)
    {
        if (!_zoomed) return;
        double mv = Points[n].Mv, f = Points[n].TargetMhz;
        if (mv < _x0 || mv > _x1) { double s = _x1 - _x0; _x0 = mv - s / 2; _x1 = _x0 + s; }
        if (f < _y0 || f > _y1) { double s = _y1 - _y0; _y0 = f - s / 2; _y1 = _y0 + s; }
    }

    // ---- drawing ----
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (w < 240 || h < 160) return;
        if (Points.Count < 2)
        {
            dc.DrawText(Ui.Text(this, "No curve loaded. Press Reload from GPU (NVIDIA GPU with NVAPI access required).", 13, Ui.Muted), new Point(L + 20, T + 40));
            return;
        }
        Range();
        var grid = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)), 1);
        double xs = NiceStep(_x1 - _x0, 12), ys = NiceStep(_y1 - _y0, 10);
        for (double mv = Math.Ceiling(_x0 / xs) * xs; mv <= _x1; mv += xs)
        {
            double x = X(mv); var t = Ui.Text(this, $"{mv:0}", 10, Ui.Muted);
            dc.DrawLine(grid, new Point(x, T), new Point(x, h - B));
            dc.DrawText(t, new Point(x - t.Width / 2, h - B + 6));
        }
        for (double f = Math.Ceiling(_y0 / ys) * ys; f <= _y1; f += ys)
        {
            double y = Y(f); var t = Ui.Text(this, $"{f:0}", 10, Ui.Muted);
            dc.DrawLine(grid, new Point(L, y), new Point(w - R, y));
            dc.DrawText(t, new Point(L - 8 - t.Width, y - t.Height / 2));
        }
        dc.DrawText(Ui.Text(this, "Voltage (mV)", 11, Ui.Muted, true), new Point(L, h - 20));
        dc.DrawText(Ui.Text(this, "Frequency (MHz)", 11, Ui.Muted, true), new Point(L, 2));
        if (_zoomed)
        {
            var z = Ui.Text(this, "Zoomed. Press F to fit.", 11, Ui.Muted);
            dc.DrawText(z, new Point(w - R - z.Width, 2));
        }

        var accent = new SolidColorBrush(Color.FromRgb(0x4F, 0x8C, 0xFF));
        var amber = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
        dc.PushClip(new RectangleGeometry(new Rect(L, T, w - L - R, h - T - B)));

        if (_active >= 0 && _active < Points.Count)
        {
            double xa = X(Points[Lo].Mv) - 5, xb = X(Points[Hi].Mv) + 5;
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x22, 0x4F, 0x8C, 0xFF)), null, new Rect(xa, T, Math.Max(10, xb - xa), h - T - B));
        }
        if (ShowOriginalProvider?.Invoke() != false)
            dc.DrawGeometry(null, new Pen(Ui.Muted, 1.5) { DashStyle = DashStyles.Dash }, Line(p => p.BaseMhz));
        dc.DrawGeometry(null, new Pen(accent, 2.6) { LineJoin = PenLineJoin.Round }, Line(p => p.TargetMhz));

        if (LiveMv is double lv)
        {
            var green = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            dc.DrawLine(new Pen(green, 1.5) { DashStyle = DashStyles.Dash }, new Point(X(lv), T), new Point(X(lv), h - B));
            if (LiveMhz is double lf) dc.DrawEllipse(green, new Pen(Brushes.White, 1.5), new Point(X(lv), Y(lf)), 5, 5);
        }
        if (LockMv is double km) dc.DrawLine(new Pen(amber, 2), new Point(X(km), T), new Point(X(km), h - B));
        if (CeilingMhz is double cm) dc.DrawLine(new Pen(amber, 2) { DashStyle = DashStyles.Dash }, new Point(L, Y(cm)), new Point(w - R, Y(cm)));

        for (int i = 0; i < Points.Count; i++)
        {
            var c = new Point(X(Points[i].Mv), Y(Points[i].TargetMhz));
            bool sel = _active >= 0 && i >= Lo && i <= Hi;
            if (i == _active) dc.DrawEllipse(accent, new Pen(Brushes.White, 2.5), c, 7, 7);
            else if (Points[i].ForceDeltaKhz != null) dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x15, 0x19, 0x22)), new Pen(accent, 1.6), c, 3.6, 3.6);
            else if (sel) dc.DrawEllipse(accent, new Pen(Brushes.White, 1.2), c, 4.6, 4.6);
            else dc.DrawEllipse(accent, null, c, 3.2, 3.2);
        }
        if (_mode == Mode.Region && _moved)
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x30, 0x4F, 0x8C, 0xFF)), new Pen(accent, 1),
                new Rect(Math.Min(_down.X, _last.X), T, Math.Abs(_last.X - _down.X), h - T - B));
        dc.Pop();

        // A small note that follows the active point and shows its clock speed.
        if (_active >= 0 && _active < Points.Count)
        {
            var sp = Points[_active]; var pt = new Point(X(sp.Mv), Y(sp.TargetMhz));
            int count = Hi - Lo + 1;
            var big = Ui.Text(this, $"{sp.TargetMhz:0} MHz", 16, Brushes.White, true);
            var small = Ui.Text(this, $"{sp.Mv:0} mV  ·  {sp.TargetMhz - sp.BaseMhz:+0;-0;0} MHz" + (count > 1 ? $"  ·  {count} points" : ""), 11, Ui.Muted);
            double bw = Math.Max(big.Width, small.Width) + 22, bh = big.Height + small.Height + 14;
            double bx = pt.X + 18, by = pt.Y - bh - 16;
            if (bx + bw > w - R) bx = pt.X - 18 - bw;
            if (bx < L) bx = L + 4;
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

    StreamGeometry Line(Func<VfPoint, double> f)
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(new Point(X(Points[0].Mv), Y(f(Points[0]))), false, false);
        foreach (var p in Points.Skip(1)) c.LineTo(new Point(X(p.Mv), Y(f(p))), true, true);
        return g;
    }

    // ---- mouse ----
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Points.Count < 2) return;
        Range();
        var m = e.GetPosition(this);
        double mx = MvAt(m.X), my = MhzAt(m.Y), k = e.Delta > 0 ? 0.8 : 1.25;
        double nx0 = mx - (mx - _x0) * k, nx1 = mx + (_x1 - mx) * k, ny0 = my - (my - _y0) * k, ny1 = my + (_y1 - my) * k;
        if (nx1 - nx0 < 15 || ny1 - ny0 < 60) return;
        _x0 = nx0; _x1 = nx1; _y0 = ny0; _y1 = ny1; _zoomed = true;
        e.Handled = true; InvalidateVisual();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Focus();
        if (!_zoomed) return;
        _mode = Mode.Pan; _last = e.GetPosition(this); CaptureMouse();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_mode == Mode.Pan) { _mode = Mode.None; ReleaseMouseCapture(); }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (Points.Count == 0) return;
        Range();
        _down = _last = e.GetPosition(this); _moved = false;
        int hit = HitTest(_down);
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (hit >= 0 && !shift)
        {
            if (_active < 0 || hit < Lo || hit > Hi) _anchor = _active = hit; // clicking outside the selection selects just that point
            _mode = Mode.Drag; _dragHit = hit;
            _dragStart = Cur(); _dragStartMhz = MhzAt(_down.Y);
            PushUndo();
        }
        else _mode = Mode.Region;
        CaptureMouse(); Refresh();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var m = e.GetPosition(this);
        if (_mode == Mode.Pan)
        {
            double dx = (m.X - _last.X) / (ActualWidth - L - R) * (_x1 - _x0), dy = (m.Y - _last.Y) / (ActualHeight - T - B) * (_y1 - _y0);
            _x0 -= dx; _x1 -= dx; _y0 += dy; _y1 += dy; _last = m;
            InvalidateVisual(); return;
        }
        if (_mode == Mode.None) return;
        if ((m - _down).Length > 4) _moved = true;
        _last = m;
        if (_mode == Mode.Drag && _dragStart is not null && _moved)
        {
            double delta = Math.Round((MhzAt(m.Y) - _dragStartMhz) / 15) * 15; // GPU clocks move in 15 MHz bins
            for (int i = 0; i < Points.Count; i++) Points[i].TargetMhz = _dragStart[i];
            MoveRange(delta);
            Refresh();
        }
        else if (_mode == Mode.Region) InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var m = e.GetPosition(this);
        if (_mode == Mode.Drag)
        {
            if (!_moved) { if (_undo.Count > 0) _undo.RemoveAt(_undo.Count - 1); _anchor = _active = _dragHit; }
        }
        else if (_mode == Mode.Region)
        {
            if (!_moved) SelectNearest(m); else SelectRegion(_down.X, m.X);
        }
        _mode = Mode.None; _dragStart = null; ReleaseMouseCapture(); Refresh();
    }

    // ---- keyboard ----
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Points.Count == 0) return;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0, ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (ctrl && e.Key == Key.Z) { Undo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Y) { Redo(); e.Handled = true; return; }
        if (_active < 0) _anchor = _active = Points.Count / 2;
        switch (e.Key)
        {
            case Key.Left: Step(-1, shift); break;
            case Key.Right: Step(1, shift); break;
            case Key.Home: _anchor = _active = 0; EnsureVisible(0); break;
            case Key.End: _anchor = _active = Points.Count - 1; EnsureVisible(Points.Count - 1); break;
            case Key.Up: PushUndo(); MoveRange(15); break;
            case Key.Down: PushUndo(); MoveRange(-15); break;
            case Key.F: Fit(); break;
            default: return;
        }
        e.Handled = true;
        Refresh();
    }

    // Left/Right pick the next point; with Shift they grow or shrink a contiguous selection from the original point.
    void Step(int dir, bool extend)
    {
        int n = Math.Clamp(_active + dir, 0, Points.Count - 1);
        if (extend) _active = n; else _anchor = _active = n;
        EnsureVisible(n);
    }
}
