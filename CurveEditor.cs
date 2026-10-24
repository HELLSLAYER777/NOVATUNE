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

    public void SetPoints(List<VfPoint> p)
    {
        Points = p; Selected = p.Count > 0 ? p.Count / 2 : -1;
        InvalidateVisual(); Changed?.Invoke();
    }
    public void Refresh() { InvalidateVisual(); Changed?.Invoke(); }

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
        for (double f = _y0; f <= _y1; f += 100)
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
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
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

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_drag || Selected < 0) return;
        Range();
        double mhz = _y0 + (1 - (e.GetPosition(this).Y - T) / (ActualHeight - T - B)) * (_y1 - _y0);
        mhz = Math.Round(Math.Clamp(mhz, _y0, _y1) / 15) * 15; // GPU clocks move in 15 MHz bins
        var p = Points[Selected]; double d = mhz - p.TargetMhz; p.TargetMhz = mhz;
        if (ShiftProvider?.Invoke() == true)
            for (int j = Selected + 1; j < Points.Count; j++) Points[j].TargetMhz += d;
        for (int j = Selected + 1; j < Points.Count; j++)
            if (Points[j].TargetMhz < Points[j - 1].TargetMhz) Points[j].TargetMhz = Points[j - 1].TargetMhz;
        for (int j = Selected - 1; j >= 0; j--)
            if (Points[j].TargetMhz > Points[j + 1].TargetMhz) Points[j].TargetMhz = Points[j + 1].TargetMhz;
        Refresh();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag) { _drag = false; ReleaseMouseCapture(); }
    }
}
