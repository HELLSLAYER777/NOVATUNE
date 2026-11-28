using System.IO;
using System.Text.Json;
namespace NovaTune;

public sealed class AppSettings
{
    static readonly string[] DefaultSet = { "gpu_temp", "gpu_load", "gpu_power", "gpu_clock" };
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; }
    public bool StartMinimized { get; set; }
    public bool ApplyOnStart { get; set; }
    public bool PendingApply { get; set; }
    public string StartupProfile { get; set; } = "main";      // none, main, slot1 .. slot5
    public bool ExitAfterStartupApply { get; set; }
    public bool ReapplyAfterSleep { get; set; } = true;
    public double PowerScale { get; set; } = 1.0;              // corrects power readings on shunt-modded cards
    public double UiScale { get; set; } = 1.0;
    public bool AlwaysOnTop { get; set; }
    public bool CompactDashboard { get; set; }
    public bool DropTail { get; set; } = true;
    public bool FanUseGpu { get; set; } = true;
    public bool FanUseHot { get; set; }
    public bool OsdSingleLine { get; set; }
    public List<string> Gauges { get; set; } = new(DefaultSet);
    public List<string> Charts { get; set; } = new(DefaultSet);
    public List<string> OsdOrder { get; set; } = new();
    public List<string> OsdOn { get; set; } = new() { "fps", "gpu_temp", "gpu_load" };
    public Dictionary<string, string> Hotkeys { get; set; } = DefaultHotkeys();

    static Dictionary<string, string> DefaultHotkeys() => new()
    {
        ["slot1"] = "Ctrl+Alt+F1", ["slot2"] = "Ctrl+Alt+F2", ["slot3"] = "Ctrl+Alt+F3", ["slot4"] = "Ctrl+Alt+F4", ["slot5"] = "Ctrl+Alt+F5",
    };

    // Restores every preference to its fresh-install value. Lists are changed in place because the UI holds references to them.
    public void ResetPreferences()
    {
        MinimizeToTray = true; CloseToTray = false; StartMinimized = false; ApplyOnStart = false;
        StartupProfile = "main"; ExitAfterStartupApply = false; ReapplyAfterSleep = true; PowerScale = 1.0; UiScale = 1.0;
        AlwaysOnTop = false; CompactDashboard = false; DropTail = true; FanUseGpu = true; FanUseHot = false; OsdSingleLine = false;
        Gauges.Clear(); Gauges.AddRange(DefaultSet); Charts.Clear(); Charts.AddRange(DefaultSet);
        OsdOrder.Clear(); OsdOn.Clear(); OsdOn.AddRange(new[] { "fps", "gpu_temp", "gpu_load" });
        Hotkeys.Clear(); foreach (var kv in DefaultHotkeys()) Hotkeys[kv.Key] = kv.Value;
    }

    static string PathFor() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NovaTune", "settings.json");

    public static AppSettings Load()
    {
        try { return File.Exists(PathFor()) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(PathFor())) ?? new() : new(); }
        catch { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathFor())!);
            File.WriteAllText(PathFor(), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
