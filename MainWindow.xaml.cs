using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    List<FanPoint> _curve = FanCurve.Default.ToList();
    int _fanLast = -1;
    double _fanRef;
    StreamWriter? _log;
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
        InitFeatures();
        NavOverview.IsChecked = true;
        if (_s.Error is not null) StatusText.Text = "Sensors unavailable: " + _s.Error;
        Closed += (_, _) => { _cts.Cancel(); _log?.Dispose(); FanDefault(); _s.Dispose(); _nv.Dispose(); _osd.Dispose(); };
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
        foreach (var p in new FrameworkElement[] { PageOverview, PageAnalytics, PageTuning, PageCooling, PageGames, PageOsd, PageSensors, PageSettings })
        {
            bool on = p.Name == tag;
            p.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (on)
            {
                var tt = new TranslateTransform(0, 18); p.RenderTransform = tt;
                var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
                p.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
                tt.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
            }
        }
        if (tag == "PageGames") { RefreshProcs(); RefreshSaved(); }
        if (tag == "PageTuning" && _pts.Count == 0) LoadCurve();
        if (tag == "PageTuning") Dispatcher.InvokeAsync(() => Editor.Focus(), System.Windows.Threading.DispatcherPriority.Loaded);
        UpdateWantVolt();
        if (tag == "PageCooling") RefreshPresets();
    }

    // Slider ranges follow exactly what the driver reports, so nothing beyond it can be selected.
    void ApplyDriverLimits()
    {
        var l = _nv.ReadLimits();
        if (l is null) { StatusText.Text = "Driver limits unavailable, using default slider ranges."; return; }
        _syncing = true;
        SetRange(CoreSlider, l.CoreMin, l.CoreMax);
        SetRange(MemSlider, l.MemMin, l.MemMax);
        if (l.PowerMin is double a && l.PowerMax is double b) SetRange(PowerPctSlider, a, b);
        _syncing = false;
        StatusText.Text = $"Slider limits from the driver: core {l.CoreMin:+0;-0;0} to {l.CoreMax:+0;-0;0} MHz, memory {l.MemMin:+0;-0;0} to {l.MemMax:+0;-0;0} MHz"
            + (l.PowerMin is double p0 && l.PowerMax is double p1 ? $", power {p0:0} to {p1:0} %." : ".");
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
            ResetToStock();
            StatusText.Text = $"Watchdog: {t:0} °C, overclock reset to stock. " + StatusText.Text;
        }
        if (_tripped && t < soft - 8)
        {
            _tripped = false; _hardDone = false;
            if (AutoFan.IsChecked != true) FanDefault();
            StatusText.Text = "Watchdog: temperature back to normal";
        }
    }

    // Per-game profiles: a background scan looks for a saved game, then the profile is applied here.
    Dictionary<string, Profile> _games = GameProfileStore.Load();
    bool _scanning;

    void GameWatch()
    {
        if (AutoGameBox.IsChecked != true || _scanning || _games.Count == 0) return;
        _scanning = true;
        var names = new HashSet<string>(_games.Keys, StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(() =>
        {
            string? hit = null;
            try { foreach (var p in Process.GetProcesses()) using (p) if (hit is null && names.Contains(p.ProcessName)) hit = p.ProcessName; }
            catch { }
            return hit;
        }).ContinueWith(t => Dispatcher.InvokeAsync(() => { _scanning = false; ApplyGameState(t.Result); }));
    }

    void ApplyGameState(string? hit)
    {
        if (hit == _game) return;
        try
        {
            if (hit is not null && _games.TryGetValue(hit, out var gp))
            {
                _baseline ??= CurrentProfile();
                ApplyProfile(gp, true);
                _osdAllowed = gp.Osd;
                StatusText.Text = $"Game profile active: {hit}. " + StatusText.Text;
            }
            else if (_baseline is not null)
            {
                ApplyProfile(_baseline, true);
                _baseline = null;
                _osdAllowed = true;
            }
        }
        catch (Exception ex) { StatusText.Text = "Error: " + ex.Message; }
        _game = hit;
    }

    Profile CurrentProfile() => new(0, "", AutoFan.IsChecked == true, _curve,
        (int)CoreSlider.Value, (int)MemSlider.Value, (float)PowerPctSlider.Value,
        I(UvMvBox.Text), I(UvMhzBox.Text), GameOsdBox.IsChecked == true);

    void ApplyProfile(Profile p, bool toGpu)
    {
        AutoFan.IsChecked = p.AutoFan;
        _curve = p.Curve;
        MemSlider.Value = p.MemOffsetMhz;
        PowerPctSlider.Value = p.PowerPercent;
        SetCoreUi(p.CoreOffsetMhz);
        ShowCurve();
        UvMvBox.Text = p.UvMv.ToString();
        UvMhzBox.Text = p.UvMhz.ToString();
        GameOsdBox.IsChecked = p.Osd;
        if (toGpu && _nv.Available)
        {
            if (p.UvMv > 0 && p.UvMhz > 0 && EnsureCurve())
            {
                VfMath.Offset(_pts, p.CoreOffsetMhz); VfMath.Flatten(_pts, p.UvMv, p.UvMhz); Editor.Refresh();
            }
            StatusText.Text = ApplyAll().Trim();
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
        var d = GameProfileStore.Load(); d[n] = CurrentProfile(); GameProfileStore.Save(d); _games = d;
        StatusText.Text = $"Saved profile for {n}";
        RefreshSaved();
    }

    void RemoveGame(object s, RoutedEventArgs e)
    {
        var d = GameProfileStore.Load();
        StatusText.Text = d.Remove(GameName()) ? "Removed game profile" : "No profile with that name";
        GameProfileStore.Save(d); _games = d;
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
    bool _syncing;

    void LoadCurve()
    {
        if (!_nv.Available) { StatusText.Text = "NVAPI unavailable: " + _nv.Error; UpdateCurveMode(); return; }
        try
        {
            int sel = Editor.Selected;
            _pts = _nv.ReadCurve(); Editor.SetPoints(_pts);
            if (sel >= 0 && sel < _pts.Count) Editor.Selected = sel;
            Editor.Refresh();
            StatusText.Text = $"Curve loaded: {_pts.Count} points.";
        }
        catch (Exception ex)
        {
            _pts = new List<VfPoint>(); Editor.SetPoints(_pts);
            StatusText.Text = "The curve is not available on this GPU or driver (" + ex.Message + "). The core slider uses the driver offset instead.";
        }
        UpdateCurveMode();
    }

    // Reads the curve in the background of an apply, when the page was never opened.
    bool EnsureCurve()
    {
        if (_pts.Count == 0)
        {
            try { _pts = _nv.ReadCurve(); Editor.SetPoints(_pts); } catch { return false; }
            UpdateCurveMode();
        }
        return _pts.Count > 0;
    }

    void UpdateCurveMode() => CurveModeText.Text = _pts.Count > 0
        ? "Core clock mode: curve. The core slider shifts the whole curve, and you can fine-tune single points on the chart."
        : "Core clock mode: driver offset. The curve could not be read, so the core slider sets the driver's core offset.";

    void CurveChanged()
    {
        if (Sel is not VfPoint p) return;
        PointInfo.Text = $"{p.Mv:0} mV  ·  stock {p.BaseMhz:0} MHz  ·  change {p.TargetMhz - p.BaseMhz:+0;-0;0} MHz";
        if (!PointMhzBox.IsKeyboardFocused) PointMhzBox.Text = $"{p.TargetMhz:0}";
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
    void ResetCurve(object s, RoutedEventArgs e)
    {
        VfMath.Reset(_pts); _syncing = true; CoreSlider.Value = 0; _syncing = false; Editor.Refresh();
    }
    void ReloadCurve(object s, RoutedEventArgs e) => LoadCurve();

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
            _app = app;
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
            if (OsdVram.IsChecked == true) p.Add("VRAM " + F(_cur?.Vram, "MB"));
            if (OsdCpuLoad.IsChecked == true) p.Add("CPU load " + F(_cur?.CpuLoad, "%"));
            if (OsdCpuTemp.IsChecked == true) p.Add("CPU " + F(_cur?.CpuTemp, "°C"));
            var text = string.Join(OsdSingle.IsChecked == true ? "  |  " : "\n", p);
            OsdPreview.Text = text;
            _osd.Write(text);
        }
        catch (Exception ex) { OsdStatus.Text = "OSD error: " + ex.Message; }
    }

    // ---- Fan control: NVML first, LibreHardwareMonitor as fallback ----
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

    // The one apply path: memory, power and the core clock (curve or driver offset), with NVAPI fallbacks.
    string ApplyAll()
    {
        if (_pts.Count == 0 && EnsureCurve()) VfMath.Offset(_pts, CoreSlider.Value);
        return _nv.ApplyTuning((int)CoreSlider.Value, (int)MemSlider.Value, (float)PowerPctSlider.Value, _pts.Count > 0 ? _pts : null);
    }

    // Sets the core slider from code and, in curve mode, moves the whole curve preview to match.
    void SetCoreUi(double v)
    {
        _syncing = true; CoreSlider.Value = v; _syncing = false;
        if (_pts.Count > 0) { VfMath.Offset(_pts, CoreSlider.Value); Editor.Refresh(); }
    }

    // Dragging or typing in the core slider shifts every point of the curve by the change.
    void CoreChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || _pts.Count == 0) return;
        double d = e.NewValue - e.OldValue;
        foreach (var p in _pts) p.TargetMhz += d;
        Editor.Refresh();
    }

    void ApplyNvapi(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show($"Apply core {CoreSlider.Value:+0;-0;0} MHz, memory {MemSlider.Value:+0;-0;0} MHz and power {PowerPctSlider.Value:0}% (with the curve shown)?\nUnstable settings can crash the system.",
                "NovaTune", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var text = ApplyAll().Trim();
        LoadCurve();
        StatusText.Text = text.Replace("\r", "").Replace('\n', ' ');
        MessageBox.Show(text);
    }

    void ResetToStock()
    {
        MemSlider.Value = 0; PowerPctSlider.Value = 100; SetCoreUi(0);
        if (_pts.Count > 0) VfMath.Reset(_pts);
        var text = ApplyAll().Trim();
        LoadCurve();
        StatusText.Text = text.Replace("\r", "").Replace('\n', ' ');
    }

    void ResetNvapi(object s, RoutedEventArgs e) => ResetToStock();

    // Typed values: apply the number when Enter is pressed or the box loses focus.
    void NumCommit(object s, RoutedEventArgs e)
    {
        if (s is not TextBox tb) return;
        var be = tb.GetBindingExpression(TextBox.TextProperty);
        be?.UpdateSource(); be?.UpdateTarget(); // the second call shows the value the slider actually accepted
    }

    void NumKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { NumCommit(s, e); e.Handled = true; } }

    void PointCommit(object s, RoutedEventArgs e)
    {
        if (double.TryParse(PointMhzBox.Text, out var mhz)) Editor.SetSelectedTarget(mhz);
        if (Sel is VfPoint p) PointMhzBox.Text = $"{p.TargetMhz:0}";
    }

    void PointKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { PointCommit(s, e); e.Handled = true; Editor.Focus(); } }

    void ShowLimits(object s, RoutedEventArgs e) { ApplyDriverLimits(); MessageBox.Show(_nv.Describe()); }

    void SaveProfile(object s, RoutedEventArgs e) => ProfileStore.Save(CurrentProfile());

    void LoadProfile(object s, RoutedEventArgs e)
    {
        var p = ProfileStore.Load();
        if (p is not null) ApplyProfile(p, false);
    }
}
