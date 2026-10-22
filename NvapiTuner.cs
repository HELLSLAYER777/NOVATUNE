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
