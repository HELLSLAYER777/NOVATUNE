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
    public string? Error { get; }
    public bool Available => _gpu is not null;
    public string GpuName => _gpu?.FullName ?? "none";

    public NvapiTuner()
    {
        try
        {
            NVIDIA.Initialize();
            _gpu = PhysicalGPU.GetPhysicalGPUs().FirstOrDefault();
            if (_gpu is null) Error = "No NVIDIA GPU found";
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    // Offsets in MHz (as shown by the driver for the clock domain), power in %.
    public string Apply(int coreMhz, int memMhz, float powerPercent)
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

    // ---- V/F curve (private NVAPI; structures are reverse-engineered, so support varies by GPU/driver) ----
    public List<VfPoint> ReadCurve()
    {
        var curve = GPUApi.GetVFPCurve(_gpu!.Handle);
        var table = GPUApi.GetClockBoostTable(_gpu.Handle);
        var entries = curve.GPUCurveEntries; var deltas = table.GPUDeltas;
        var pts = new List<VfPoint>();
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].FrequencyInkHz == 0 || entries[i].VoltageInMicroV == 0) continue;
            double cur = entries[i].FrequencyInkHz / 1000.0, d = deltas[i].FrequencyDeltaInkHz / 1000.0;
            pts.Add(new VfPoint { Index = i, Mv = entries[i].VoltageInMicroV / 1000.0, BaseMhz = cur - d, TargetMhz = cur });
        }
        return pts;
    }

    // Writes the per-point frequency deltas, then reads the curve back to check the driver really took them.
    public string ApplyCurve(List<VfPoint> pts)
    {
        if (_gpu is null) return "NVAPI unavailable: " + Error;
        try
        {
            try { GPUApi.EnableOverclockedPStates(_gpu.Handle); } catch { }
            var table = GPUApi.GetClockBoostTable(_gpu.Handle);
            foreach (var p in pts)
            {
                int kHz = (int)Math.Round(Math.Clamp(p.TargetMhz - p.BaseMhz, -400, 400) * 1000);
                table.GPUDeltas[p.Index] = new PrivateClockBoostTableV1.GPUDelta(kHz);
            }
            GPUApi.SetClockBoostTable(_gpu.Handle, table);
            var after = ReadCurve();
            int ok = pts.Count(p => after.Any(a => a.Index == p.Index && Math.Abs(a.TargetMhz - p.TargetMhz) <= 15));
            return ok >= pts.Count * 0.9
                ? $"Curve applied and verified ({ok}/{pts.Count} points)."
                : $"The driver accepted the call but only {ok}/{pts.Count} points changed. This GPU or driver probably ignores curve edits through NVAPI.";
        }
        catch (Exception ex) { return "Curve apply failed: " + ex.Message; }
    }

    public string ApplyUndervolt(int mv, int mhz)
    {
        try { var pts = ReadCurve(); VfMath.Flatten(pts, mv, mhz); return ApplyCurve(pts); }
        catch (Exception ex) { return "Undervolt failed: " + ex.Message; }
    }

    // Locks the GPU to one voltage point (like Afterburner's L key). Pass null to release.
    public string LockVoltage(double? mv)
    {
        if (_gpu is null) return "NVAPI unavailable: " + Error;
        try
        {
            var l = mv is double v
                ? new PrivateClockBoostLockV2.ClockBoostLock(PublicClockDomain.Graphics, ClockLockMode.Manual, (uint)Math.Round(v * 1000))
                : new PrivateClockBoostLockV2.ClockBoostLock(PublicClockDomain.Graphics, ClockLockMode.None, 0);
            GPUApi.SetClockBoostLock(_gpu.Handle, new PrivateClockBoostLockV2(new[] { l }));
            return mv is double m ? $"Voltage locked at {m:0} mV." : "Voltage lock released.";
        }
        catch (Exception ex) { return "Voltage lock failed: " + ex.Message; }
    }

    public double? CurrentMv()
    {
        try { return GPUApi.GetCurrentVoltage(_gpu!.Handle).ValueInMicroVolt / 1000.0; } catch { return null; }
    }

    // The exact ranges the driver allows for the core/memory offsets (MHz) and the power target (%).
    public DriverLimits? ReadLimits()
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
    public string Describe()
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

    public void Dispose() { try { NVIDIA.Unload(); } catch { } }
}
