using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
namespace NovaTune;

public record Snapshot(float? Temp, float? Load, float? PowerW, float? CoreClock, double Kwh, bool Tripped, string? Game);

// Read-only phone dashboard. Anyone on your network who has the URL (it contains a random
// token) can view it. HTTP only, no HTTPS. Needs admin (the app already runs as admin).
public sealed class Dashboard : IDisposable
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly string _token = Guid.NewGuid().ToString("N")[..8];
    HttpListener? _l;
    public volatile Snapshot Latest = new(null, null, null, null, 0, false, null);

    const string Page = """
<!doctype html><meta name="viewport" content="width=device-width,initial-scale=1">
<body style="background:#111;color:#fff;font-family:sans-serif;text-align:center;padding-top:40px">
<h1 id="t" style="font-size:72px;margin:0">--</h1><p id="d"></p>
<script>
const q=location.search,T=document.getElementById('t'),D=document.getElementById('d');
async function f(){try{const r=await (await fetch('/api'+q)).json();
T.textContent=(r.temp??'--')+' °C';T.style.color=r.tripped?'#f55':'#fff';
D.textContent='Load '+(r.load??'--')+'% · '+(r.powerW??'--')+' W · '+(r.coreClock??'--')+' MHz · '+r.kwh.toFixed(3)+' kWh'+(r.game?' · '+r.game:'');}catch(e){}}
setInterval(f,1000);f();
</script>
""";

    public string Start(int port = 8765)
    {
        try
        {
            Stop();
            _l = new HttpListener();
            _l.Prefixes.Add($"http://+:{port}/");
            _l.Start();
            var l = _l;
            _ = Task.Run(() => Loop(l));
            var ip = Dns.GetHostEntry(Dns.GetHostName()).AddressList
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString() ?? "localhost";
            return $"http://{ip}:{port}/?t={_token}";
        }
        catch (Exception ex) { return "Dashboard failed: " + ex.Message; }
    }

    async Task Loop(HttpListener l)
    {
        while (l.IsListening)
        {
            HttpListenerContext c;
            try { c = await l.GetContextAsync(); } catch { break; }
            try { Handle(c); } catch { }
        }
    }

    void Handle(HttpListenerContext c)
    {
        if (c.Request.QueryString["t"] != _token) { c.Response.StatusCode = 403; c.Response.Close(); return; }
        bool api = c.Request.Url!.AbsolutePath == "/api";
        var bytes = Encoding.UTF8.GetBytes(api ? JsonSerializer.Serialize(Latest, Json) : Page);
        c.Response.ContentType = api ? "application/json" : "text/html; charset=utf-8";
        c.Response.OutputStream.Write(bytes, 0, bytes.Length);
        c.Response.Close();
    }

    public void Stop() { try { _l?.Stop(); _l?.Close(); } catch { } _l = null; }
    public void Dispose() => Stop();
}
