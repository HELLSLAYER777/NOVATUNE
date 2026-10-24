using System.IO;
using System.Text.Json;
namespace NovaTune;

public sealed class AppSettings
{
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; }
    public bool StartMinimized { get; set; }
    public bool ApplyOnStart { get; set; }
    public bool PendingApply { get; set; }
    public List<string> Gauges { get; set; } = new() { "gpu_temp", "gpu_load", "gpu_power", "gpu_clock" };
    public List<string> Charts { get; set; } = new() { "gpu_temp", "gpu_load", "gpu_power", "gpu_clock" };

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
