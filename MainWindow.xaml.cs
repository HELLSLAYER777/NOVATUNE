using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using LibreHardwareMonitor.Hardware;
namespace NovaTune;

public partial class MainWindow : Window
{
    const int N = 300; // graph history, seconds
    readonly SensorService _s = new();
    readonly NvapiTuner _nv = new();
    readonly Dashboard _dash = new();
    readonly DispatcherTimer _t = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly List<float> _hT = new(), _hL = new(), _hP = new();
    List<FanPoint> _curve = FanCurve.Default;
    StreamWriter? _log;
    double _wh;
    DateTime _last = DateTime.Now;
    int _tick;
    bool _tripped, _hardDone;
    string? _game;
    Profile? _baseline;

    public MainWindow()
    {
        InitializeComponent();
        NvInfo.Text = _nv.Available ? "NVAPI: " + _nv.GpuName : "NVAPI unavailable: " + _nv.Error;
        if (_s.Error is not null) StatusText.Text = "Sensors unavailable: " + _s.Error;
        _t.Tick += (_, _) => Tick();
        _t.Start();
        Closed += (_, _) => { _log?.Dispose(); _dash.Dispose(); _s.FanAuto(); _s.Dispose(); _nv.Dispose(); };
    }

    static string F(float? v, string unit) => v is float x ? $"{x:0} {unit}" : "--";
    static float? R(float? v) => v is float x ? MathF.Round(x) : null;
    static double D(string s, double def) => double.TryParse(s, out var v) ? v : def;

    void Tick()
    {
        try { TickCore(); }
        catch (Exception ex) { StatusText.Text = "Update error: " + ex.Message; }
    }

    void TickCore()
    {
        _tick++;
        var r = _s.Poll();
        Grid.ItemsSource = r;
        var temp = _s.GpuTemp();
        var load = _s.GpuValue(SensorType.Load, "Core");
        var power = _s.GpuValue(SensorType.Power);
        var clock = _s.GpuValue(SensorType.Clock, "Core");
        Summary.Text = $"GPU {F(temp, "°C")} · {F(load, "%")} · {F(power, "W")} · {F(clock, "MHz")}";

        // Energy and cost
        var now = DateTime.Now; var dt = (now - _last).TotalSeconds; _last = now;
        if (power is float pw) _wh += pw * dt / 3600.0;
        var kwh = _wh / 1000.0;
        EnergyText.Text = $"Energy since reset: {kwh:0.000} kWh · cost {kwh * D(PriceBox.Text, 0.10):0.00}";

        // Graphs
        Push(_hT, temp ?? 0); Push(_hL, load ?? 0); Push(_hP, power ?? 0);
        TempLine.Points = Pts(_hT, 100);
        LoadLine.Points = Pts(_hL, 100);
        PowerLine.Points = Pts(_hP, Math.Max(100, _hP.Max()));

        try { Watchdog(temp); if (_tick % 3 == 0) GameWatch(); }
        catch (Exception ex) { StatusText.Text = "Error: " + ex.Message; }

        if (!_tripped && AutoFan.IsChecked == true && temp is float t)
            _s.SetFan((int)FanCurve.Evaluate(_curve, t));

        _dash.Latest = new Snapshot(R(temp), R(load), R(power), R(clock), Math.Round(kwh, 4), _tripped, _game);

        if (LogBox.IsChecked == true)
        {
            _log ??= new StreamWriter(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                $"novatune-{DateTime.Now:yyyyMMdd-HHmmss}.csv"));
            foreach (var x in r)
                _log.WriteLine($"{DateTime.Now:O},{x.Hardware},{x.Name},{x.Type},{x.Value}");
            _log.Flush();
        }
        else { _log?.Dispose(); _log = null; }
    }

    static void Push(List<float> l, float v) { l.Add(v); if (l.Count > N) l.RemoveAt(0); }

    PointCollection Pts(List<float> l, double max)
    {
        double w = GraphCanvas.ActualWidth, h = GraphCanvas.ActualHeight;
        var pc = new PointCollection();
        for (int i = 0; i < l.Count; i++)
            pc.Add(new Point(w * i / (N - 1), h - h * Math.Min(l[i], max) / max));
        return pc;
    }

    // Safety watchdog: fans to 100% above the soft limit, overclock reset above the hard limit.
    void Watchdog(float? temp)
    {
        if (WatchBox.IsChecked != true || temp is not float t) return;
        double soft = D(SoftLimitBox.Text, 85), hard = D(HardLimitBox.Text, 92);
        if (t >= soft)
        {
            if (!_tripped) { System.Media.SystemSounds.Exclamation.Play(); StatusText.Text = $"Watchdog: {t:0} °C, fans forced to 100%"; }
            _tripped = true;
            _s.SetFan(100);
        }
        if (t >= hard && !_hardDone)
        {
            _hardDone = true;
            StatusText.Text = $"Watchdog: {t:0} °C, overclock reset to stock. " + _nv.Apply(0, 0, 100).Trim();
        }
        if (_tripped && t < soft - 8)
        {
            _tripped = false; _hardDone = false;
            if (AutoFan.IsChecked != true) _s.FanAuto();
            StatusText.Text = "Watchdog: temperature back to normal";
        }
    }

    // Per-game profiles: apply when a saved game process is running, restore settings when it exits.
    void GameWatch()
    {
        if (AutoGameBox.IsChecked != true) return;
        var games = GameProfileStore.Load();
        if (games.Count == 0) return;
        string? hit = null;
        foreach (var p in Process.GetProcesses())
            using (p) if (hit is null && games.ContainsKey(p.ProcessName)) hit = p.ProcessName;

        if (hit == _game) return;
        if (hit is not null)
        {
            _baseline ??= CurrentProfile();
            ApplyProfile(games[hit], true);
            StatusText.Text = $"Game profile active: {hit}. " + StatusText.Text;
        }
        else if (_baseline is not null)
        {
            ApplyProfile(_baseline, true);
            _baseline = null;
        }
        _game = hit;
    }

    Profile CurrentProfile() => new(int.Parse(PowerBox.Text), ClockBox.Text, AutoFan.IsChecked == true, _curve,
        int.Parse(CoreOffsetBox.Text), int.Parse(MemOffsetBox.Text), float.Parse(PowerPctBox.Text));

    void ApplyProfile(Profile p, bool toGpu)
    {
        PowerBox.Text = p.PowerLimitW.ToString();
        ClockBox.Text = p.Clocks;
        AutoFan.IsChecked = p.AutoFan;
        _curve = p.Curve;
        CoreOffsetBox.Text = p.CoreOffsetMhz.ToString();
        MemOffsetBox.Text = p.MemOffsetMhz.ToString();
        PowerPctBox.Text = p.PowerPercent.ToString();
        if (toGpu && _nv.Available) StatusText.Text = _nv.Apply(p.CoreOffsetMhz, p.MemOffsetMhz, p.PowerPercent).Trim();
    }

    string GameName()
    {
        var n = GameBox.Text.Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }

    void SaveGame(object s, RoutedEventArgs e)
    {
        var n = GameName(); if (n == "") return;
        var d = GameProfileStore.Load(); d[n] = CurrentProfile(); GameProfileStore.Save(d);
        StatusText.Text = $"Saved profile for {n}";
    }

    void RemoveGame(object s, RoutedEventArgs e)
    {
        var d = GameProfileStore.Load();
        StatusText.Text = d.Remove(GameName()) ? "Removed game profile" : "No profile with that name";
        GameProfileStore.Save(d);
    }

    void ResetEnergy(object s, RoutedEventArgs e) => _wh = 0;

    void DashToggle(object s, RoutedEventArgs e)
    {
        if (DashBox.IsChecked == true) DashUrl.Text = _dash.Start();
        else { _dash.Stop(); DashUrl.Text = ""; }
    }

    void ApplyPower(object s, RoutedEventArgs e) =>
        MessageBox.Show(Tuner.SetPowerLimit(int.Parse(PowerBox.Text)));
    void ApplyClocks(object s, RoutedEventArgs e) =>
        MessageBox.Show(Tuner.LockClocks(ClockBox.Text));
    void ResetClocks(object s, RoutedEventArgs e) =>
        MessageBox.Show(Tuner.ResetClocks());

    void ApplyNvapi(object s, RoutedEventArgs e)
    {
        int core = int.Parse(CoreOffsetBox.Text), mem = int.Parse(MemOffsetBox.Text);
        float pct = float.Parse(PowerPctBox.Text);
        if (MessageBox.Show($"Apply core {core:+#;-#;0} MHz, memory {mem:+#;-#;0} MHz, power {pct}%?\nUnstable settings can crash the system.",
                "NovaTune", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        MessageBox.Show(_nv.Apply(core, mem, pct));
    }

    void ResetNvapi(object s, RoutedEventArgs e)
    {
        CoreOffsetBox.Text = "0"; MemOffsetBox.Text = "0"; PowerPctBox.Text = "100";
        MessageBox.Show(_nv.Apply(0, 0, 100));
    }

    void ShowLimits(object s, RoutedEventArgs e) => MessageBox.Show(_nv.Describe());

    void SaveProfile(object s, RoutedEventArgs e) => ProfileStore.Save(CurrentProfile());

    void LoadProfile(object s, RoutedEventArgs e)
    {
        var p = ProfileStore.Load();
        if (p is not null) ApplyProfile(p, false);
    }
}
