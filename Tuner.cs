using System.Diagnostics;
namespace NovaTune;

// NVIDIA tuning through nvidia-smi (needs admin). AMD/Intel and core/memory
// offsets and the V/F curve need vendor SDKs: see README roadmap.
public static class Tuner
{
    public static string SetPowerLimit(int watts) => Run($"-pl {watts}");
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
