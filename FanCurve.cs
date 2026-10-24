namespace NovaTune;

public record FanPoint(float Temp, float Pct);

public static class FanCurve
{
    public static readonly List<FanPoint> Default = new()
    {
        new(30, 25), new(50, 40), new(65, 60), new(75, 80), new(85, 100)
    };

    public static readonly Dictionary<string, FanPoint[]> Presets = new()
    {
        ["Silent"] = new FanPoint[] { new(30, 30), new(55, 35), new(65, 45), new(75, 60), new(85, 80), new(92, 100) },
        ["Balanced"] = new FanPoint[] { new(30, 30), new(50, 40), new(60, 50), new(70, 65), new(80, 85), new(90, 100) },
        ["Performance"] = new FanPoint[] { new(30, 40), new(45, 50), new(55, 60), new(65, 75), new(75, 90), new(82, 100) },
        ["Aggressive"] = new FanPoint[] { new(30, 50), new(40, 60), new(50, 70), new(60, 85), new(70, 100) },
        ["Max"] = new FanPoint[] { new(30, 100), new(100, 100) },
    };

    public static float Evaluate(List<FanPoint> pts, float temp)
    {
        if (temp <= pts[0].Temp) return pts[0].Pct;
        for (int i = 1; i < pts.Count; i++)
            if (temp <= pts[i].Temp)
            {
                var a = pts[i - 1]; var b = pts[i];
                return a.Pct + (b.Pct - a.Pct) * (temp - a.Temp) / (b.Temp - a.Temp);
            }
        return pts[^1].Pct;
    }
}
