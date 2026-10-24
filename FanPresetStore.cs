using System.IO;
using System.Text.Json;
namespace NovaTune;

// User-saved fan curve presets: %AppData%\NovaTune\fan-presets.json
public static class FanPresetStore
{
    static string PathFor() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NovaTune", "fan-presets.json");

    public static Dictionary<string, List<FanPoint>> Load()
    {
        try { return File.Exists(PathFor()) ? JsonSerializer.Deserialize<Dictionary<string, List<FanPoint>>>(File.ReadAllText(PathFor())) ?? new() : new(); }
        catch { return new(); }
    }

    public static void Save(Dictionary<string, List<FanPoint>> d)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathFor())!);
        File.WriteAllText(PathFor(), JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
    }
}
