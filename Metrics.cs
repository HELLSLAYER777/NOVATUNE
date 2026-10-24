namespace NovaTune;

public record Metric(string Id, string Name, string Unit, string Color, double Max, string Note);

// Everything the dashboard can show, as a gauge or a graph. Max = 0 means the scale adjusts automatically.
public static class Metrics
{
    public static readonly Metric[] All =
    {
        new("gpu_temp", "GPU temperature", "°C", "#FF8A3D", 100, "How hot the GPU core is. Cooler means quieter fans and steadier boost clocks."),
        new("gpu_load", "GPU load", "%", "#34D399", 100, "How busy the GPU is. Near 100% in a game means the GPU is the bottleneck."),
        new("gpu_power", "GPU power", "W", "#4F8CFF", 0, "Electrical power the graphics card is using right now."),
        new("gpu_clock", "GPU core clock", "MHz", "#A78BFA", 0, "Current graphics clock speed. Higher is faster, until power or heat limits it."),
        new("gpu_memclock", "GPU memory clock", "MHz", "#F472B6", 0, "Current video memory speed."),
        new("vram", "VRAM used", "MB", "#22D3EE", 0, "Video memory in use. If it is close to full, lower the texture quality."),
        new("gpu_fan", "Fan speed", "%", "#60A5FA", 100, "How fast the graphics card fans are spinning."),
        new("gpu_volt", "GPU voltage", "mV", "#FBBF24", 0, "Voltage the GPU core runs at. Undervolting lowers this for the same speed."),
        new("cpu_load", "CPU load", "%", "#F87171", 100, "How busy the processor is. High CPU load with low GPU load means a CPU bottleneck."),
        new("cpu_temp", "CPU temperature", "°C", "#FB923C", 100, "Processor temperature."),
        new("ram", "RAM used", "%", "#C084FC", 100, "Share of system memory in use."),
        new("fps", "Frame rate", "FPS", "#34D399", 0, "Frames per second. Needs RivaTuner (RTSS) running with a game open."),
        new("frametime", "Frame time", "ms", "#FACC15", 0, "Time to draw one frame. Spikes mean stutter. Needs RivaTuner (RTSS)."),
        new("efficiency", "Efficiency", "MHz/W", "#2DD4BF", 0, "Calculated: clock speed per watt. Higher means more speed for the same power. A good undervolt raises it."),
        new("fps_watt", "Performance per watt", "FPS/W", "#A3E635", 0, "Calculated: frames per second for each watt of GPU power. Needs RivaTuner (RTSS)."),
        new("headroom", "Thermal headroom", "°C", "#38BDF8", 0, "Calculated: degrees left before the watchdog forces the fans to 100%."),
    };
}
