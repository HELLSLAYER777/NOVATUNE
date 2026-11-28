using System.IO;
using System.Text.Json;
namespace NovaTune;

// Five quick profile slots: %AppData%\NovaTune\slots.json
public static class SlotStore
{
    static string PathFor() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NovaTune", "slots.json");

    public static Dictionary<int, Profile> Load()
    {
        try { return File.Exists(PathFor()) ? JsonSerializer.Deserialize<Dictionary<int, Profile>>(File.ReadAllText(PathFor())) ?? new() : new(); }
        catch { return new(); }
    }

    public static void Save(int slot, Profile p)
    {
        var d = Load(); d[slot] = p;
        Directory.CreateDirectory(Path.GetDirectoryName(PathFor())!);
        File.WriteAllText(PathFor(), JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
    }
}
