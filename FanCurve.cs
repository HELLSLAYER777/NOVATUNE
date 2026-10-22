namespace NovaTune;

public record FanPoint(float Temp, float Pct);

public static class FanCurve
{
    public static readonly List<FanPoint> Default = new()
    {
        new(30, 25), new(50, 40), new(65, 60), new(75, 80), new(85, 100)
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
