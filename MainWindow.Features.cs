using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LibreHardwareMonitor.Hardware;
namespace NovaTune;

// Customizable dashboard, analytics, tray, settings, quick profiles and startup actions.
public partial class MainWindow
{
    readonly Dictionary<string, Border> _gaugeCards = new(), _chartCards = new();
    readonly Dictionary<string, Gauge> _gauges = new();
    readonly Dictionary<string, AreaChart> _charts = new();
    readonly Dictionary<string, double> _peaks = new();
    readonly SessionStats _stats = new();
    readonly TrayIcon _tray = new();
    readonly AppSettings _cfg = AppSettings.Load();
    static readonly Color Gc = Color.FromRgb(0x34, 0xD3, 0x99), Ac = Color.FromRgb(0xFB, 0xBF, 0x24), Rc = Color.FromRgb(0xF8, 0x71, 0x71);
    readonly Dictionary<string, int> _zones = new();
    sealed record Snap(SensorSample S, double? Volt, ulong? Throttle, int[] Fans, uint? LimitMw, List<TelemRow>? Telem);
    volatile Snap? _snap;
    SensorSample? _cur;
    readonly CancellationTokenSource _cts = new();
    volatile bool _wantVolt, _wantTelem;
    int _tickPending;
    RtssApp? _app;
    bool _exiting, _loadingCfg, _tipShown;
    int _stableTicks;

    void InitFeatures()
    {
        AttachHoverAll(this);
        _loadingCfg = true;
        OptTray.IsChecked = _cfg.MinimizeToTray; OptCloseTray.IsChecked = _cfg.CloseToTray;
        OptStartMin.IsChecked = _cfg.StartMinimized; OptApplyStart.IsChecked = _cfg.ApplyOnStart;
        OptAutostart.IsChecked = Autostart.IsEnabled();
        _loadingCfg = false;

        foreach (var m in Metrics.All) BuildCards(m);
        foreach (var m in Metrics.All)
        {
            GaugePicker.Children.Add(Picker(m, _cfg.Gauges));
            ChartPicker.Children.Add(Picker(m, _cfg.Charts));
        }
        BuildDashboard();

        _tray.OpenRequested += () => Dispatcher.Invoke(ShowFromTray);
        _tray.ExitRequested += () => Dispatcher.Invoke(() => { _exiting = true; Close(); });
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized && _cfg.MinimizeToTray) HideToTray(); };
        Closing += (_, e) => { if (!_exiting && _cfg.CloseToTray) { e.Cancel = true; HideToTray(); } };
        Closed += (_, _) => _tray.Dispose();
        Loaded += (_, _) => StartupActions();
        StartSampler();
    }

    // All slow reads (sensors, drivers) happen here, off the UI thread. The UI only receives the finished result.
    void StartSampler()
    {
        _ = Task.Run(async () =>
        {
            var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                do
                {
                    try
                    {
                        var sample = _s.Sample();
                        var thr = _nv.Nvml.ThrottleReasons();
                        _snap = new Snap(sample, _wantVolt ? _nv.CurrentMv() : null, thr, _nv.Nvml.FanSpeeds(), _nv.Nvml.PowerEnforcedMw(),
                            _wantTelem ? TelemetryRows.Build(_nv.Nvml, _nv.CurrentMv(), sample, thr) : null);
                        if (Interlocked.Exchange(ref _tickPending, 1) == 0)
                            _ = Dispatcher.InvokeAsync(() => { try { Tick(); } finally { Interlocked.Exchange(ref _tickPending, 0); } }, DispatcherPriority.Background);
                    }
                    catch { }
                } while (await timer.WaitForNextTickAsync(_cts.Token));
            }
            catch (OperationCanceledException) { }
        });
    }

    // Live voltage is only read while something on screen needs it.
    void UpdateWantVolt() =>
        _wantVolt = _cfg.Gauges.Contains("gpu_volt") || _cfg.Charts.Contains("gpu_volt") || PageTuning.Visibility == Visibility.Visible;

    // ---- dashboard ----
    void BuildCards(Metric m)
    {
        var col = (Color)ColorConverter.ConvertFromString(m.Color);
        var g = new Gauge { Height = 150, Max = m.Max > 0 ? m.Max : 100, Label = m.Unit, Accent = new SolidColorBrush(col) };
        var title = new TextBlock { Text = m.Name, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6), Foreground = Ui.Muted, FontWeight = FontWeights.SemiBold };
        var stack = new StackPanel(); stack.Children.Add(title); stack.Children.Add(g);
        _gauges[m.Id] = g;
        _gaugeCards[m.Id] = new Border { Style = (Style)FindResource("CardStyle"), Width = 215, Child = stack, ToolTip = m.Note };

        var chart = new AreaChart { Title = m.Name.ToUpperInvariant(), Unit = m.Unit, Stroke = col, Max = m.Max };
        _charts[m.Id] = chart;
        _chartCards[m.Id] = new Border { Style = (Style)FindResource("CardStyle"), Padding = new Thickness(0), Height = 250, Child = chart, ToolTip = m.Note };
        AttachHover(_gaugeCards[m.Id]); AttachHover(_chartCards[m.Id]);
    }

    CheckBox Picker(Metric m, List<string> selection)
    {
        var cb = new CheckBox { Content = m.Name, ToolTip = m.Note, IsChecked = selection.Contains(m.Id), Width = 260, Margin = new Thickness(0, 8, 12, 0) };
        RoutedEventHandler h = (_, _) =>
        {
            if (cb.IsChecked == true) { if (!selection.Contains(m.Id)) selection.Add(m.Id); } else selection.Remove(m.Id);
            _cfg.Save(); BuildDashboard();
        };
        cb.Checked += h; cb.Unchecked += h;
        return cb;
    }

    void BuildDashboard()
    {
        GaugeHost.Children.Clear(); ChartHost.Children.Clear();
        foreach (var id in _cfg.Gauges.Where(_gaugeCards.ContainsKey)) GaugeHost.Children.Add(_gaugeCards[id]);
        var charts = _cfg.Charts.Where(_chartCards.ContainsKey).ToList();
        foreach (var id in charts) ChartHost.Children.Add(_chartCards[id]);
        ChartHost.Columns = charts.Count <= 1 ? 1 : charts.Count <= 4 ? 2 : 3;
        bool compact = _cfg.CompactDashboard;
        foreach (var gc in _gaugeCards.Values) { gc.Width = compact ? 170 : 215; if (gc.Child is StackPanel sp && sp.Children.OfType<Gauge>().FirstOrDefault() is Gauge gg) gg.Height = compact ? 110 : 150; }
        foreach (var cc in _chartCards.Values) cc.Height = compact ? 190 : 250;
        int n = 0;
        foreach (var card in GaugeHost.Children.OfType<Border>().Concat(ChartHost.Children.OfType<Border>())) Enter(card, n++);
        UpdateWantVolt();
    }

    // Cards fade and rise into place one after another.
    static void Enter(Border b, int n)
    {
        var delay = TimeSpan.FromMilliseconds(55 * n);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        b.Opacity = 0;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(380)) { BeginTime = delay, EasingFunction = ease };
        fade.Completed += (_, _) => { b.BeginAnimation(OpacityProperty, null); b.Opacity = 1; };
        b.BeginAnimation(OpacityProperty, fade);
        if (b.RenderTransform is TranslateTransform tt)
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(420)) { BeginTime = delay, EasingFunction = ease });
    }

    // Cards lift slightly and their border glows when the mouse is over them.
    void AttachHover(Border b)
    {
        var tt = new TranslateTransform(); b.RenderTransform = tt;
        var line = ((SolidColorBrush)FindResource("Line")).Color;
        var brush = new SolidColorBrush(line); b.BorderBrush = brush;
        var glow = Color.FromRgb(0x3A, 0x5A, 0xA6);
        DoubleAnimation Y(double to) => new(to, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        b.MouseEnter += (_, _) => { tt.BeginAnimation(TranslateTransform.YProperty, Y(-3)); brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(glow, TimeSpan.FromMilliseconds(170))); };
        b.MouseLeave += (_, _) => { tt.BeginAnimation(TranslateTransform.YProperty, Y(0)); brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(line, TimeSpan.FromMilliseconds(240))); };
    }

    void AttachHoverAll(DependencyObject d)
    {
        var card = (Style)FindResource("CardStyle");
        foreach (var c in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>())
        {
            if (c is Border b && b.Style == card && (b.Tag as string) != "nohover" && b.Child is not (DataGrid or CurveEditor or FanCurveEditor)) AttachHover(b);
            AttachHoverAll(c);
        }
    }

    void ToggleCustomize(object s, RoutedEventArgs e) =>
        CustomizePanel.Visibility = CustomizePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    static double NiceMax(double peak)
    {
        double step = peak < 50 ? 10 : peak < 500 ? 50 : peak < 5000 ? 500 : 1000;
        return Math.Max(step, Math.Ceiling(peak * 1.1 / step) * step);
    }

    void TickCore()
    {
        var snap = _snap; if (snap is null) return;
        _tick++;
        var S = snap.S; _cur = S; _limitMw = snap.LimitMw; _fans = snap.Fans; _throttle = snap.Throttle;
        var r = S.Readings;
        if (PageSensors.Visibility == Visibility.Visible)
        {
            var q = FilterBox.Text.Trim();
            SensorGrid.ItemsSource = q == "" ? r : r.Where(x =>
                x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || x.Hardware.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var temp = S.GpuTemp; var load = S.GpuLoad; var power = S.GpuPower is float rawPower ? (float?)(rawPower * (float)_cfg.PowerScale) : null; var clock = S.GpuClock;
        UpdateOsd(temp, load, power, clock); // also refreshes _app (RTSS frame data)

        var v = new Dictionary<string, double?>
        {
            ["gpu_temp"] = temp, ["gpu_load"] = load, ["gpu_power"] = power, ["gpu_clock"] = clock,
            ["gpu_memclock"] = S.MemClock,
            ["vram"] = S.Vram,
            ["gpu_fan"] = S.FanPct,
            ["gpu_volt"] = snap.Volt,
            ["cpu_load"] = S.CpuLoad,
            ["cpu_temp"] = S.CpuTemp,
            ["ram"] = S.Ram,
            ["fps"] = _app?.Fps, ["frametime"] = _app?.FrameMs,
        };
        if (clock is float clk && power is float pwr && pwr > 1) v["efficiency"] = clk / pwr;
        if (_app is not null && _app.Fps > 0 && power is float pw2 && pw2 > 1) v["fps_watt"] = _app.Fps / pw2;
        if (temp is float tmp) v["headroom"] = Math.Max(0, SoftSlider.Value - tmp);

        foreach (var m in Metrics.All)
        {
            v.TryGetValue(m.Id, out var o);
            double val = o ?? 0;
            _charts[m.Id].Push((float)val);
            var g = _gauges[m.Id]; g.AnimateTo(val);
            if (m.Max <= 0)
            {
                _peaks[m.Id] = Math.Max(_peaks.GetValueOrDefault(m.Id), val);
                double floor = m.Id is "gpu_clock" or "gpu_memclock" ? 2000 : m.Id == "gpu_power" ? 100 : m.Id == "vram" ? 4000 : 10;
                g.Max = Math.Max(floor, NiceMax(_peaks[m.Id]));
            }
            if (m.Id is "gpu_temp" or "cpu_temp")
            {
                int zone = val < 70 ? 0 : val < 82 ? 1 : 2;
                if (!_zones.TryGetValue(m.Id, out var last) || last != zone) { _zones[m.Id] = zone; g.SetAccent(zone == 0 ? Gc : zone == 1 ? Ac : Rc); }
            }
            if (o.HasValue) _stats.Add(m.Id, val);
        }

        // What is holding the GPU back?
        var lim = NvmlApi.Limiter(snap.Throttle);
        LimiterText.Text = "Limiter: " + lim.Label;
        LimiterText.Foreground = lim.Kind switch { "none" => Green, "unknown" => Ui.Muted, "power" => Amber, _ => Red };
        if (load is float lw && lw > 85 && temp is float tw) _stats.Busy(tw, lim.Kind);
        _tray.SetText($"NovaTune · {F(temp, "°C")} · {F(load, "%")}");
        if (_tick == 3 || (PageSettings.Visibility == Visibility.Visible && _tick % 2 == 0)) UpdateDriverStatus();
        if (PageTelemetry.Visibility == Visibility.Visible && snap.Telem is not null && _tick % 2 == 0) TelemGrid.ItemsSource = snap.Telem;
        if (PageAdvanced.Visibility == Visibility.Visible && _tick % 2 == 0) UpdateAdvancedReadings();

        if (PageAnalytics.Visibility == Visibility.Visible)
        {
            if (_tick % 2 == 0) StatsGrid.ItemsSource = _stats.Rows();
            SessionText.Text = _stats.Summary();
            if (_tick % 5 == 0 || InsightText.Text == "") InsightText.Text = _stats.Insights();
        }
        if (PageTuning.Visibility == Visibility.Visible) { Editor.LiveMv = snap.Volt; Editor.LiveMhz = S.GpuClock; Editor.Refresh(); }
        if (PageCooling.Visibility == Visibility.Visible) { FanEditor.LiveTemp = temp; FanEditor.LiveFan = _fanLast >= 0 ? _fanLast : null; FanEditor.Refresh(); UpdateFanChannels(snap); }

        try { Watchdog(temp); if (_tick % 3 == 0) GameWatch(); }
        catch (Exception ex) { StatusText.Text = "Error: " + ex.Message; }

        if (!_tripped && AutoFan.IsChecked == true && temp is float t) RunFan(t, S.GpuHotspot);

        // Crash guard: after a minute of stable running, the startup apply is considered safe.
        if (++_stableTicks == 60 && _cfg.PendingApply) { _cfg.PendingApply = false; _cfg.Save(); }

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

    // ---- sensor driver and fan channels ----
    void UpdateDriverStatus()
    {
        bool installed = SensorService.PawnIoInstalled; var ct = _cur?.CpuTemp;
        DriverStatus.Text = (installed ? "PawnIO driver: installed." : "PawnIO driver: not installed.") + "\n"
            + (ct is float f ? $"CPU temperature: {f:0} °C (working)" : "CPU temperature: not available.");
        if (_tick == 3 && ct is null)
            StatusText.Text = installed ? "CPU temperature is not reported by this CPU or motherboard."
                : "CPU temperature needs the PawnIO driver. Open Settings, Sensor driver, install it, then restart NovaTune.";
    }

    void GetPawnIo(object s, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://pawnio.eu/") { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "Could not open the browser: " + ex.Message; }
    }

    void UpdateFanChannels(Snap snap)
    {
        var sp = snap.Fans; var rpm = snap.S.FanRpms;
        var text = $"{_nv.Nvml.FanCount} control channel(s): " + (sp.Length == 0 ? "not available" : string.Join("   ", sp.Select((v, i) => $"#{i + 1} {(v >= 0 ? v + "%" : "--")}")));
        if (rpm.Count > 0) text += "\nSensors: " + string.Join("   ", rpm.Select(r => $"{r.Name} {r.Rpm:0} RPM"));
        FanChannelText.Text = text;
    }

    // ---- analytics ----
    void ResetStats(object s, RoutedEventArgs e)
    {
        _stats.Reset(); InsightText.Text = ""; StatsGrid.ItemsSource = null;
        StatusText.Text = "Session statistics reset.";
    }

    void ExportStats(object s, RoutedEventArgs e)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"novatune-report-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        var lines = new List<string> { "Metric,Now,Min,Average,Max" };
        lines.AddRange(_stats.Rows().Select(x => $"\"{x.Metric}\",{x.Now},{x.Min},{x.Average},{x.Max}"));
        try { File.WriteAllLines(path, lines); StatusText.Text = "Report saved to " + path; }
        catch (Exception ex) { StatusText.Text = "Could not save the report: " + ex.Message; }
    }

    // ---- quick profiles ----
    void QuickProfile(object s, RoutedEventArgs e)
    {
        var key = (string)((Button)s).Tag;
        var (pct, preset) = key switch
        {
            "eco" => (70.0, "Silent"),
            "perf" => (PowerPctSlider.Maximum, "Performance"),
            _ => (100.0, "Balanced"),
        };
        MemSlider.Value = 0; PowerPctSlider.Value = pct; SetCoreUi(0);
        _curve = FanCurve.Presets[preset].ToList(); FanEditor.SetPoints(_curve);
        AutoFan.IsChecked = true;
        StatusText.Text = ApplyAll().Trim() + $" Fan curve: {preset}.";
    }

    // ---- tray and settings ----
    void HideToTray()
    {
        Hide(); _tray.Visible = true;
        if (!_tipShown) { _tipShown = true; _tray.Tip("NovaTune is still running", "Your profiles, fan curve and watchdog stay active. Double-click the tray icon to open it."); }
    }

    void ShowFromTray() { Show(); WindowState = WindowState.Normal; Activate(); _tray.Visible = false; }
    void HideClick(object s, RoutedEventArgs e) => HideToTray();

    void SettingToggle(object s, RoutedEventArgs e)
    {
        if (_loadingCfg) return;
        _cfg.MinimizeToTray = OptTray.IsChecked == true; _cfg.CloseToTray = OptCloseTray.IsChecked == true;
        _cfg.StartMinimized = OptStartMin.IsChecked == true; _cfg.ApplyOnStart = OptApplyStart.IsChecked == true;
        _cfg.Save();
        if (ReferenceEquals(s, OptAutostart))
        {
            bool on = OptAutostart.IsChecked == true;
            var err = Autostart.Set(on);
            StatusText.Text = err is null ? (on ? "NovaTune will start with Windows." : "NovaTune will no longer start with Windows.")
                                          : "Could not change the startup setting: " + err;
        }
    }

    void StartupActions()
    {
        if (Content is UIElement root) root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(420)));
        if (_cfg.ApplyOnStart)
        {
            if (_cfg.PendingApply)
            {
                // The last automatic apply never finished: stop doing it until the user turns it back on.
                _cfg.PendingApply = false; _cfg.ApplyOnStart = false; _cfg.Save();
                _loadingCfg = true; OptApplyStart.IsChecked = false; _loadingCfg = false;
                StatusText.Text = "Startup apply was skipped and turned off because the last automatic apply did not finish. Check your settings, then turn it back on.";
            }
            else if (StartupProfileData() is Profile p)
            {
                _cfg.PendingApply = true; _cfg.Save();
                ApplyProfile(p, true);
                StatusText.Text = "Profile applied at startup. " + StatusText.Text;
                if (_cfg.ExitAfterStartupApply && !p.AutoFan && p.FixedFan <= 0) { _cfg.PendingApply = false; _cfg.Save(); _exiting = true; Close(); return; }
                if (_cfg.ExitAfterStartupApply) StatusText.Text += " This profile uses a fan setting, so NovaTune stays open.";
            }
        }
        bool minimized = Environment.GetCommandLineArgs().Contains("--minimized") || _cfg.StartMinimized;
        if (minimized && _cfg.MinimizeToTray) HideToTray();
    }
}
