using System.Text;
using NvAPIWrapper;
using NvAPIWrapper.GPU;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.GPU;
using NvAPIWrapper.Native.GPU.Structures;
namespace NovaTune;

// Core/memory clock offsets and power target through NVAPI (NvAPIWrapper.Net).
// Offsets are written as P-State 2.0 clock deltas on P0 and clamped to the
// ranges the driver reports. Not every card/driver accepts them: Apply()
// returns the driver's error text when it refuses.
public record DriverLimits(int CoreMin, int CoreMax, int MemMin, int MemMax, double? PowerMin, double? PowerMax);

public sealed class NvapiTuner : IDisposable
{
    readonly PhysicalGPU? _gpu;
    readonly VfRaw _vf = new();
    public NvmlApi Nvml { get; } = new();
    public string? Error { get; }
    public bool ReadOnly { get; set; }
    public bool Available => _gpu is not null || Nvml.Available || _vf.Ready;
    public string GpuName => _gpu?.FullName ?? "NVIDIA GPU";

    public NvapiTuner()
    {
        try
        {
            NVIDIA.Initialize();
            _gpu = PhysicalGPU.GetPhysicalGPUs().FirstOrDefault();
            if (_gpu is null && !Nvml.Available) Error = "No NVIDIA GPU found";
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    // Offsets in MHz (as shown by the driver for the clock domain), power in %.
    // Applies core, memory and power. Order of attempts for each item: the driver (NVML), then NVAPI directly
    // (the voltage/frequency curve for the core clock), then the NVAPI performance-state and power-policy calls.
    public string ApplyTuning(int coreMhz, int memMhz, float powerPct, List<VfPoint>? curve)
    {
        if (ReadOnly) return "Read-only mode: nothing was changed.";
        var log = new StringBuilder();
        bool memOk = false, powerOk = false, coreOk = false;
        if (Nvml.Available)
        {
            var e = Nvml.SetMemOffsetDisplay(memMhz); memOk = e is null;
            log.AppendLine(memOk ? $"Memory offset {memMhz:+#;-#;0} MHz applied" + Reads(Nvml.MemOffsetNowDisplay()) : "Memory offset: the driver refused (" + e + ").");
            e = Nvml.SetPowerPercent(powerPct); powerOk = e is null;
            log.AppendLine(powerOk ? $"Power target {powerPct:0}% applied." : "Power target: the driver refused (" + e + ").");
        }
        if (curve is { Count: > 0 })
        {
            Nvml.SetCoreOffset(0); // the curve carries the core shift, so the driver offset must not add to it
            var r = ApplyCurve(curve);
            log.AppendLine("Core clock (curve): " + r);
            coreOk = r.StartsWith("Wrote");
        }
        else if (Nvml.Available && Nvml.SetCoreOffset(coreMhz) is null)
        {
            coreOk = true;
            log.AppendLine($"Core offset {coreMhz:+#;-#;0} MHz applied" + Reads(Nvml.CoreOffsetNow()));
        }
        else
        {
            try
            {
                var pts = ReadCurve(); VfMath.Offset(pts, coreMhz);
                var r = ApplyCurve(pts);
                log.AppendLine("Core clock (NVAPI curve): " + r);
                coreOk = r.StartsWith("Wrote");
            }
            catch (Exception ex) { log.AppendLine("NVAPI curve not available: " + ex.Message); }
        }
        if (!memOk || !powerOk || !coreOk)
        {
            log.AppendLine("NVAPI fallback:");
            if (!memOk || !coreOk) log.Append(WrapperClocks(coreOk ? 0 : coreMhz, memOk ? 0 : memMhz));
            if (!powerOk) log.Append(WrapperPower(powerPct));
        }
        return log.ToString();
    }

    static string Reads(int? v) => v is int x ? $" (the GPU reports {x:+#;-#;0} MHz)." : ".";

    int? PstateDeltaKhz(PublicClockDomain d)
    {
        try
        {
            var p0 = _gpu!.PerformanceStatesInfo.PerformanceStates.First(s => s.StateId == PerformanceStateId.P0_3DPerformance);
            return p0.Clocks.First(x => x.ClockDomain == d).ClockDeltaInkHz;
        }
        catch { return null; }
    }

    string WrapperClocks(int coreMhz, int memMhz)
    {
        if (_gpu is null) return "  NVAPI performance states unavailable.\n";
        try
        {
            var (cLo, cHi) = DeltaRange(PublicClockDomain.Graphics);
            var (mLo, mHi) = DeltaRange(PublicClockDomain.Memory);
            int coreKhz = Math.Clamp(coreMhz * 1000, cLo, cHi);
            int memKhz = Math.Clamp(memMhz * 1000, mLo, mHi);
            var clocks = new[]
            {
                new PerformanceStates20ClockEntryV1(PublicClockDomain.Graphics, new PerformanceStates20ParameterDelta(coreKhz)),
                new PerformanceStates20ClockEntryV1(PublicClockDomain.Memory, new PerformanceStates20ParameterDelta(memKhz)),
            };
            var p0 = new PerformanceStates20InfoV1.PerformanceState20(
                PerformanceStateId.P0_3DPerformance, clocks, new PerformanceStates20BaseVoltageEntryV1[0]);
            GPUApi.SetPerformanceStates20(_gpu.Handle, new PerformanceStates20InfoV1(new[] { p0 }, 2, 0));
            return $"  Clocks (performance states): requested core {coreKhz / 1000:+#;-#;0} MHz, memory {memKhz / 1000:+#;-#;0} MHz"
                + (PstateDeltaKhz(PublicClockDomain.Memory) is int rm ? $"; the GPU now reports memory {rm / 1000:+#;-#;0} MHz" : "") + ".\n";
        }
        catch (Exception ex) { return "  Clock offsets failed: " + ex.Message + "\n"; }
    }

    string WrapperPower(float powerPercent)
    {
        if (_gpu is null) return "  NVAPI power policies unavailable.\n";
        try
        {
            var info = _gpu.PerformanceControl.PowerLimitInformation.FirstOrDefault();
            uint pcm = (uint)Math.Round(powerPercent * 1000);
            if (info is not null) pcm = Math.Clamp(pcm, info.MinimumPowerInPCM, info.MaximumPowerInPCM);
            var entry = new PrivatePowerPoliciesStatusV1.PowerPolicyStatusEntry(pcm);
            GPUApi.ClientPowerPoliciesSetStatus(_gpu.Handle, new PrivatePowerPoliciesStatusV1(new[] { entry }));
            return $"  Power target (power policies): {pcm / 1000f:0}%.\n";
        }
        catch (Exception ex) { return "  Power target failed: " + ex.Message + "\n"; }
    }

    // ---- V/F curve ----
    public List<VfPoint> ReadCurve() => _vf.Read();

    public string ApplyCurve(List<VfPoint> pts)
    {
        if (ReadOnly) return "Read-only mode: nothing was changed.";
        try
        {
            int lo = -500_000, hi = 500_000; // kHz, until the driver tells us its own range
            if (Nvml.CoreOffsetRange() is (int a, int b)) { lo = a * 1000; hi = b * 1000; }
            // Re-read the stock curve right before writing so every target stays exact, even if another offset just changed.
            var fresh = _vf.Read().ToDictionary(p => p.Index);
            var list = new List<VfPoint>();
            foreach (var p in pts)
                if (fresh.TryGetValue(p.Index, out var f))
                    list.Add(new VfPoint { Index = p.Index, Mv = f.Mv, BaseMhz = f.BaseMhz, TargetMhz = p.TargetMhz, Editable = f.Editable, CurrentDeltaKHz = f.CurrentDeltaKHz, ForceDeltaKhz = p.ForceDeltaKhz });
            return _vf.Apply(list, lo, hi);
        }
        catch (Exception ex) { return "Curve apply failed: " + ex.Message; }
    }

    public string ApplyUndervolt(int mv, int mhz)
    {
        try { var pts = ReadCurve(); VfMath.Flatten(pts, mv, mhz); return ApplyCurve(pts); }
        catch (Exception ex) { return "Undervolt failed: " + ex.Message; }
    }

    // Hard clock pin through NVML (minimum = maximum).
    public string PinClock(double mhz)
    {
        if (ReadOnly) return "Read-only mode: nothing was changed.";
        var e = Nvml.PinClock((uint)Math.Round(mhz));
        return e is null ? $"GPU clock pinned at {mhz:0} MHz." : "Pin failed: " + e;
    }
    public string ReleasePin() {
        if (ReadOnly) return "Read-only mode: nothing was changed.";
        var e = Nvml.ReleasePin(); return e is null ? "Clock pin released." : "Release failed: " + e; }

    // Locks the GPU to one voltage point. Pass null to release.
    public string LockVoltage(double? mv)
    {
        if (ReadOnly) return "Read-only mode: nothing was changed.";
        if (_gpu is null) return "NVAPI unavailable: " + Error;
        try
        {
            var l = mv is double v
                ? new PrivateClockBoostLockV2.ClockBoostLock(PublicClockDomain.Graphics, ClockLockMode.Manual, (uint)Math.Round(v * 1000))
                : new PrivateClockBoostLockV2.ClockBoostLock(PublicClockDomain.Graphics, ClockLockMode.None, 0);
            GPUApi.SetClockBoostLock(_gpu.Handle, new PrivateClockBoostLockV2(new[] { l }));
            return mv is double m ? $"Voltage point locked at {m:0} mV." : "Voltage lock released.";
        }
        catch (Exception ex) { return "Voltage lock failed: " + ex.Message; }
    }

    // Read-only check of what this GPU and driver allow. Nothing is changed.
    public string SelfTest()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"GPU: {GpuName}   Driver: {Nvml.DriverVersion() ?? "n/a"}   VBIOS: {Nvml.Vbios() ?? "n/a"}");
        sb.AppendLine($"NVAPI loaded: {(_vf.Ready ? "yes" : "no (" + _vf.Error + ")")}");
        try
        {
            var pts = _vf.Read();
            sb.AppendLine($"V/F curve readable: yes, {pts.Count} points, {pts.Count(p => p.Editable)} editable, {pts.Min(p => p.Mv):0} to {pts.Max(p => p.Mv):0} mV");
        }
        catch (Exception ex) { sb.AppendLine("V/F curve readable: no (" + ex.Message + ")"); }
        sb.AppendLine($"NVML loaded: {(Nvml.Available ? "yes" : "no (" + Nvml.Error + ")")}");
        if (Nvml.Available)
        {
            sb.AppendLine($"Clock offsets: current driver interface {(Nvml.HasModernOffsets ? "yes" : "no")}, older interface {(Nvml.HasLegacyOffsets ? "yes" : "no")}");
            var l = ReadLimits();
            if (l is not null) sb.AppendLine($"Core offset {l.CoreMin:+0;-0;0} to {l.CoreMax:+0;-0;0} MHz, memory offset {l.MemMin:+0;-0;0} to {l.MemMax:+0;-0;0} MHz");
            var pw = Nvml.PowerLimitsMw();
            sb.AppendLine(pw is { } p ? $"Power limit: {p.Min / 1000.0:0.#} to {p.Max / 1000.0:0.#} W (default {p.Def / 1000.0:0.#} W)" : "Power limit: not readable");
            sb.AppendLine($"Temperature target: {(Nvml.Threshold(5) is uint tt ? tt + " °C" : "not supported")}");
            sb.AppendLine($"Fan channels: {Nvml.FanCount} (allowed {Nvml.FanRange.Min} to {Nvml.FanRange.Max} %)");
            sb.AppendLine($"Limit reasons readable: {(Nvml.ThrottleReasons() is not null ? "yes" : "no")}");
        }
        sb.AppendLine($"PawnIO driver (CPU temperature): {(SensorService.PawnIoInstalled ? "installed" : "not installed")}");
        return sb.ToString();
    }

    public double? CurrentMv()
    {
        try { return GPUApi.GetCurrentVoltage(_gpu!.Handle).ValueInMicroVolt / 1000.0; } catch { return null; }
    }

    // The exact ranges the driver allows for the core/memory offsets (MHz) and the power target (%).
    DriverLimits? ReadLimitsWrapper()
    {
        if (_gpu is null) return null;
        try
        {
            var (cLo, cHi) = DeltaRange(PublicClockDomain.Graphics);
            var (mLo, mHi) = DeltaRange(PublicClockDomain.Memory);
            var pw = _gpu.PerformanceControl.PowerLimitInformation.FirstOrDefault();
            return new DriverLimits(
                (int)Math.Ceiling(cLo / 1000.0), (int)Math.Floor(cHi / 1000.0),
                (int)Math.Ceiling(mLo / 1000.0), (int)Math.Floor(mHi / 1000.0),
                pw is null ? null : Math.Ceiling(pw.MinimumPowerInPercent),
                pw is null ? null : Math.Floor(pw.MaximumPowerInPercent));
        }
        catch { return null; }
    }

    // Reports the current deltas and the limits the driver allows.
    public DriverLimits? ReadLimits()
    {
        var c = Nvml.CoreOffsetRange();
        if (c is null) return ReadLimitsWrapper();
        var m = Nvml.MemOffsetRange(); var p = Nvml.PowerLimitsMw();
        return new DriverLimits(c.Value.Min, c.Value.Max, m?.Min ?? 0, m?.Max ?? 0,
            p is null ? null : Math.Ceiling(p.Value.Min * 100.0 / p.Value.Def),
            p is null ? null : Math.Floor(p.Value.Max * 100.0 / p.Value.Def));
    }

    public string Describe()
    {
        var l = Nvml.Available ? ReadLimits() : null;
        if (l is null) return DescribeWrapper();
        return $"{GpuName}\nCore offset: {l.CoreMin:+0;-0;0} to {l.CoreMax:+0;-0;0} MHz\nMemory offset: {l.MemMin:+0;-0;0} to {l.MemMax:+0;-0;0} MHz"
            + (l.PowerMin is double a && l.PowerMax is double b ? $"\nPower target: {a:0} to {b:0} %" : "")
            + $"\nFan channels: {Nvml.FanCount} (one channel can drive several physical fans; allowed {Nvml.FanRange.Min} to {Nvml.FanRange.Max} %)";
    }

    string DescribeWrapper()
    {
        if (_gpu is null) return "NVAPI unavailable: " + Error;
        try
        {
            var sb = new StringBuilder(GpuName + "\n");
            var p0 = _gpu.PerformanceStatesInfo.PerformanceStates
                .FirstOrDefault(s => s.StateId == PerformanceStateId.P0_3DPerformance);
            foreach (var c in p0?.Clocks ?? Array.Empty<GPUPerformanceStateClock>())
                sb.AppendLine($"{c.ClockDomain}: delta {c.ClockDeltaInkHz / 1000} MHz " +
                              $"(allowed {c.ClockDeltaRangeInkHz.Minimum / 1000} to {c.ClockDeltaRangeInkHz.Maximum / 1000}), " +
                              $"editable: {!c.IsReadOnly}");
            foreach (var i in _gpu.PerformanceControl.PowerLimitInformation)
                sb.AppendLine($"Power target: {i.MinimumPowerInPercent:0}% to {i.MaximumPowerInPercent:0}% (default {i.DefaultPowerInPercent:0}%)");
            return sb.ToString();
        }
        catch (Exception ex) { return "Could not read limits: " + ex.Message; }
    }

    (int lo, int hi) DeltaRange(PublicClockDomain domain)
    {
        var p0 = _gpu!.PerformanceStatesInfo.PerformanceStates
            .First(s => s.StateId == PerformanceStateId.P0_3DPerformance);
        var c = p0.Clocks.First(x => x.ClockDomain == domain);
        return ((int)c.ClockDeltaRangeInkHz.Minimum, (int)c.ClockDeltaRangeInkHz.Maximum);
    }

    public void Dispose() { Nvml.Dispose(); try { NVIDIA.Unload(); } catch { } }
}
