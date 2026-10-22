using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LibreHardwareMonitor.Hardware;
namespace NovaTune;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
    static Brush B(string hex) { var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
    static readonly Brush Green = B("#34D399"), Amber = B("#FBBF24"), Red = B("#F87171");
    readonly SensorService _s = new();
    readonly NvapiTuner _nv = new();
    readonly Dashboard _dash = new();
    readonly DispatcherTimer _t = new() { Interval = TimeSpan.FromSeconds(1) };
    double _peakP, _peakC;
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
        NvInfo.Text = _nv.Available ? _nv.GpuName : "NVAPI unavailable: " + _nv.Error;
        StatusText.Text = "Ready.";
        ShowCurve();
        NavOverview.IsChecked = true;
        if (_s.Error is not null) StatusText.Text = "Sensors unavailable: " + _s.Error;
        _t.Tick += (_, _) => Tick();
        _t.Start();
        Closed += (_, _) => { _log?.Dispose(); _dash.Dispose(); _s.FanAuto(); _s.Dispose(); _nv.Dispose(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var h = new WindowInteropHelper(this).Handle;
        int on = 1, cap = 0x120D0B; // dark title bar, caption colour #0B0D12 (BGR)
        DwmSetWindowAttribute(h, 20, ref on, 4);
        DwmSetWindowAttribute(h, 35, ref cap, 4);
    }

    void Nav(object s, RoutedEventArgs e)
    {
        var tag = (string)((RadioButton)s).Tag;
        foreach (var p in new FrameworkElement[] { PageOverview, PageTuning, PageCooling, PageGames, PageSensors, PageSettings })
            p.Visibility = p.Name == tag ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "PageGames") GameList.ItemsSource = GameProfileStore.Load().Keys.ToList();
    }

    void ShowCurve() => CurveText.Text = string.Join("   ·   ", _curve.Select(p => $"{p.Temp:0}°C → {p.Pct:0}%"));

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
        if (PageSensors.Visibility == Visibility.Visible)
        {
            var q = FilterBox.Text.Trim();
            SensorGrid.ItemsSource = q == "" ? r : r.Where(x =>
                x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || x.Hardware.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var temp = _s.GpuTemp();
        var load = _s.GpuValue(SensorType.Load, "Core");
        var power = _s.GpuValue(SensorType.Power);
        var clock = _s.GpuValue(SensorType.Clock, "Core");
        float tv = temp ?? 0, lv = load ?? 0, pv = power ?? 0, cv = clock ?? 0;
        GTemp.Value = tv; GTemp.Accent = tv < 70 ? Green : tv < 82 ? Amber : Red;
        GLoad.Value = lv; GPower.Value = pv; GClock.Value = cv;
        _peakP = Math.Max(_peakP, pv); _peakC = Math.Max(_peakC, cv);
        GPower.Max = Math.Max(100, Math.Ceiling(_peakP / 50) * 50);
        GClock.Max = Math.Max(2000, Math.Ceiling(_peakC / 500) * 500);
        ChartTemp.Push(tv); ChartLoad.Push(lv); ChartPower.Push(pv); ChartClock.Push(cv);

        // Energy and cost
        var now = DateTime.Now; var dt = (now - _last).TotalSeconds; _last = now;
        if (power is float pw) _wh += pw * dt / 3600.0;
        var kwh = _wh / 1000.0;
        EnergyText.Text = $"Energy since reset: {kwh:0.000} kWh · cost {kwh * D(PriceBox.Text, 0.10):0.00}";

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

    // Safety watchdog: fans to 100% above the soft limit, overclock reset above the hard limit.
    void Watchdog(float? temp)
    {
        if (WatchBox.IsChecked != true || temp is not float t) return;
        double soft = SoftSlider.Value, hard = HardSlider.Value;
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
        (int)CoreSlider.Value, (int)MemSlider.Value, (float)PowerPctSlider.Value);

    void ApplyProfile(Profile p, bool toGpu)
    {
        PowerBox.Text = p.PowerLimitW.ToString();
        ClockBox.Text = p.Clocks;
        AutoFan.IsChecked = p.AutoFan;
        _curve = p.Curve;
        CoreSlider.Value = p.CoreOffsetMhz;
        MemSlider.Value = p.MemOffsetMhz;
        PowerPctSlider.Value = p.PowerPercent;
        ShowCurve();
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
        GameList.ItemsSource = d.Keys.ToList();
    }

    void RemoveGame(object s, RoutedEventArgs e)
    {
        var d = GameProfileStore.Load();
        StatusText.Text = d.Remove(GameName()) ? "Removed game profile" : "No profile with that name";
        GameProfileStore.Save(d);
        GameList.ItemsSource = d.Keys.ToList();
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
        int core = (int)CoreSlider.Value, mem = (int)MemSlider.Value;
        float pct = (float)PowerPctSlider.Value;
        if (MessageBox.Show($"Apply core {core:+#;-#;0} MHz, memory {mem:+#;-#;0} MHz, power {pct}%?\nUnstable settings can crash the system.",
                "NovaTune", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        MessageBox.Show(_nv.Apply(core, mem, pct));
    }

    void ResetNvapi(object s, RoutedEventArgs e)
    {
        CoreSlider.Value = 0; MemSlider.Value = 0; PowerPctSlider.Value = 100;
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
