namespace NovaTune;

public record TelemRow(string Group, string Reading, string Value);

// Builds the Telemetry page: everything the driver reports, grouped.
public static class TelemetryRows
{
    static readonly (ulong Bit, string Name)[] Reasons =
    {
        (0x1, "GPU idle"), (0x2, "Application clocks setting"), (0x4, "Software power cap"), (0x8, "Hardware slowdown"),
        (0x10, "Sync boost"), (0x20, "Software thermal slowdown"), (0x40, "Hardware thermal slowdown"),
        (0x80, "Hardware power brake"), (0x100, "Display clock setting"),
    };

    static string W(uint? mw) => mw is uint v ? $"{v / 1000.0:0.#} W" : "n/a";
    static string Mhz(uint? v) => v is uint x ? $"{x} MHz" : "n/a";
    static string C(float? v) => v is float x ? $"{x:0} °C" : "n/a";

    public static List<TelemRow> Build(NvmlApi n, double? coreMv, SensorSample? s, ulong? throttle)
    {
        var r = new List<TelemRow>();
        void Add(string g, string name, string val) => r.Add(new TelemRow(g, name, val));

        Add("Rails", "Core voltage (NVAPI)", coreMv is double mv ? $"{mv:0} mV" : "n/a");

        Add("Clocks", "Graphics", $"{Mhz(n.ClockMhz(0))}  (max {Mhz(n.MaxClockMhz(0))})");
        Add("Clocks", "SM", Mhz(n.ClockMhz(1)));
        Add("Clocks", "Memory", $"{Mhz(n.ClockMhz(2))}  (max {Mhz(n.MaxClockMhz(2))})");
        Add("Clocks", "Video", Mhz(n.ClockMhz(3)));
        Add("Clocks", "Core offset / memory offset", $"{(n.CoreOffsetNow() is int c ? c.ToString("+0;-0;0") : "n/a")} MHz / {(n.MemOffsetNowDisplay() is int m ? m.ToString("+0;-0;0") : "n/a")} MHz");

        Add("Power", "Board power now", W(n.PowerUsageMw()));
        Add("Power", "Requested limit", W(n.PowerLimitNowMw()));
        Add("Power", "Enforced limit", W(n.PowerEnforcedMw()));
        Add("Power", "Default limit", W(n.PowerDefaultMw()));
        if (n.PowerLimitsMw() is { } pl) Add("Power", "Allowed range", $"{pl.Min / 1000.0:0.#} to {pl.Max / 1000.0:0.#} W");

        Add("P-state", "Performance state", n.PState() is int ps ? "P" + ps : "n/a");
        if (n.Utilization() is { } u) { Add("P-state", "GPU utilization", u.Gpu + " %"); Add("P-state", "Memory controller utilization", u.Mem + " %"); }

        Add("Temperatures", "GPU (driver)", n.TemperatureC() is uint t ? t + " °C" : "n/a");
        Add("Temperatures", "Hotspot", C(s?.GpuHotspot));
        Add("Temperatures", "Memory junction", C(s?.GpuMemTemp));
        Add("Temperatures", "CPU", C(s?.CpuTemp));
        Add("Temperatures", "Slowdown / shutdown thresholds", $"{(n.Threshold(1) is uint a ? a + " °C" : "n/a")} / {(n.Threshold(0) is uint b ? b + " °C" : "n/a")}");
        Add("Temperatures", "Temperature target", n.Threshold(5) is uint tt ? tt + " °C" : "not supported");

        foreach (var (bit, name) in Reasons)
            Add("Boost limits", name, throttle is ulong th ? ((th & bit) != 0 ? "ACTIVE" : "-") : "n/a");

        if (n.Memory() is { } mem)
        {
            Add("Memory / PCIe", "VRAM used", $"{mem.Used / 1048576} MB of {mem.Total / 1048576} MB ({100.0 * mem.Used / Math.Max(1, mem.Total):0} %)");
            Add("Memory / PCIe", "VRAM free", $"{mem.Free / 1048576} MB");
        }
        Add("Memory / PCIe", "PCIe link now", n.PcieGen() is uint g && n.PcieWidth() is uint w ? $"Gen {g} x{w}" : "n/a");
        Add("Memory / PCIe", "PCIe link maximum", n.PcieMaxGen() is uint mg && n.PcieMaxWidth() is uint mw ? $"Gen {mg} x{mw}" : "n/a");
        Add("Memory / PCIe", "PCIe traffic (send / receive)", n.PcieKBps(0) is uint tx && n.PcieKBps(1) is uint rx ? $"{tx / 1024.0:0.#} / {rx / 1024.0:0.#} MB/s" : "n/a");

        Add("GPU info", "Name", n.DeviceName() ?? "n/a");
        Add("GPU info", "Driver", n.DriverVersion() ?? "n/a");
        Add("GPU info", "VBIOS", n.Vbios() ?? "n/a");
        Add("GPU info", "UUID", n.Uuid() ?? "n/a");
        return r;
    }
}
