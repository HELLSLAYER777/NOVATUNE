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
    List<FanPoint> _curve = FanCurve.Default.ToList();
    int _fanLast = -1;
    double _fanRef;
    StreamWriter? _log;
    double _wh;
    DateTime _last = DateTime.Now;
    int _tick;
    bool _tripped, _hardDone;
    string? _game;
    Profile? _baseline;
    readonly RtssOsd _osd = new();
    List<VfPoint> _pts = new();
    bool _osdAllowed = true;
    static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
        { "explorer", "ApplicationFrameHost", "TextInputHost", "SystemSettings", "ShellExperienceHost", "SearchHost", "NovaTune" };

    public MainWindow()
    {
        InitializeComponent();
        NvInfo.Text = _nv.Available ? _nv.GpuName : "NVAPI unavailable: " + _nv.Error;
        StatusText.Text = "Ready.";
        ShowCurve();
        RefreshPresets();
        ApplyDriverLimits();
        Editor.Changed += CurveChanged;
        Editor.ShiftProvider = () => ShiftBox.IsChecked == true;
        NavOverview.IsChecked = true;
        if (_s.Error is not null) StatusText.Text = "Sensors unavailable: " + _s.Error;
        _t.Tick += (_, _) => Tick();
        _t.Start();
        Closed += (_, _) => { _log?.Dispose(); _dash.Dispose(); FanDefault(); _s.Dispose(); _nv.Dispose(); _osd.Dispose(); };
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
        foreach (var p in new FrameworkElement[] { PageOverview, PageTuning, PageCurve, PageCooling, PageGames, PageOsd, PageSensors, PageSettings })
            p.Visibility = p.Name == tag ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "PageGames") { RefreshProcs(); RefreshSaved(); }
        if (tag == "PageCurve") LoadCurve();
        if (tag == "PageCooling") RefreshPresets();
    }

    // Slider ranges follow exactly what the driver reports, so nothing beyond it can be selected.
    void ApplyDriverLimits()
    {
        var l = _nv.ReadLimits();
        if (l is null) { StatusText.Text = "Driver limits unavailable, using default slider ranges."; return; }
        SetRange(CoreSlider, l.CoreMin, l.CoreMax);
        SetRange(MemSlider, l.MemMin, l.MemMax);
        if (l.PowerMin is double a && l.PowerMax is double b) SetRange(PowerPctSlider, a, b);
        StatusText.Text = $"Slider limits from the driver: core {l.CoreMin:+0;-0;0} to {l.CoreMax:+0;-0;0} MHz, memory {l.MemMin:+0;-0;0} to {l.MemMax:+0;-0;0} MHz"
            + (l.PowerMin is double p0 && l.PowerMax is double p1 ? $", power {p0:0} to {p1:0} %." : ".");
        if (Tuner.PowerRange() is (double lo, double hi))
            PowerBox.ToolTip = $"Allowed by the driver: {lo:0} to {hi:0} W";
    }

    static void SetRange(Slider s, double min, double max)
    {
        s.IsEnabled = max > min; // a range of zero means the driver does not allow changing it
        s.Minimum = min; s.Maximum = Math.Max(min, max);
    }

    void ShowCurve() => FanEditor.SetPoints(_curve);

    static string F(float? v, string unit) => v is float x ? $"{x:0} {unit}" : "--";
    static float? R(float? v) => v is float x ? MathF.Round(x) : null;
    static int I(string s) => int.TryParse(s, out var v) ? v : 0;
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
        if (PageCurve.Visibility == Visibility.Visible) { Editor.LiveMv = _nv.CurrentMv(); Editor.Refresh(); }
        if (PageCooling.Visibility == Visibility.Visible) { FanEditor.LiveTemp = temp; FanEditor.LiveFan = _fanLast >= 0 ? _fanLast : null; FanEditor.Refresh(); }
        UpdateOsd(temp, load, power, clock);

        // Energy and cost
        var now = DateTime.Now; var dt = (now - _last).TotalSeconds; _last = now;
        if (power is float pw) _wh += pw * dt / 3600.0;
        var kwh = _wh / 1000.0;
        EnergyText.Text = $"Energy since reset: {kwh:0.000} kWh · cost {kwh * D(PriceBox.Text, 0.10):0.00}";

        try { Watchdog(temp); if (_tick % 3 == 0) GameWatch(); }
        catch (Exception ex) { StatusText.Text = "Error: " + ex.Message; }

        if (!_tripped && AutoFan.IsChecked == true && temp is float t)
            RunFan(t);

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
            SetFanPct(100);
            _fanLast = -1;
        }
        if (t >= hard && !_hardDone)
        {
            _hardDone = true;
            StatusText.Text = $"Watchdog: {t:0} °C, overclock reset to stock. " + _nv.Apply(0, 0, 100).Trim();
        }
        if (_tripped && t < soft - 8)
        {
            _tripped = false; _hardDone = false;
            if (AutoFan.IsChecked != true) FanDefault();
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
            _osdAllowed = games[hit].Osd;
            StatusText.Text = $"Game profile active: {hit}. " + StatusText.Text;
        }
        else if (_baseline is not null)
        {
            ApplyProfile(_baseline, true);
            _baseline = null;
            _osdAllowed = true;
        }
        _game = hit;
    }

    Profile CurrentProfile() => new(int.Parse(PowerBox.Text), ClockBox.Text, AutoFan.IsChecked == true, _curve,
        (int)CoreSlider.Value, (int)MemSlider.Value, (float)PowerPctSlider.Value,
        I(UvMvBox.Text), I(UvMhzBox.Text), GameOsdBox.IsChecked == true);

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
        UvMvBox.Text = p.UvMv.ToString();
        UvMhzBox.Text = p.UvMhz.ToString();
        GameOsdBox.IsChecked = p.Osd;
        if (toGpu && _nv.Available)
        {
            StatusText.Text = _nv.Apply(p.CoreOffsetMhz, p.MemOffsetMhz, p.PowerPercent).Trim();
            if (p.UvMv > 0 && p.UvMhz > 0) StatusText.Text += " " + _nv.ApplyUndervolt(p.UvMv, p.UvMhz);
        }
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
        RefreshSaved();
    }

    void RemoveGame(object s, RoutedEventArgs e)
    {
        var d = GameProfileStore.Load();
        StatusText.Text = d.Remove(GameName()) ? "Removed game profile" : "No profile with that name";
        GameProfileStore.Save(d);
        RefreshSaved();
    }

    // ---- Games: process picker and saved profiles ----
    void RefreshProcs()
    {
        var q = ProcFilter.Text.Trim();
        var hooked = _osd.Connected ? _osd.Apps().Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>();
        var list = new List<ProcInfo>();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.MainWindowHandle == IntPtr.Zero || p.Id == Environment.ProcessId || Skip.Contains(p.ProcessName)) continue;
                    var title = p.MainWindowTitle; if (title == "") continue;
                    if (q != "" && !p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) && !title.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(new ProcInfo(p.ProcessName, title, (int)(p.WorkingSet64 / 1048576), hooked.Contains(p.ProcessName) ? "●" : ""));
                }
                catch { }
            }
        ProcGrid.ItemsSource = list.OrderByDescending(x => x.Rtss).ThenByDescending(x => x.MemMB).ToList();
    }

    void RefreshSaved() => SavedGrid.ItemsSource = GameProfileStore.Load().Select(kv => new GameRow(kv.Key,
        kv.Value.CoreOffsetMhz, kv.Value.MemOffsetMhz, kv.Value.PowerPercent, kv.Value.UvMv, kv.Value.UvMhz, kv.Value.Osd ? "on" : "off")).ToList();

    void RefreshProcsClick(object s, RoutedEventArgs e) => RefreshProcs();
    void ProcFilterChanged(object s, TextChangedEventArgs e) { if (IsLoaded) RefreshProcs(); }
    void ProcSelected(object s, SelectionChangedEventArgs e) { if (ProcGrid.SelectedItem is ProcInfo p) GameBox.Text = p.Name; }

    void SavedSelected(object s, SelectionChangedEventArgs e)
    {
        if (SavedGrid.SelectedItem is not GameRow g) return;
        GameBox.Text = g.Game;
        if (GameProfileStore.Load().TryGetValue(g.Game, out var p)) ApplyProfile(p, false);
    }

    void ApplyGameNow(object s, RoutedEventArgs e)
    {
        if (GameProfileStore.Load().TryGetValue(GameName(), out var p)) ApplyProfile(p, true);
        else StatusText.Text = "No saved profile with that name.";
    }

    // ---- V/F curve ----
    void LoadCurve()
    {
        if (!_nv.Available) { StatusText.Text = "NVAPI unavailable: " + _nv.Error; return; }
        try
        {
            _pts = _nv.ReadCurve(); Editor.SetPoints(_pts);
            StatusText.Text = $"V/F curve loaded: {_pts.Count} points.";
        }
        catch (Exception ex) { StatusText.Text = "Cannot read the V/F curve on this GPU/driver: " + ex.Message; }
    }

    void CurveChanged()
    {
        if (Editor.Selected < 0 || Editor.Selected >= _pts.Count) return;
        var p = _pts[Editor.Selected];
        PointInfo.Text = $"{p.Mv:0} mV · {p.TargetMhz:0} MHz (stock {p.BaseMhz:0}, change {p.TargetMhz - p.BaseMhz:+0;-0;0} MHz)";
    }

    VfPoint? Sel => Editor.Selected >= 0 && Editor.Selected < _pts.Count ? _pts[Editor.Selected] : null;

    void FlattenSel(object s, RoutedEventArgs e)
    {
        if (Sel is not VfPoint p) return;
        VfMath.Flatten(_pts, p.Mv, p.TargetMhz); Editor.Refresh();
        StatusText.Text = $"Preview: nothing above {p.Mv:0} mV exceeds {p.TargetMhz:0} MHz. Press Apply curve to GPU.";
    }
    void UseSelected(object s, RoutedEventArgs e)
    {
        if (Sel is not VfPoint p) return;
        UvMvBox.Text = $"{p.Mv:0}"; UvMhzBox.Text = $"{p.TargetMhz:0}";
    }
    void PreviewUv(object s, RoutedEventArgs e)
    {
        if (_pts.Count == 0 || I(UvMvBox.Text) <= 0 || I(UvMhzBox.Text) <= 0) return;
        VfMath.Flatten(_pts, I(UvMvBox.Text), I(UvMhzBox.Text)); Editor.Refresh();
        StatusText.Text = "Undervolt preview ready. Press Apply curve to GPU.";
    }
    void OffsetCurve(object s, RoutedEventArgs e) { VfMath.Offset(_pts, OffsetSlider.Value); Editor.Refresh(); }
    void ResetCurve(object s, RoutedEventArgs e) { VfMath.Reset(_pts); Editor.Refresh(); }
    void ReloadCurve(object s, RoutedEventArgs e) => LoadCurve();

    void ApplyCurveClick(object s, RoutedEventArgs e)
    {
        if (_pts.Count == 0) return;
        if (MessageBox.Show("Write this V/F curve to the GPU?\nAn unstable undervolt can crash games or the driver. Settings reset after a reboot.",
                "NovaTune", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        StatusText.Text = _nv.ApplyCurve(_pts);
        LoadCurve();
    }

    void LockSel(object s, RoutedEventArgs e)
    {
        if (Sel is not VfPoint p) return;
        StatusText.Text = _nv.PinClock(p.TargetMhz); Editor.LockMv = p.Mv; Editor.Refresh();
    }
    void UnlockV(object s, RoutedEventArgs e) { StatusText.Text = _nv.ReleasePin(); Editor.LockMv = null; Editor.Refresh(); }

    // ---- OSD (RTSS) ----
    void UpdateOsd(float? temp, float? load, float? power, float? clock)
    {
        try
        {
            if (!_osd.Connected && _tick % 3 == 0) _osd.Open();
            var app = _osd.Connected ? _osd.Apps().OrderByDescending(a => a.Fps).FirstOrDefault() : null;
            OsdStatus.Text = !_osd.Connected ? "RTSS not detected. Start RivaTuner Statistics Server."
                : app is null ? "RTSS connected. No game detected." : $"RTSS connected · {app.Name} · {app.Fps:0} FPS";
            if (OsdEnable.IsChecked != true || !_osdAllowed || (OsdGameOnly.IsChecked == true && app is null))
            { _osd.Clear(); OsdPreview.Text = ""; return; }

            var p = new List<string>();
            if (OsdFps.IsChecked == true && app is not null) p.Add($"FPS {app.Fps:0}");
            if (OsdFrame.IsChecked == true && app is not null) p.Add($"{app.FrameMs:0.0} ms");
            if (OsdTemp.IsChecked == true) p.Add("GPU " + F(temp, "°C"));
            if (OsdLoad.IsChecked == true) p.Add("GPU load " + F(load, "%"));
            if (OsdPower.IsChecked == true) p.Add("GPU " + F(power, "W"));
            if (OsdClock.IsChecked == true) p.Add("GPU " + F(clock, "MHz"));
            if (OsdVram.IsChecked == true) p.Add("VRAM " + F(_s.GpuValue(SensorType.SmallData, "Memory Used"), "MB"));
            if (OsdCpuLoad.IsChecked == true) p.Add("CPU load " + F(_s.CpuValue(SensorType.Load, "Total"), "%"));
            if (OsdCpuTemp.IsChecked == true) p.Add("CPU " + F(_s.CpuValue(SensorType.Temperature), "°C"));
            var text = string.Join(OsdSingle.IsChecked == true ? "  |  " : "\n", p);
            OsdPreview.Text = text;
            _osd.Write(text);
        }
        catch (Exception ex) { OsdStatus.Text = "OSD error: " + ex.Message; }
    }

    // ---- Fan control: NVML first (same as Green Curve), LibreHardwareMonitor as fallback ----
    void SetFanPct(int pct) { if (!_nv.Nvml.SetFan(pct)) _s.SetFan(pct); }
    void FanDefault() { _nv.Nvml.FanAuto(); _s.FanAuto(); _fanLast = -1; }

    // Speed goes up immediately; it only comes down once the GPU has cooled by the hysteresis.
    void RunFan(float t)
    {
        int target = (int)Math.Round(FanCurve.Evaluate(_curve, t));
        var (mn, mx) = _nv.Nvml.FanRange;
        target = Math.Clamp(target, mn, mx);
        if (_fanLast < 0 || target > _fanLast || t <= _fanRef - HystSlider.Value)
        {
            if (target != _fanLast) SetFanPct(target);
            _fanLast = target; _fanRef = t;
        }
    }

    void FanToggle(object s, RoutedEventArgs e)
    {
        _fanLast = -1;
        if (AutoFan.IsChecked != true && !_tripped) FanDefault();
    }

    void RefreshPresets() => PresetList.ItemsSource = FanPresetStore.Load().Keys.ToList();

    void PresetClick(object s, RoutedEventArgs e)
    {
        var name = (string)((Button)s).Tag;
        List<FanPoint>? pts = FanCurve.Presets.TryGetValue(name, out var a) ? a.ToList()
            : FanPresetStore.Load().TryGetValue(name, out var c) ? c.ToList() : null;
        if (pts is null) return;
        _curve = pts; FanEditor.SetPoints(_curve); _fanLast = -1;
        StatusText.Text = "Fan preset '" + name + "' loaded. Tick 'Use this curve' to run it.";
    }

    void SavePreset(object s, RoutedEventArgs e)
    {
        var name = PresetName.Text.Trim();
        if (name == "") return;
        var d = FanPresetStore.Load(); d[name] = _curve.ToList(); FanPresetStore.Save(d);
        RefreshPresets(); StatusText.Text = "Saved fan preset '" + name + "'.";
    }

    void DeletePreset(object s, RoutedEventArgs e)
    {
        var d = FanPresetStore.Load(); d.Remove((string)((Button)s).Tag); FanPresetStore.Save(d); RefreshPresets();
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

    void ShowLimits(object s, RoutedEventArgs e) { ApplyDriverLimits(); MessageBox.Show(_nv.Describe()); }

    void SaveProfile(object s, RoutedEventArgs e) => ProfileStore.Save(CurrentProfile());

    void LoadProfile(object s, RoutedEventArgs e)
    {
        var p = ProfileStore.Load();
        if (p is not null) ApplyProfile(p, false);
    }
}
