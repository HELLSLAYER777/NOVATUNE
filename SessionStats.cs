namespace NovaTune;

public record StatRow(string Metric, string Now, string Min, string Average, string Max);

// Running statistics for this session, and plain-language advice built from them.
public sealed class SessionStats
{
    sealed class Acc { public double Min = double.MaxValue, Max = double.MinValue, Sum, Now; public long N; }
    readonly Dictionary<string, Acc> _a = new();
    int _loaded, _powerCap, _thermal;
    double _loadedTempSum, _loadedTempMax;
    public DateTime Start { get; private set; } = DateTime.Now;

    public void Add(string id, double v)
    {
        if (!_a.TryGetValue(id, out var a)) _a[id] = a = new Acc();
        a.Now = v; a.N++; a.Sum += v;
        if (v < a.Min) a.Min = v;
        if (v > a.Max) a.Max = v;
    }

    // Called once per second while the GPU is busy.
    public void Busy(double temp, string limiterKind)
    {
        _loaded++; _loadedTempSum += temp; _loadedTempMax = Math.Max(_loadedTempMax, temp);
        if (limiterKind == "power") _powerCap++;
        if (limiterKind == "thermal") _thermal++;
    }

    public void Reset()
    {
        _a.Clear(); _loaded = _powerCap = _thermal = 0; _loadedTempSum = _loadedTempMax = 0; Start = DateTime.Now;
    }

    static string Fmt(double v) => v.ToString("0.#");

    public List<StatRow> Rows() => Metrics.All.Where(m => _a.ContainsKey(m.Id)).Select(m =>
    {
        var a = _a[m.Id];
        return new StatRow($"{m.Name} ({m.Unit})", Fmt(a.Now), Fmt(a.Min), Fmt(a.Sum / a.N), Fmt(a.Max));
    }).ToList();

    public string Summary()
    {
        var up = DateTime.Now - Start;
        return $"Session length: {(int)up.TotalHours}h {up.Minutes:00}m {up.Seconds:00}s\nBusy time (GPU load above 85%): {_loaded / 60}m {_loaded % 60:00}s";
    }

    public string Insights()
    {
        if (_loaded < 60) return "Collecting data. Play a game or run a benchmark for a minute and NovaTune will tell you what is holding your GPU back.";
        double pc = 100.0 * _powerCap / _loaded, th = 100.0 * _thermal / _loaded, avg = _loadedTempSum / _loaded;
        var tips = new List<string>();
        if (pc > 20) tips.Add($"The power limit held the GPU back for {pc:0}% of the time it was busy. Raise the power target on the Tuning page, or lower the voltage on the V/F Curve page so the same speed fits in less power.");
        if (th > 5) tips.Add($"Heat slowed the GPU for {th:0}% of the time it was busy. Use a stronger fan preset on the Cooling page, clean the card, or improve case airflow.");
        if (pc <= 20 && th <= 5) tips.Add("Nothing is holding the GPU back while it is busy. For more speed, raise the core offset a little at a time and test for stability.");
        if (avg < 65 && th <= 5) tips.Add($"The GPU averages only {avg:0} °C under load. A quieter fan preset will cost you almost no performance.");
        if (_loadedTempMax >= 85) tips.Add($"The GPU peaked at {_loadedTempMax:0} °C. An undervolt or a stronger fan curve will keep it cooler.");
        return string.Join("\n\n", tips);
    }
}
