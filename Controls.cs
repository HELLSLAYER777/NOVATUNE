using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
namespace NovaTune;

static class Ui
{
    // Text layouts are expensive to build, so identical ones are reused between frames.
    static readonly Dictionary<(string, double, bool, Brush, double), FormattedText> Cache = new();
    public static FormattedText Text(Visual v, string s, double size, Brush b, bool bold = false)
    {
        double dpi = VisualTreeHelper.GetDpi(v).PixelsPerDip;
        var key = (s, size, bold, b, dpi);
        if (Cache.TryGetValue(key, out var ft)) return ft;
        if (Cache.Count > 600) Cache.Clear();
        ft = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, b, dpi);
        return Cache[key] = ft;
    }
    public static readonly Brush Muted = Freeze(new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA6)));
    public static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
}

// 270-degree arc gauge drawn directly (no dependencies).
public sealed class Gauge : FrameworkElement
{
    static DependencyProperty Reg<T>(string n, T d) => DependencyProperty.Register(n, typeof(T), typeof(Gauge),
        new FrameworkPropertyMetadata(d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ValueProperty = Reg("Value", 0.0);
    public static readonly DependencyProperty MaxProperty = Reg("Max", 100.0);
    public static readonly DependencyProperty LabelProperty = Reg("Label", "");
    public static readonly DependencyProperty AccentProperty = Reg<Brush>("Accent", Brushes.DodgerBlue);
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Max { get => (double)GetValue(MaxProperty); set => SetValue(MaxProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    // Sweeps the needle smoothly instead of jumping.
    public void AnimateTo(double v)
    {
        var a = new DoubleAnimation(v, TimeSpan.FromMilliseconds(900)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Timeline.SetDesiredFrameRate(a, 20);
        BeginAnimation(ValueProperty, a);
    }

    // Fades the arc colour smoothly (for example green to amber as the GPU heats up).
    public void SetAccent(Color c)
    {
        if (Accent is SolidColorBrush b && !b.IsFrozen) b.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(c, TimeSpan.FromMilliseconds(500)));
        else Accent = new SolidColorBrush(c);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, th = 12, r = Math.Min(w, h) / 2 - th;
        if (r < 10) return;
        var c = new Point(w / 2, h / 2);
        var track = new Pen(new SolidColorBrush(Color.FromRgb(0x23, 0x28, 0x37)), th) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawGeometry(null, track, Arc(c, r, 135, 270));
        double f = Math.Clamp(Value / Math.Max(Max, 1), 0, 1);
        if (f > 0.003)
            dc.DrawGeometry(null, new Pen(Accent, th) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, Arc(c, r, 135, 270 * f));
        var big = Ui.Text(this, Value >= 100 ? $"{Value:0}" : $"{Value:0.#}", 34, Brushes.White, true);
        dc.DrawText(big, new Point(c.X - big.Width / 2, c.Y - big.Height / 2 - 6));
        var lab = Ui.Text(this, Label, 11, Ui.Muted);
        dc.DrawText(lab, new Point(c.X - lab.Width / 2, c.Y + 22));
    }

    static StreamGeometry Arc(Point c, double r, double start, double sweep)
    {
        Point P(double a) { var t = a * Math.PI / 180; return new Point(c.X + r * Math.Cos(t), c.Y + r * Math.Sin(t)); }
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(P(start), false, false);
        ctx.ArcTo(P(start + sweep), new Size(r, r), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        return g;
    }
}

// Scrolling area chart with gradient fill, grid and live value.
public sealed class AreaChart : FrameworkElement
{
    const int N = 300; // 5 minutes at 1 sample/s
    readonly List<float> _d = new();
    public string Title { get; set; } = "";
    public string Unit { get; set; } = "";
    public Color Stroke { get; set; } = Colors.DodgerBlue;
    public double Max { get; set; } // 0 = automatic scale

    // 0 -> 1 between samples; makes the graph glide left continuously and drives the live pulse.
    public static readonly DependencyProperty PhaseProperty = DependencyProperty.Register("Phase", typeof(double), typeof(AreaChart),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Phase { get => (double)GetValue(PhaseProperty); set => SetValue(PhaseProperty, value); }

    public AreaChart() { ClipToBounds = true; }

    public void Push(float v)
    {
        _d.Add(v); if (_d.Count > N) _d.RemoveAt(0);
        if (IsVisible)
        {
            var a = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(1));
            Timeline.SetDesiredFrameRate(a, 15);
            BeginAnimation(PhaseProperty, a);
        }
        else InvalidateVisual();
    }

    static double Nice(double v)
    {
        foreach (var s in new[] { 50.0, 100, 150, 200, 300, 500, 1000, 1500, 2000, 2500, 3000, 4000 })
            if (v * 1.1 <= s) return s;
        return Math.Ceiling(v * 1.2 / 500) * 500;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 60 || h < 80) return;
        const double top = 58, bot = 12;
        double ph = h - top - bot;
        double max = Max > 0 ? Max : Nice(_d.Count > 0 ? _d.Max() : 1);
        var grid = new Pen(new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)), 1);
        for (int i = 0; i <= 3; i++)
        {
            double y = top + ph * i / 3;
            dc.DrawLine(grid, new Point(0, y), new Point(w, y));
            if (i < 3) dc.DrawText(Ui.Text(this, $"{max * (3 - i) / 3:0}", 10, Ui.Muted), new Point(8, y + 2));
        }
        var stroke = new SolidColorBrush(Stroke);
        dc.DrawText(Ui.Text(this, Title, 11, Ui.Muted, true), new Point(18, 12));
        var big = Ui.Text(this, _d.Count > 0 ? $"{_d[^1]:0.#}" : "--", 26, Brushes.White, true);
        dc.DrawText(big, new Point(18, 24));
        dc.DrawText(Ui.Text(this, Unit, 12, Ui.Muted), new Point(24 + big.Width, 38));
        if (_d.Count > 1)
        {
            var st = Ui.Text(this, $"min {_d.Min():0.#}  ·  avg {_d.Average():0.#}  ·  max {_d.Max():0.#}", 10, Ui.Muted);
            dc.DrawText(st, new Point(w - st.Width - 16, 16));
        }
        if (_d.Count < 2) return;

        double step = w / (N - 1);
        double el = 1 - Phase; // time since the last sample, 0..1
        Point P(int i) => new(w - (_d.Count - 1 - i + el) * step, top + ph - ph * Math.Min(_d[i] / max, 1));
        var line = new StreamGeometry();
        using (var c = line.Open())
        {
            c.BeginFigure(P(0), false, false);
            for (int i = 1; i < _d.Count; i++) c.LineTo(P(i), true, true);
            c.LineTo(new Point(w, P(_d.Count - 1).Y), true, true);
        }
        var area = new StreamGeometry();
        using (var c = area.Open())
        {
            c.BeginFigure(new Point(P(0).X, top + ph), true, true);
            for (int i = 0; i < _d.Count; i++) c.LineTo(P(i), true, false);
            c.LineTo(new Point(w, P(_d.Count - 1).Y), true, false);
            c.LineTo(new Point(w, top + ph), true, false);
        }
        var fill = new LinearGradientBrush(Color.FromArgb(0x70, Stroke.R, Stroke.G, Stroke.B),
                                           Color.FromArgb(0, Stroke.R, Stroke.G, Stroke.B), 90);
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, new Pen(stroke, 2.2) { LineJoin = PenLineJoin.Round }, line);
        var live = new Point(w - 8, P(_d.Count - 1).Y); // pulsing live indicator at the right edge
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(150 * (1 - el)), Stroke.R, Stroke.G, Stroke.B)), null, live, 4 + 10 * el, 4 + 10 * el);
        dc.DrawEllipse(stroke, null, live, 4, 4);
    }
}
