using LibreHardwareMonitor.Hardware;
namespace NovaTune;

public record Reading(string Hardware, string Name, string Type, float? Value);

// Everything the app needs from the sensors, read together on a background thread.
public sealed record SensorSample(List<Reading> Readings, float? GpuTemp, float? GpuLoad, float? GpuPower, float? GpuClock,
    float? MemClock, float? Vram, float? FanPct, float? CpuLoad, float? CpuTemp, float? Ram, List<(string Name, float Rpm)> FanRpms, float? GpuHotspot, float? GpuMemTemp);

public sealed class SensorService : IDisposable
{
    readonly Computer _pc = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true, IsStorageEnabled = true };
    readonly object _gate = new();
    int _polls;
    public string? Error { get; }
    public SensorService()
    {
        try { _pc.Open(); } catch (Exception ex) { Error = ex.Message; }
    }

    IEnumerable<IHardware> All() =>
        _pc.Hardware.SelectMany(h => new[] { h }.Concat(h.SubHardware));

    IEnumerable<IHardware> Gpus() => All().Where(h =>
        h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel);

    // Reads every sensor once. Slow to run (drivers, drives), so call it from a background thread only.
    public SensorSample Sample()
    {
        lock (_gate)
        {
            bool slow = _polls++ % 15 == 0; // drives are slow to read, so they are refreshed every 15 seconds
            var list = new List<Reading>();
            foreach (var h in All())
            {
                if (!(h.HardwareType == HardwareType.Storage && !slow))
                {
                    try { h.Update(); } catch { continue; }
                }
                list.AddRange(h.Sensors.Select(x => new Reading(h.Name, x.Name, x.SensorType.ToString(), x.Value)));
            }
            return new SensorSample(list, GpuTemp(), GpuValue(SensorType.Load, "Core"), GpuValue(SensorType.Power),
                GpuValue(SensorType.Clock, "Core"), GpuValue(SensorType.Clock, "Memory"), GpuValue(SensorType.SmallData, "Memory Used"),
                GpuValue(SensorType.Control, "Fan"), CpuValue(SensorType.Load, "Total"), CpuTemp(), MemValue(), GpuFanRpms(),
                GpuValue(SensorType.Temperature, "Hot Spot"), GpuValue(SensorType.Temperature, "Memory"));
        }
    }

    public float? GpuTemp() => Gpus().SelectMany(h => h.Sensors)
        .FirstOrDefault(s => s.SensorType == SensorType.Temperature && s.Name.Contains("Core"))?.Value;

    public float? GpuValue(SensorType type, string? nameContains = null) => Gpus().SelectMany(h => h.Sensors)
        .FirstOrDefault(s => s.SensorType == type && (nameContains is null || s.Name.Contains(nameContains)))?.Value;

    public float? CpuValue(SensorType type, string? nameContains = null) => All()
        .Where(h => h.HardwareType == HardwareType.Cpu).SelectMany(h => h.Sensors)
        .FirstOrDefault(s => s.SensorType == type && (nameContains is null || s.Name.Contains(nameContains)))?.Value;

    public static bool PawnIoInstalled
    {
        get { try { return LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled; } catch { return false; } }
    }

    // Picks the most meaningful CPU temperature that actually has a reading.
    public float? CpuTemp()
    {
        var temps = All().Where(h => h.HardwareType == HardwareType.Cpu).SelectMany(h => h.Sensors)
            .Where(x => x.SensorType == SensorType.Temperature && x.Value is float f && f > 0 && f < 150).ToList();
        if (temps.Count == 0) return null;
        foreach (var key in new[] { "Package", "Tctl", "Tdie", "Core Max", "Average", "CPU" })
            if (temps.FirstOrDefault(x => x.Name.Contains(key, StringComparison.OrdinalIgnoreCase)) is { } hit) return hit.Value;
        return temps.Max(x => x.Value);
    }

    public List<(string Name, float Rpm)> GpuFanRpms() => Gpus().SelectMany(h => h.Sensors)
        .Where(x => x.SensorType == SensorType.Fan && x.Value is not null).Select(x => (x.Name, x.Value!.Value)).ToList();

    public float? MemValue() => All().Where(h => h.HardwareType == HardwareType.Memory).SelectMany(h => h.Sensors)
        .FirstOrDefault(x => x.SensorType == SensorType.Load && x.Name == "Memory")?.Value;

    public void SetFan(int pct) { lock (_gate) SetFanCore(pct); }
    public void FanAuto() { lock (_gate) FanAutoCore(); }

    void SetFanCore(int pct)
    {
        foreach (var s in Gpus().SelectMany(h => h.Sensors).Where(s => s.SensorType == SensorType.Control))
            s.Control?.SetSoftware(Math.Clamp(pct, 0, 100));
    }

    void FanAutoCore()
    {
        foreach (var s in Gpus().SelectMany(h => h.Sensors).Where(s => s.SensorType == SensorType.Control))
            s.Control?.SetDefault();
    }

    public void Dispose() { lock (_gate) _pc.Close(); }
}
