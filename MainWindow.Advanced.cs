using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
namespace NovaTune;

// Advanced page, Telemetry feed, hotkeys, profile slots, overlay layout, sleep handling and tools.
public partial class MainWindow
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    sealed record AppliedState(int Core, int Mem, float Power, Dictionary<int, (double T, int? F)>? Curve);
    sealed record OsdDef(string Id, string Label, Func<MainWindow, string?> Text);
    sealed record OsdLayout(List<string> Order, List<string> On, bool Single);

    uint? _limitMw, _tempTargetDefault;
    int[] _fans = Array.Empty<int>();
    ulong? _throttle;
    float? _oTemp, _oLoad, _oPower, _oClock;
    bool _boostLocked, _applied, _fanSync;
    string _activeProfile = "";
    AppliedState? _appliedState;
    readonly List<double> _fpsHist = new();
    string? _fpsApp;
    IntPtr _hwnd;
    Microsoft.Win32.PowerModeChangedEventHandler? _powerHandler;

    bool RO()
    {
        if (!_nv.ReadOnly) return false;
        StatusText.Text = "Read-only mode: nothing was changed.";
        return true;
    }

    void InitAdvanced()
    {
        _loadingCfg = true;
        OptSleep.IsChecked = _cfg.ReapplyAfterSleep; OptExitAfter.IsChecked = _cfg.ExitAfterStartupApply;
        OptTop.IsChecked = _cfg.AlwaysOnTop; OptCompact.IsChecked = _cfg.CompactDashboard;
        DropTailBox.IsChecked = _cfg.DropTail; FanUseGpu.IsChecked = _cfg.FanUseGpu; FanUseHot.IsChecked = _cfg.FanUseHot;
        OsdSingle.IsChecked = _cfg.OsdSingleLine;
        UiScaleSlider.Value = _cfg.UiScale * 100; ScaleBox.Text = _cfg.PowerScale.ToString("0.###");
        _loadingCfg = false;
        Topmost = _cfg.AlwaysOnTop; ApplyUiScale(); UpdateStartupButton();
        EnsureOsdOrder(); BuildOsdItems(); BuildSlots(); BuildHotkeyRows();
        _tempTargetDefault = _nv.Nvml.Threshold(5);
        _powerHandler = (s, e) => { if (e.Mode == Microsoft.Win32.PowerModes.Resume) Dispatcher.InvokeAsync(AfterSleep); };
        Microsoft.Win32.SystemEvents.PowerModeChanged += _powerHandler;
    }

    void ShutdownAdvanced()
    {
        if (_hwnd != IntPtr.Zero) for (int i = 0; i < HotkeyActions.Length; i++) UnregisterHotKey(_hwnd, HkBase + i);
        if (_powerHandler is not null) Microsoft.Win32.SystemEvents.PowerModeChanged -= _powerHandler;
    }

    // ---- remembering what was applied, and putting it back after sleep ----
    void RememberApplied()
    {
        var curve = _pts.Count > 0 ? _pts.ToDictionary(p => p.Index, p => (T: p.TargetMhz, F: p.ForceDeltaKhz)) : null;
        _appliedState = new AppliedState((int)CoreSlider.Value, (int)MemSlider.Value, (float)PowerPctSlider.Value, curve);
    }

    async void AfterSleep()
    {
        await Task.Delay(6000);
        if (!_cfg.ReapplyAfterSleep || _appliedState is not { } st) return;
        try
        {
            List<VfPoint>? pts = null;
            if (st.Curve is not null && _pts.Count > 0)
                pts = _pts.Select(p => st.Curve.TryGetValue(p.Index, out var v)
                    ? new VfPoint { Index = p.Index, Mv = p.Mv, BaseMhz = p.BaseMhz, TargetMhz = v.T, Editable = p.Editable, CurrentDeltaKHz = p.CurrentDeltaKHz, ForceDeltaKhz = v.F }
                    : p).ToList();
            var text = _nv.ApplyTuning(st.Core, st.Mem, st.Power, pts).Trim();
            StatusText.Text = "Settings re-applied after sleep. " + text.Replace("\r", "").Replace('\n', ' ');
        }
        catch (Exception ex) { StatusText.Text = "Re-apply after sleep failed: " + ex.Message; }
    }

    // ---- advanced readings and controls ----
    void UpdateAdvancedReadings()
    {
        var n = _nv.Nvml;
        var lim = n.PowerLimitsMw();
        WattAllowed.Text = lim is { } l ? $"Allowed by the driver: {l.Min / 1000.0:0.#} to {l.Max / 1000.0:0.#} W (default {l.Def / 1000.0:0.#} W)." : "The driver does not report a power range.";
        var cur = n.PowerLimitNowMw(); var enf = n.PowerEnforcedMw();
        WattApplied.Text = cur is uint c ? $"Current limit: {c / 1000.0:0.#} W" + (enf is uint en ? $" · enforced: {en / 1000.0:0.#} W" : "") : "";
        if (!WattBox.IsKeyboardFocused && WattBox.Text == "" && cur is uint c2) WattBox.Text = $"{c2 / 1000.0:0.#}";
        var lo = n.Threshold(4); var hi = n.Threshold(6); var tc = n.Threshold(5);
        TempTargetInfo.Text = tc is uint t ? $"Current target: {t} °C" + (lo is uint a && hi is uint b ? $" (allowed {a} to {b} °C)." : ".")
            : "Not supported on this GPU or driver, so the controls below will be refused.";
        if (!TempTargetBox.IsKeyboardFocused && TempTargetBox.Text == "" && tc is uint t2) TempTargetBox.Text = t2.ToString();
        var mx = n.MaxClockMhz(0);
        ClkInfo.Text = mx is uint m ? $"Highest supported core clock: {m} MHz." : "The driver does not report the highest clock.";
        if (ClkMaxBox.Text == "" && mx is uint m2) ClkMaxBox.Text = m2.ToString();
        if (ClkMinBox.Text == "") ClkMinBox.Text = "210";
    }

    void WattKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { ApplyWatts(s, e); e.Handled = true; } }

    void ApplyWatts(object s, RoutedEventArgs e)
    {
        if (RO()) return;
        if (!double.TryParse(WattBox.Text, out var w)) { StatusText.Text = "Type the power cap in watts."; return; }
        var err = _nv.Nvml.SetPowerWatts(w);
        if (err is null && _nv.Nvml.PowerLimitsMw() is { } l)
        {
            _syncing = true; PowerPctSlider.Value = Math.Round(w * 1000.0 / l.Def * 100); _syncing = false;
        }
        StatusText.Text = err is null ? $"Power cap set to {w:0.#} W." : "Power cap refused: " + err;
        UpdateAdvancedReadings();
    }

    void ResetWatts(object s, RoutedEventArgs e)
    {
        if (RO()) return;
        if (_nv.Nvml.PowerDefaultMw() is not uint d) { StatusText.Text = "The default power limit is not available."; return; }
        var err = _nv.Nvml.SetPowerWatts(d / 1000.0);
        WattBox.Text = $"{d / 1000.0:0.#}";
        _syncing = true; PowerPctSlider.Value = 100; _syncing = false;
        StatusText.Text = err is null ? "Power cap back to the default." : "Could not restore the default: " + err;
        UpdateAdvancedReadings();
    }

    void TempKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { ApplyTempTarget(s, e); e.Handled = true; } }

    void ApplyTempTarget(object s, RoutedEventArgs e)
    {
        if (RO()) return;
        if (!int.TryParse(TempTargetBox.Text, out var t)) { StatusText.Text = "Type the target temperature in °C."; return; }
        var err = _nv.Nvml.SetThreshold(5, t);
        StatusText.Text = err is null ? $"Temperature target set to {t} °C." : "Temperature target refused: " + err;
        UpdateAdvancedReadings();
    }

    void ResetTempTarget(object s, RoutedEventArgs e)
    {
        if (RO()) return;
        if (_tempTargetDefault is not uint d) { StatusText.Text = "The original target is not known on this GPU."; return; }
        var err = _nv.Nvml.SetThreshold(5, (int)d);
        TempTargetBox.Text = d.ToString();
        StatusText.Text = err is null ? "Temperature target back to the original." : "Could not restore it: " + err;
        UpdateAdvancedReadings();
    }

    void ApplyClockRange(object s, RoutedEventArgs e)
    {
        if (RO()) return;
        if (!uint.TryParse(ClkMinBox.Text, out var lo) || !uint.TryParse(ClkMaxBox.Text, out var hi) || lo > hi) { StatusText.Text = "Type a minimum and a maximum clock in MHz (minimum not above maximum)."; return; }
        var err = _nv.Nvml.SetClockRange(lo, hi);
        StatusText.Text = err is null ? $"Core clock limited to {lo} to {hi} MHz." : "Clock range refused: " + err;
    }

    void ReleaseClockRange(object s, RoutedEventArgs e)
    {
        if (RO()) return;
        var err = _nv.Nvml.ReleasePin();
        _boostLocked = false; BoostBtn.Content = "Boost lock: off"; Editor.CeilingMhz = null; Editor.Refresh();
        StatusText.Text = err is null ? "Clock range released." : "Release refused: " + err;
    }

    void ToggleBoost(object s, RoutedEventArgs e) => ToggleBoostLock();

    void ToggleBoostLock()
    {
        if (RO()) return;
        if (_boostLocked)
        {
            var err = _nv.Nvml.ReleasePin();
            if (err is null) { _boostLocked = false; StatusText.Text = "Boost lock off."; } else StatusText.Text = "Release refused: " + err;
        }
        else
        {
            if (_nv.Nvml.MaxClockMhz(0) is not uint mx) { StatusText.Text = "The driver does not report the highest clock."; return; }
            var err = _nv.Nvml.SetClockRange(mx, mx);
            if (err is null) { _boostLocked = true; StatusText.Text = $"Boost lock on: holding {mx} MHz."; } else StatusText.Text = "Boost lock refused: " + err;
        }
        BoostBtn.Content = _boostLocked ? "Boost lock: ON" : "Boost lock: off";
    }

    void ScaleKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { ScaleCommit(s, e); e.Handled = true; } }

    void ScaleCommit(object s, RoutedEventArgs e)
    {
        if (double.TryParse(ScaleBox.Text, out var v)) _cfg.PowerScale = Math.Clamp(v, 0.1, 10);
        ScaleBox.Text = _cfg.PowerScale.ToString("0.###"); _cfg.Save();
    }

    // ---- toggles, interface ----
    void AdvToggle(object s, RoutedEventArgs e)
    {
        if (_loadingCfg) return;
        _cfg.ReapplyAfterSleep = OptSleep.IsChecked == true; _cfg.ExitAfterStartupApply = OptExitAfter.IsChecked == true;
        _cfg.AlwaysOnTop = OptTop.IsChecked == true; _cfg.CompactDashboard = OptCompact.IsChecked == true;
        Topmost = _cfg.AlwaysOnTop; _cfg.Save(); BuildDashboard();
    }

    void ApplyUiScale() { if (Content is FrameworkElement fe) fe.LayoutTransform = new ScaleTransform(_cfg.UiScale, _cfg.UiScale); }

    void UiScaleChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _loadingCfg) return;
        _cfg.UiScale = e.NewValue / 100.0; _cfg.Save(); ApplyUiScale();
    }

    void ResetPrefs(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show("Reset NovaTune's own settings (dashboard, shortcuts, startup options)?\nSaved profiles and the GPU's current tuning are kept.", "NovaTune", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _cfg.ResetPreferences(); _cfg.Save();
        _loadingCfg = true;
        OptTray.IsChecked = true; OptCloseTray.IsChecked = false; OptStartMin.IsChecked = false; OptApplyStart.IsChecked = false;
        OptSleep.IsChecked = true; OptExitAfter.IsChecked = false; OptTop.IsChecked = false; OptCompact.IsChecked = false;
        DropTailBox.IsChecked = true; FanUseGpu.IsChecked = true; FanUseHot.IsChecked = false; OsdSingle.IsChecked = false;
        UiScaleSlider.Value = 100; ScaleBox.Text = "1";
        _loadingCfg = false;
        Topmost = false; ApplyUiScale(); UpdateStartupButton(); EnsureOsdOrder(); BuildOsdItems();
        GaugePicker.Children.Clear(); ChartPicker.Children.Clear();
        foreach (var m in Metrics.All) { GaugePicker.Children.Add(Picker(m, _cfg.Gauges)); ChartPicker.Children.Add(Picker(m, _cfg.Charts)); }
        BuildDashboard(); BuildHotkeyRows(); RegisterHotkeys();
        StatusText.Text = "NovaTune's settings were reset.";
    }

    // ---- startup profile, slots ----
    static readonly (string Key, string Label)[] StartupChoices =
    {
        ("none", "No profile"), ("main", "Main profile"), ("slot1", "Slot 1"), ("slot2", "Slot 2"), ("slot3", "Slot 3"), ("slot4", "Slot 4"), ("slot5", "Slot 5"),
    };

    void UpdateStartupButton() =>
        StartupProfileBtn.Content = "Startup profile: " + (StartupChoices.FirstOrDefault(c => c.Key == _cfg.StartupProfile).Label ?? "Main profile");

    void ChooseStartupProfile(object s, RoutedEventArgs e) =>
        ShowChoices((Button)s, StartupChoices, key => { _cfg.StartupProfile = key; _cfg.Save(); UpdateStartupButton(); });

    // A small dark pop-up list, used instead of a combo box so it matches the rest of the interface.
    void ShowChoices(Button anchor, IEnumerable<(string Key, string Label)> items, Action<string> pick)
    {
        var panel = new StackPanel { Margin = new Thickness(6) };
        var pop = new Popup { PlacementTarget = anchor, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true };
        foreach (var (key, label) in items)
        {
            var k = key;
            var b = new Button { Content = label, Margin = new Thickness(0, 2, 0, 2), Padding = new Thickness(14, 8, 14, 8) };
            b.Click += (_, _) => { pop.IsOpen = false; pick(k); };
            panel.Children.Add(b);
        }
        pop.Child = new Border
        {
            Background = (Brush)FindResource("Card"), BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Child = panel, MinWidth = anchor.ActualWidth,
        };
        pop.IsOpen = true;
    }

    Profile? StartupProfileData()
    {
        var key = _cfg.StartupProfile;
        if (key == "none") return null;
        if (key.StartsWith("slot") && int.TryParse(key[4..], out var n)) return SlotStore.Load().TryGetValue(n, out var sp) ? sp : null;
        return ProfileStore.Load();
    }

    void BuildSlots()
    {
        SlotHost.Children.Clear();
        var saved = SlotStore.Load();
        for (int n = 1; n <= 5; n++)
        {
            int slot = n;
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var save = new Button { Content = "Save", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6), ToolTip = "Store the current settings in this slot." };
            var apply = new Button { Content = "Apply", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6), Style = (Style)FindResource("Primary"), ToolTip = "Send this slot to the GPU." };
            save.Click += (_, _) => SaveSlot(slot); apply.Click += (_, _) => ApplySlot(slot);
            DockPanel.SetDock(apply, Dock.Right); DockPanel.SetDock(save, Dock.Right);
            row.Children.Add(apply); row.Children.Add(save);
            row.Children.Add(new TextBlock { Text = $"Slot {slot}  ·  {(saved.ContainsKey(slot) ? "saved" : "empty")}", VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("Text") });
            SlotHost.Children.Add(row);
        }
    }

    void SaveSlot(int n)
    {
        SlotStore.Save(n, CurrentProfile());
        StatusText.Text = $"Saved the current settings to slot {n}.";
        BuildSlots();
    }

    void ApplySlot(int n)
    {
        if (!SlotStore.Load().TryGetValue(n, out var p)) { StatusText.Text = $"Slot {n} is empty."; return; }
        ApplyProfile(p, true);
        _activeProfile = $"Slot {n}";
        StatusText.Text = $"Slot {n} applied. " + StatusText.Text;
    }

    // ---- hotkeys ----
    static readonly (string Id, string Label)[] HotkeyActions =
    {
        ("slot1", "Apply slot 1"), ("slot2", "Apply slot 2"), ("slot3", "Apply slot 3"), ("slot4", "Apply slot 4"), ("slot5", "Apply slot 5"),
        ("boost", "Toggle boost lock"), ("osd", "Toggle the on-screen display"),
    };
    const int HkBase = 0x4E40;

    void HookWindow(IntPtr hwnd)
    {
        _hwnd = hwnd;
        HwndSource.FromHwnd(hwnd)?.AddHook(HotkeyHook);
        RegisterHotkeys();
    }

    static bool ParseHotkey(string text, out uint mods, out uint vk)
    {
        mods = 0x4000; vk = 0; // MOD_NOREPEAT
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        foreach (var p in parts[..^1]) mods |= p switch { "Ctrl" => 0x2u, "Alt" => 0x1u, "Shift" => 0x4u, "Win" => 0x8u, _ => 0u };
        if (!Enum.TryParse<Key>(parts[^1], out var k)) return false;
        vk = (uint)KeyInterop.VirtualKeyFromKey(k);
        return vk != 0 && (mods & 0x3) != 0;
    }

    void RegisterHotkeys()
    {
        if (_hwnd == IntPtr.Zero) return;
        for (int i = 0; i < HotkeyActions.Length; i++) UnregisterHotKey(_hwnd, HkBase + i);
        var failed = new List<string>();
        for (int i = 0; i < HotkeyActions.Length; i++)
            if (_cfg.Hotkeys.TryGetValue(HotkeyActions[i].Id, out var text) && ParseHotkey(text, out var mods, out var vk)
                && !RegisterHotKey(_hwnd, HkBase + i, mods, vk)) failed.Add(HotkeyActions[i].Label);
        if (failed.Count > 0) StatusText.Text = "These shortcuts are already used by another program: " + string.Join(", ", failed) + ".";
    }

    IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0312) // WM_HOTKEY
        {
            int i = wParam.ToInt32() - HkBase;
            if (i >= 0 && i < HotkeyActions.Length) { handled = true; var id = HotkeyActions[i].Id; Dispatcher.InvokeAsync(() => RunHotkey(id)); }
        }
        return IntPtr.Zero;
    }

    void RunHotkey(string id)
    {
        if (id.StartsWith("slot")) ApplySlot(int.Parse(id[4..]));
        else if (id == "boost") ToggleBoostLock();
        else if (id == "osd") OsdEnable.IsChecked = OsdEnable.IsChecked != true;
    }

    void BuildHotkeyRows()
    {
        HotkeyHost.Children.Clear();
        foreach (var (id, label) in HotkeyActions)
        {
            string hid = id;
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var box = new TextBox { Width = 170, IsReadOnly = true, Padding = new Thickness(8, 5, 8, 5), Text = _cfg.Hotkeys.GetValueOrDefault(id, ""), ToolTip = "Click, then press the combination. Backspace or Delete clears it." };
            DockPanel.SetDock(box, Dock.Right);
            box.PreviewKeyDown += (s, e) => { e.Handled = true; CaptureHotkey(hid, box, e); };
            row.Children.Add(box);
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("Text") });
            HotkeyHost.Children.Add(row);
        }
    }

    void CaptureHotkey(string id, TextBox box, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Back or Key.Delete) { _cfg.Hotkeys.Remove(id); box.Text = ""; _cfg.Save(); RegisterHotkeys(); return; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None) return;
        var m = Keyboard.Modifiers;
        if ((m & (ModifierKeys.Control | ModifierKeys.Alt)) == 0) { StatusText.Text = "Use Ctrl or Alt together with the key, so ordinary typing is not affected."; return; }
        var parts = new List<string>();
        if ((m & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((m & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((m & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((m & ModifierKeys.Windows) != 0) parts.Add("Win");
        parts.Add(key.ToString());
        var text = string.Join("+", parts);
        if (_cfg.Hotkeys.Any(kv => kv.Key != id && kv.Value == text)) { StatusText.Text = "That combination is already used by another action."; return; }
        _cfg.Hotkeys[id] = text; box.Text = text; _cfg.Save(); RegisterHotkeys();
    }

    // ---- fan modes ----
    void ApplyFanMode()
    {
        _fanLast = -1;
        if (_tripped) return;
        if (FixedFanBox.IsChecked == true) SetFanPct((int)FixedFanSlider.Value);
        else if (AutoFan.IsChecked != true) FanDefault();
    }

    void FanToggle(object s, RoutedEventArgs e)
    {
        if (_fanSync) return;
        _fanSync = true; if (AutoFan.IsChecked == true) FixedFanBox.IsChecked = false; _fanSync = false;
        ApplyFanMode();
    }

    void FixedFanToggle(object s, RoutedEventArgs e)
    {
        if (_fanSync) return;
        _fanSync = true; if (FixedFanBox.IsChecked == true) AutoFan.IsChecked = false; _fanSync = false;
        ApplyFanMode();
    }

    void FixedFanChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _tripped) return;
        if (FixedFanBox.IsChecked == true) SetFanPct((int)e.NewValue);
    }

    void FanSourceClick(object s, RoutedEventArgs e)
    {
        if (FanUseGpu.IsChecked != true && FanUseHot.IsChecked != true) FanUseGpu.IsChecked = true;
        _cfg.FanUseGpu = FanUseGpu.IsChecked == true; _cfg.FanUseHot = FanUseHot.IsChecked == true; _cfg.Save();
        _fanLast = -1;
    }

    // Speed goes up immediately; it only comes down once the GPU has cooled by the hysteresis.
    // The curve can follow the GPU temperature, the hotspot, or both (whichever asks for more).
    void RunFan(float t, float? hot)
    {
        float tg = FanCurve.Evaluate(_curve, t);
        float th = hot is float h ? FanCurve.Evaluate(_curve, h) : -1;
        bool useHot = FanUseHot.IsChecked == true && th >= 0;
        bool useGpu = FanUseGpu.IsChecked == true || !useHot;
        float duty = useGpu ? tg : 0, basis = t;
        if (useHot && (!useGpu || th > duty)) { duty = th; basis = hot!.Value; }
        int target = (int)Math.Round(duty);
        if (target <= 0)
        {   // a 0% point hands the fans back to the card
            if (_fanLast != 0) { _nv.Nvml.FanAuto(); _s.FanAuto(); _fanLast = 0; _fanRef = basis; }
            return;
        }
        var (mn, mx) = _nv.Nvml.FanRange;
        target = Math.Clamp(target, mn, mx);
        if (_fanLast <= 0 || target > _fanLast || basis <= _fanRef - HystSlider.Value)
        {
            if (target != _fanLast) SetFanPct(target);
            _fanLast = target; _fanRef = basis;
        }
    }

    // ---- curve tools ----
    void UndoCurve(object s, RoutedEventArgs e) { if (!Editor.Undo()) StatusText.Text = "Nothing to undo."; }
    void RedoCurve(object s, RoutedEventArgs e) { if (!Editor.Redo()) StatusText.Text = "Nothing to redo."; }
    void FitCurve(object s, RoutedEventArgs e) => Editor.Fit();
    void RefreshEditor(object s, RoutedEventArgs e) => Editor.Refresh();
    void DropTailClick(object s, RoutedEventArgs e) { _cfg.DropTail = DropTailBox.IsChecked == true; _cfg.Save(); }

    void OffsetKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { SetOffsetClick(s, e); e.Handled = true; Editor.Focus(); } }

    void SetOffsetClick(object s, RoutedEventArgs e)
    {
        if (double.TryParse(PointOffsetBox.Text, out var v)) Editor.SetSelectedOffset(v);
        else StatusText.Text = "Type the offset in MHz.";
    }

    void LockVolt(object s, RoutedEventArgs e)
    {
        if (Sel is not VfPoint p) return;
        StatusText.Text = _nv.LockVoltage(p.Mv); Editor.LockMv = p.Mv; Editor.Refresh();
    }

    void UnlockVolt(object s, RoutedEventArgs e) { StatusText.Text = _nv.LockVoltage(null); Editor.LockMv = null; Editor.Refresh(); }

    void LimitMax(object s, RoutedEventArgs e)
    {
        if (Sel is not VfPoint p || RO()) return;
        var err = _nv.Nvml.SetClockRange(210, (uint)Math.Round(p.TargetMhz));
        StatusText.Text = err is null ? $"Core clock capped at {p.TargetMhz:0} MHz." : "Clock cap refused: " + err;
        if (err is null) { Editor.CeilingMhz = p.TargetMhz; Editor.Refresh(); }
    }

    void ReleaseMax(object s, RoutedEventArgs e)
    {
        if (RO()) return;
        var err = _nv.Nvml.ReleasePin();
        StatusText.Text = err is null ? "Clock cap removed." : "Release refused: " + err;
        Editor.CeilingMhz = null; Editor.Refresh();
    }

    // ---- on-screen display layout ----
    static readonly OsdDef[] OsdDefs =
    {
        new("fps", "Frame rate", w => w._app is { } a ? $"FPS {a.Fps:0}" : null),
        new("frametime", "Frame time", w => w._app is { } a ? $"{a.FrameMs:0.0} ms" : null),
        new("fps_stats", "Frame rate statistics (average, lowest, highest)", w => w._fpsHist.Count > 3 ? $"avg {w._fpsHist.Average():0} · min {w._fpsHist.Min():0} · max {w._fpsHist.Max():0} FPS" : null),
        new("gpu_temp", "GPU temperature", w => "GPU " + F(w._oTemp, "°C")),
        new("hotspot", "GPU hotspot temperature", w => w._cur?.GpuHotspot is float h ? $"Hotspot {h:0} °C" : null),
        new("gpu_load", "GPU load", w => "GPU load " + F(w._oLoad, "%")),
        new("gpu_power", "GPU power", w => "GPU " + F(w._oPower, "W")),
        new("power_limit", "Power against the limit", w => w._oPower is float p && w._limitMw is uint l ? $"Power {p:0} / {l / 1000.0:0} W" : null),
        new("gpu_clock", "GPU core clock", w => "GPU " + F(w._oClock, "MHz")),
        new("mem_clock", "GPU memory clock", w => w._cur?.MemClock is float m ? $"Mem {m:0} MHz" : null),
        new("vram", "VRAM used", w => "VRAM " + F(w._cur?.Vram, "MB")),
        new("fan", "Fan speed", w => w._fans.Length > 0 && w._fans[0] >= 0 ? $"Fan {w._fans[0]}%" : null),
        new("limiter", "What is limiting the GPU", w => "Limit: " + NvmlApi.Limiter(w._throttle).Label),
        new("cpu_load", "CPU load", w => "CPU load " + F(w._cur?.CpuLoad, "%")),
        new("cpu_temp", "CPU temperature", w => "CPU " + F(w._cur?.CpuTemp, "°C")),
        new("ram", "RAM used", w => "RAM " + F(w._cur?.Ram, "%")),
        new("profile", "Active profile", w => w._activeProfile != "" ? "Profile: " + w._activeProfile : null),
        new("boost", "Boost lock state", w => w._boostLocked ? "Boost lock ON" : null),
    };

    void EnsureOsdOrder()
    {
        _cfg.OsdOrder.RemoveAll(id => OsdDefs.All(d => d.Id != id));
        foreach (var d in OsdDefs) if (!_cfg.OsdOrder.Contains(d.Id)) _cfg.OsdOrder.Add(d.Id);
        _cfg.OsdOn.RemoveAll(id => OsdDefs.All(d => d.Id != id));
    }

    void BuildOsdItems()
    {
        OsdItemHost.Children.Clear();
        for (int i = 0; i < _cfg.OsdOrder.Count; i++)
        {
            int idx = i; var id = _cfg.OsdOrder[i]; var def = OsdDefs.First(d => d.Id == id);
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var down = new Button { Content = "▼", Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(9, 5, 9, 5), ToolTip = "Move down" };
            var up = new Button { Content = "▲", Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(9, 5, 9, 5), ToolTip = "Move up" };
            DockPanel.SetDock(down, Dock.Right); DockPanel.SetDock(up, Dock.Right);
            up.Click += (_, _) => MoveOsd(idx, -1); down.Click += (_, _) => MoveOsd(idx, 1);
            var cb = new CheckBox { Content = def.Label, IsChecked = _cfg.OsdOn.Contains(id), Margin = new Thickness(0) };
            cb.Click += (_, _) => { if (cb.IsChecked == true) { if (!_cfg.OsdOn.Contains(id)) _cfg.OsdOn.Add(id); } else _cfg.OsdOn.Remove(id); _cfg.Save(); };
            row.Children.Add(down); row.Children.Add(up); row.Children.Add(cb);
            OsdItemHost.Children.Add(row);
        }
    }

    void MoveOsd(int i, int d)
    {
        int j = i + d;
        if (j < 0 || j >= _cfg.OsdOrder.Count) return;
        (_cfg.OsdOrder[i], _cfg.OsdOrder[j]) = (_cfg.OsdOrder[j], _cfg.OsdOrder[i]);
        _cfg.Save(); BuildOsdItems();
    }

    void OsdSingleClick(object s, RoutedEventArgs e) { _cfg.OsdSingleLine = OsdSingle.IsChecked == true; _cfg.Save(); }

    void OsdPreset(object s, RoutedEventArgs e)
    {
        var key = (string)((Button)s).Tag;
        _cfg.OsdOn.Clear();
        _cfg.OsdOn.AddRange(key switch
        {
            "min" => new[] { "fps" },
            "full" => OsdDefs.Select(d => d.Id).ToArray(),
            _ => new[] { "fps", "frametime", "gpu_temp", "gpu_load", "gpu_power", "gpu_clock", "vram" },
        });
        _cfg.Save(); BuildOsdItems();
    }

    void OsdCopy(object s, RoutedEventArgs e)
    {
        Clipboard.SetText(JsonSerializer.Serialize(new OsdLayout(_cfg.OsdOrder.ToList(), _cfg.OsdOn.ToList(), _cfg.OsdSingleLine)));
        StatusText.Text = "Overlay layout copied to the clipboard.";
    }

    void OsdPaste(object s, RoutedEventArgs e)
    {
        try
        {
            var l = JsonSerializer.Deserialize<OsdLayout>(Clipboard.GetText()) ?? throw new FormatException();
            _cfg.OsdOrder.Clear(); _cfg.OsdOrder.AddRange(l.Order);
            _cfg.OsdOn.Clear(); _cfg.OsdOn.AddRange(l.On);
            _cfg.OsdSingleLine = l.Single; OsdSingle.IsChecked = l.Single;
            EnsureOsdOrder(); _cfg.Save(); BuildOsdItems();
            StatusText.Text = "Overlay layout loaded.";
        }
        catch { StatusText.Text = "The clipboard does not contain an overlay layout."; }
    }

    void UpdateOsd(float? temp, float? load, float? power, float? clock)
    {
        _oTemp = temp; _oLoad = load; _oPower = power; _oClock = clock;
        try
        {
            if (!_osd.Connected && _tick % 3 == 0) _osd.Open();
            var app = _osd.Connected ? _osd.Apps().OrderByDescending(a => a.Fps).FirstOrDefault() : null;
            if (app?.Name != _fpsApp) { _fpsHist.Clear(); _fpsApp = app?.Name; }
            if (app is not null && app.Fps > 0) { _fpsHist.Add(app.Fps); if (_fpsHist.Count > 3600) _fpsHist.RemoveAt(0); }
            _app = app;
            OsdStatus.Text = !_osd.Connected ? "RTSS not detected. Start RivaTuner Statistics Server."
                : app is null ? "RTSS connected. No game detected." : $"RTSS connected · {app.Name} · {app.Fps:0} FPS";
            if (OsdEnable.IsChecked != true || !_osdAllowed || (OsdGameOnly.IsChecked == true && app is null))
            { _osd.Clear(); OsdPreview.Text = ""; return; }
            var lines = new List<string>();
            foreach (var id in _cfg.OsdOrder)
            {
                if (!_cfg.OsdOn.Contains(id)) continue;
                var t = OsdDefs.FirstOrDefault(d => d.Id == id)?.Text(this);
                if (t is not null) lines.Add(t);
            }
            var text = string.Join(OsdSingle.IsChecked == true ? "  |  " : "\n", lines);
            OsdPreview.Text = text;
            _osd.Write(text);
        }
        catch (Exception ex) { OsdStatus.Text = "OSD error: " + ex.Message; }
    }

    // ---- tools ----
    void CopySummary(object s, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NovaTune summary, {DateTime.Now:g}");
        sb.AppendLine($"GPU: {_nv.GpuName} · driver {_nv.Nvml.DriverVersion() ?? "n/a"} · VBIOS {_nv.Nvml.Vbios() ?? "n/a"}");
        sb.AppendLine($"Core offset {CoreSlider.Value:+0;-0;0} MHz · memory offset {MemSlider.Value:+0;-0;0} MHz · power target {PowerPctSlider.Value:0}%");
        if (_pts.Count > 0)
        {
            var changed = _pts.Where(p => Math.Abs(p.TargetMhz - p.BaseMhz) >= 1).ToList();
            sb.AppendLine(changed.Count == 0 ? "Curve: stock" : $"Curve: {changed.Count} of {_pts.Count} points changed, largest change {changed.Max(p => Math.Abs(p.TargetMhz - p.BaseMhz)):0} MHz");
        }
        sb.AppendLine("Fans: " + (FixedFanBox.IsChecked == true ? $"fixed {FixedFanSlider.Value:0}%" : AutoFan.IsChecked == true ? "custom curve" : "driver automatic"));
        sb.AppendLine("Limiter: " + NvmlApi.Limiter(_throttle).Label);
        Clipboard.SetText(sb.ToString());
        StatusText.Text = "Summary copied to the clipboard.";
    }

    void RunSelfTest(object s, RoutedEventArgs e)
    {
        MessageBox.Show(_nv.SelfTest(), "NovaTune self-test");
        StatusText.Text = "Self-test finished. Nothing was changed.";
    }

    void DebugReport(object s, RoutedEventArgs e)
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var path = Path.Combine(docs, $"novatune-debug-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        var sb = new StringBuilder();
        sb.AppendLine("NovaTune debug report " + DateTime.Now.ToString("O"));
        sb.AppendLine(_nv.SelfTest());
        sb.AppendLine("--- settings"); sb.AppendLine(JsonSerializer.Serialize(_cfg, new JsonSerializerOptions { WriteIndented = true }));
        var crash = Path.Combine(docs, "novatune-crash.log");
        if (File.Exists(crash)) { sb.AppendLine("--- recent errors"); foreach (var l in File.ReadLines(crash).TakeLast(40)) sb.AppendLine(l); }
        try { File.WriteAllText(path, sb.ToString()); StatusText.Text = "Debug report saved to " + path; }
        catch (Exception ex) { StatusText.Text = "Could not save the report: " + ex.Message; }
    }
}
