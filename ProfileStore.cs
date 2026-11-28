using System.IO;
using System.Text.Json;
namespace NovaTune;

public record Profile(int PowerLimitW, string Clocks, bool AutoFan, List<FanPoint> Curve,
    int CoreOffsetMhz = 0, int MemOffsetMhz = 0, float PowerPercent = 100,
    int UvMv = 0, int UvMhz = 0, bool Osd = true, int FixedFan = 0);

public static class ProfileStore
{
    static string PathFor() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NovaTune", "default.json");

    public static void Save(Profile p)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathFor())!);
        File.WriteAllText(PathFor(), JsonSerializer.Serialize(p, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static Profile? Load() =>
        File.Exists(PathFor()) ? JsonSerializer.Deserialize<Profile>(File.ReadAllText(PathFor())) : null;
}
