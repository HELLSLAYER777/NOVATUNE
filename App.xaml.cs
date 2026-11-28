using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
namespace NovaTune;

public partial class App : Application
{
    public static bool ReadOnly { get; private set; }
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int processId);

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Report(e.Exception);
            e.Handled = true;
            if (MainWindow is null) Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception); e.SetObserved(); };
    }

    // Command line: --status, --core N, --mem N, --power-pct N, --power-watts N, --reset, --read-only, --help.
    protected override void OnStartup(StartupEventArgs e)
    {
        var args = e.Args.Select(a => a.ToLowerInvariant()).ToList();
        ReadOnly = args.Contains("--read-only");
        bool cli = args.Any(a => a is "--help" or "--status" or "--version" or "--core" or "--mem" or "--power-pct" or "--power-watts" or "--reset");
        if (cli)
        {
            AttachConsole(-1); // print into the console that started NovaTune
            Console.WriteLine(RunCli(args));
            Shutdown(0);
            return;
        }
        base.OnStartup(e);
    }

    static double? Num(List<string> a, string name) =>
        a.IndexOf(name) is int i && i >= 0 && i + 1 < a.Count && double.TryParse(a[i + 1], out var v) ? v : null;

    static string RunCli(List<string> a)
    {
        if (a.Contains("--help"))
            return "NovaTune command line\n  --status              print the GPU state as JSON\n  --core N --mem N      set core / memory offset in MHz\n  --power-pct N         set the power target in percent\n  --power-watts N       set the power cap in watts\n  --reset               back to stock (offsets 0, power 100%)\n  --read-only           open the app, or run these commands, without changing anything\n  --minimized           start hidden in the tray";
        if (a.Contains("--version")) return "NovaTune " + (typeof(App).Assembly.GetName().Version?.ToString() ?? "");
        using var nv = new NvapiTuner { ReadOnly = ReadOnly };
        var n = nv.Nvml;
        var sb = new StringBuilder();
        bool change = a.Contains("--reset") || a.Contains("--core") || a.Contains("--mem") || a.Contains("--power-pct") || a.Contains("--power-watts");
        if (change)
        {
            if (ReadOnly) sb.AppendLine("Read-only mode: nothing was changed.");
            else
            {
                bool reset = a.Contains("--reset");
                int core = reset ? 0 : (int)(Num(a, "--core") ?? n.CoreOffsetNow() ?? 0);
                int mem = reset ? 0 : (int)(Num(a, "--mem") ?? n.MemOffsetNowDisplay() ?? 0);
                double pct = reset ? 100 : Num(a, "--power-pct") ?? 100;
                if (!reset && Num(a, "--power-watts") is double w && n.PowerDefaultMw() is uint d && d > 0) pct = w * 1000.0 / d * 100;
                sb.AppendLine(nv.ApplyTuning(core, mem, (float)pct, null).Trim());
            }
        }
        var status = new
        {
            gpu = nv.GpuName, driver = n.DriverVersion(), vbios = n.Vbios(),
            power_mw = new { current = n.PowerLimitNowMw(), enforced = n.PowerEnforcedMw(), @default = n.PowerDefaultMw(), usage = n.PowerUsageMw() },
            clocks_mhz = new { graphics = n.ClockMhz(0), memory = n.ClockMhz(2), graphics_max = n.MaxClockMhz(0) },
            offsets_mhz = new { core = n.CoreOffsetNow(), memory = n.MemOffsetNowDisplay() },
            temperature_c = n.TemperatureC(), pstate = n.PState(), fan_percent = n.FanSpeeds(),
            limited_by = NvmlApi.Limiter(n.ThrottleReasons()).Label, read_only = ReadOnly,
        };
        sb.Append(JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }));
        return sb.ToString();
    }

    // Writes Documents\novatune-crash.log and shows the error, so a failed start is never silent.
    static void Report(Exception? ex)
    {
        var text = $"{DateTime.Now:O}\n{ex}\n\n";
        try
        {
            File.AppendAllText(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "novatune-crash.log"), text);
        }
        catch { }
        MessageBox.Show(text, "NovaTune error (also saved to Documents\\novatune-crash.log)");
    }
}
