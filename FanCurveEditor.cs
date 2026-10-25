using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
namespace NovaTune;

// Fan curve editor: drag points, double-click empty space to add (max 8), right-click a point to remove.
public sealed class FanCurveEditor : FrameworkElement
{
    const double L = 56, R = 20, T = 22, B = 42, T0 = 20, T1 = 100;
    const int MaxPoints = 8;
    bool _drag;
    public List<FanPoint> Points { get; private set; } = new();
    public int Selected { get; private set; } = -1;
    public double? LiveTemp { get; set; }
    public double? LiveFan { get; set; }
    public event Action? Changed;

    public FanCurveEditor() { Focusable = true; FocusVisualStyle = null; }
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    public void SetPoints(List<FanPoint> p) { Points = p; Selected = -1; InvalidateVisual(); }
    public void Refresh() => InvalidateVisual();

    double X(double t) => L + (t - T0) / (T1 - T0) * (ActualWidth - L - R);
    double Y(double p) => T + (1 - p / 100) * (ActualHeight - T - B);
    double TempAt(double x) => T0 + (x - L) / (ActualWidth - L - R) * (T1 - T0);
    double PctAt(double y) => (1 - (y - T) / (ActualHeight - T - B)) * 100;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (w < 240 || h < 160 || Points.Count == 0) return;
        var grid = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)), 1);
        for (int t = 20; t <= 100; t += 10)
        {
            var lab = Ui.Text(this, $"{t}", 10, Ui.Muted);
            dc.DrawLine(grid, new Point(X(t), T), new Point(X(t), h - B));
            dc.DrawText(lab, new Point(X(t) - lab.Width / 2, h - B + 6));
        }
        for (int p = 0; p <= 100; p += 20)
        {
            var lab = Ui.Text(this, $"{p}", 10, Ui.Muted);
            dc.DrawLine(grid, new Point(L, Y(p)), new Point(w - R, Y(p)));
            dc.DrawText(lab, new Point(L - 8 - lab.Width, Y(p) - lab.Height / 2));
        }
        dc.DrawText(Ui.Text(this, "GPU temperature (°C)", 11, Ui.Muted, true), new Point(L, h - 20));
        dc.DrawText(Ui.Text(this, "Fan speed (%)", 11, Ui.Muted, true), new Point(L, 2));

        var col = Color.FromRgb(0x22, 0xD3, 0xEE); var brush = new SolidColorBrush(col);
        var path = new List<Point> { new(X(T0), Y(Points[0].Pct)) };
        path.AddRange(Points.Select(p => new Point(X(p.Temp), Y(p.Pct))));
        path.Add(new Point(X(T1), Y(Points[^1].Pct)));
        var line = new StreamGeometry(); var area = new StreamGeometry();
        using (var c = line.Open()) { c.BeginFigure(path[0], false, false); foreach (var q in path.Skip(1)) c.LineTo(q, true, true); }
        using (var c = area.Open())
        {
            c.BeginFigure(new Point(path[0].X, Y(0)), true, true);
            foreach (var q in path) c.LineTo(q, true, false);
            c.LineTo(new Point(path[^1].X, Y(0)), true, false);
        }
        dc.DrawGeometry(new LinearGradientBrush(Color.FromArgb(0x60, col.R, col.G, col.B), Color.FromArgb(0, col.R, col.G, col.B), 90), null, area);
        dc.DrawGeometry(null, new Pen(brush, 2.6) { LineJoin = PenLineJoin.Round }, line);

        if (LiveTemp is double lt && lt >= T0 && lt <= T1)
        {
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)), 1.5) { DashStyle = DashStyles.Dash }, new Point(X(lt), T), new Point(X(lt), h - B));
            if (LiveFan is double lf) dc.DrawEllipse(Brushes.White, new Pen(brush, 2), new Point(X(lt), Y(lf)), 5, 5);
        }
        for (int i = 0; i < Points.Count; i++)
        {
            var c = new Point(X(Points[i].Temp), Y(Points[i].Pct));
            if (i == Selected)
            {
                dc.DrawEllipse(brush, new Pen(Brushes.White, 2.5), c, 8, 8);
                var lab = Ui.Text(this, $"{Points[i].Temp:0}°C · {Points[i].Pct:0}%", 12, Brushes.White, true);
                dc.DrawText(lab, new Point(Math.Min(c.X + 12, w - R - lab.Width), Math.Max(c.Y - 26, T)));
            }
            else dc.DrawEllipse(brush, null, c, 5, 5);
        }
        if (IsKeyboardFocused)
            dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0x22, 0xD3, 0xEE)), 1.5), new Rect(L - 3, T - 3, w - L - R + 6, h - T - B + 6), 6, 6);
    }

    int Hit(Point m)
    {
        for (int i = 0; i < Points.Count; i++)
        {
            double dx = X(Points[i].Temp) - m.X, dy = Y(Points[i].Pct) - m.Y;
            if (dx * dx + dy * dy < 16 * 16) return i;
        }
        return -1;
    }

    // Keep the speed non-decreasing with temperature.
    void Fix(int i)
    {
        for (int j = i + 1; j < Points.Count; j++)
            if (Points[j].Pct < Points[j - 1].Pct) Points[j] = Points[j] with { Pct = Points[j - 1].Pct };
        for (int j = i - 1; j >= 0; j--)
            if (Points[j].Pct > Points[j + 1].Pct) Points[j] = Points[j] with { Pct = Points[j + 1].Pct };
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var m = e.GetPosition(this); int i = Hit(m);
        bool inside = m.X > L && m.X < ActualWidth - R && m.Y > T && m.Y < ActualHeight - B;
        if (i < 0 && e.ClickCount == 2 && inside && Points.Count < MaxPoints)
        {
            var np = new FanPoint((float)Math.Round(TempAt(m.X)), (float)Math.Round(Math.Clamp(PctAt(m.Y), 0, 100)));
            i = Points.FindIndex(p => p.Temp > np.Temp); if (i < 0) i = Points.Count;
            Points.Insert(i, np); Fix(i);
        }
        if (i >= 0) { Selected = i; _drag = true; CaptureMouse(); }
        InvalidateVisual(); Changed?.Invoke();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        int i = Hit(e.GetPosition(this));
        if (i >= 0 && Points.Count > 2) { Points.RemoveAt(i); Selected = -1; InvalidateVisual(); Changed?.Invoke(); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_drag || Selected < 0) return;
        var m = e.GetPosition(this);
        double lo = Selected == 0 ? T0 : Points[Selected - 1].Temp + 1;
        double hi = Selected == Points.Count - 1 ? T1 : Points[Selected + 1].Temp - 1;
        double t = Math.Clamp(Math.Round(TempAt(m.X)), lo, hi), p = Math.Clamp(Math.Round(PctAt(m.Y)), 0, 100);
        Points[Selected] = new FanPoint((float)t, (float)p);
        Fix(Selected); InvalidateVisual(); Changed?.Invoke();
    }

    void SetPoint(int i, double t, double pct)
    {
        double lo = i == 0 ? T0 : Points[i - 1].Temp + 1, hi = i == Points.Count - 1 ? T1 : Points[i + 1].Temp - 1;
        Points[i] = new FanPoint((float)Math.Clamp(t, lo, hi), (float)Math.Clamp(pct, 0, 100));
        Fix(i);
    }

    // Left/Right pick a point, Up/Down change its speed by 1% (Shift = 5%), Ctrl+Left/Right change its temperature by 1 degree.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Points.Count == 0) return;
        if (Selected < 0) Selected = 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0, ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var p = Points[Selected];
        switch (e.Key)
        {
            case Key.Left when ctrl: SetPoint(Selected, p.Temp - 1, p.Pct); break;
            case Key.Right when ctrl: SetPoint(Selected, p.Temp + 1, p.Pct); break;
            case Key.Left: Selected = Math.Max(0, Selected - 1); break;
            case Key.Right: Selected = Math.Min(Points.Count - 1, Selected + 1); break;
            case Key.Up: SetPoint(Selected, p.Temp, p.Pct + (shift ? 5 : 1)); break;
            case Key.Down: SetPoint(Selected, p.Temp, p.Pct - (shift ? 5 : 1)); break;
            default: return;
        }
        e.Handled = true; InvalidateVisual(); Changed?.Invoke();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag) { _drag = false; ReleaseMouseCapture(); }
    }
}
