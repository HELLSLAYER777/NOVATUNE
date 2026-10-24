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
    // NVML first (same path as Green Curve); NVAPI P-states only as a fallback.
    public string Apply(int coreMhz, int memMhz, float powerPercent)
    {
        if (!Nvml.Available) return ApplyViaWrapper(coreMhz, memMhz, powerPercent);
        var log = new StringBuilder();
        var e1 = Nvml.SetCoreOffset(coreMhz); log.AppendLine(e1 is null ? $"Core offset {coreMhz:+#;-#;0} MHz applied." : "Core offset failed: " + e1);
        var e2 = Nvml.SetMemOffsetDisplay(memMhz); log.AppendLine(e2 is null ? $"Memory offset {memMhz:+#;-#;0} MHz applied." : "Memory offset failed: " + e2);
        var e3 = Nvml.SetPowerPercent(powerPercent); log.AppendLine(e3 is null ? $"Power target {powerPercent:0}% applied." : "Power target failed: " + e3);
        if ((e1 is not null || e2 is not null || e3 is not null) && _gpu is not null)
            log.AppendLine("Trying the NVAPI fallback...").Append(ApplyViaWrapper(coreMhz, memMhz, powerPercent));
        return log.ToString();
    }

    string ApplyViaWrapper(int coreMhz, int memMhz, float powerPercent)
    {
        if (_gpu is null) return "NVAPI unavailable: " + Error;
        var log = new StringBuilder();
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
            log.AppendLine($"Clocks applied: core {coreKhz / 1000:+#;-#;0} MHz, memory {memKhz / 1000:+#;-#;0} MHz");
        }
        catch (Exception ex) { log.AppendLine("Clock offsets failed: " + ex.Message); }

        try
        {
            var info = _gpu.PerformanceControl.PowerLimitInformation.FirstOrDefault();
            uint pcm = (uint)Math.Round(powerPercent * 1000);
            if (info is not null) pcm = Math.Clamp(pcm, info.MinimumPowerInPCM, info.MaximumPowerInPCM);
            var entry = new PrivatePowerPoliciesStatusV1.PowerPolicyStatusEntry(pcm);
            GPUApi.ClientPowerPoliciesSetStatus(_gpu.Handle, new PrivatePowerPoliciesStatusV1(new[] { entry }));
            log.AppendLine($"Power target applied: {pcm / 1000f:0}%");
        }
        catch (Exception ex) { log.AppendLine("Power target failed: " + ex.Message); }
        return log.ToString();
    }

    // ---- V/F curve: raw NVAPI calls laid out like the Green Curve project (MIT) ----
    public List<VfPoint> ReadCurve() => _vf.Read();

    public string ApplyCurve(List<VfPoint> pts)
    {
        try
        {
            int lo = -500_000, hi = 500_000; // kHz, until the driver tells us its own range
            if (Nvml.CoreOffsetRange() is (int a, int b)) { lo = a * 1000; hi = b * 1000; }
            return _vf.Apply(pts, lo, hi);
        }
        catch (Exception ex) { return "Curve apply failed: " + ex.Message; }
    }

    public string ApplyUndervolt(int mv, int mhz)
    {
        try { var pts = ReadCurve(); VfMath.Flatten(pts, mv, mhz); return ApplyCurve(pts); }
        catch (Exception ex) { return "Undervolt failed: " + ex.Message; }
    }

    // Hard clock pin through NVML (minimum = maximum), Green Curve's second lock state.
    public string PinClock(double mhz)
    {
        var e = Nvml.PinClock((uint)Math.Round(mhz));
        return e is null ? $"GPU clock pinned at {mhz:0} MHz." : "Pin failed: " + e;
    }
    public string ReleasePin() { var e = Nvml.ReleasePin(); return e is null ? "Clock pin released." : "Release failed: " + e; }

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
            + $"\nFans: {Nvml.FanCount} (allowed {Nvml.FanRange.Min} to {Nvml.FanRange.Max} %)";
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
