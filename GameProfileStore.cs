using System.IO;
using System.Text.Json;
namespace NovaTune;

// Per-game profiles: process name (without .exe) -> Profile, stored in %AppData%\NovaTune\games.json
public static class GameProfileStore
{
    static string PathFor() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NovaTune", "games.json");

    public static Dictionary<string, Profile> Load()
    {
        var d = new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(PathFor()))
        {
            var x = JsonSerializer.Deserialize<Dictionary<string, Profile>>(File.ReadAllText(PathFor()));
            if (x is not null) foreach (var kv in x) d[kv.Key] = kv.Value;
        }
        return d;
    }

    public static void Save(Dictionary<string, Profile> d)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathFor())!);
        File.WriteAllText(PathFor(), JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
    }
}

public record ProcInfo(string Name, string Title, int MemMB, string Rtss);
public record GameRow(string Game, int CoreMhz, int MemMhz, float PowerPct, int UvMv, int UvMhz, string Osd);
