using System.Diagnostics;
namespace NovaTune;

// NVIDIA tuning through nvidia-smi (needs admin). AMD/Intel and core/memory
// offsets and the V/F curve need vendor SDKs: see README roadmap.
public static class Tuner
{
    public static (double Min, double Max)? PowerRange()
    {
        var parts = Run("--query-gpu=power.min_limit,power.max_limit --format=csv,noheader,nounits").Split(',');
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        return parts.Length >= 2 && double.TryParse(parts[0].Trim(), ci, out var lo) && double.TryParse(parts[1].Trim(), ci, out var hi)
            ? (lo, hi) : null;
    }

    // Never sends a value outside the range the driver reports.
    public static string SetPowerLimit(int watts)
    {
        var r = PowerRange();
        if (r is not null) watts = Math.Clamp(watts, (int)Math.Ceiling(r.Value.Min), (int)Math.Floor(r.Value.Max));
        return Run($"-pl {watts}");
    }
    public static string LockClocks(string minMax) => Run($"-lgc {minMax}");
    public static string ResetClocks() => Run("-rgc");

    static string Run(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("nvidia-smi", args)
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
            var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            return o;
        }
        catch (Exception ex) { return "nvidia-smi failed: " + ex.Message; }
    }
}
