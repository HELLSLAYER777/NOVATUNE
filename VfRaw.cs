using System.Runtime.InteropServices;
namespace NovaTune;

// Raw NVAPI voltage/frequency curve access. The buffer layouts, function IDs and the
// info -> status -> control read sequence are taken from the Green Curve project
// (MIT, github.com/aufkrawall/green-curve), which is validated on Pascal to Blackwell.
public sealed class VfRaw
{
    public delegate IntPtr FQuery(uint id);
    public delegate int FInit();
    public delegate int FEnum(IntPtr handles, out uint count);
    public delegate int FBuf(IntPtr gpu, IntPtr buf);

    const uint IdInit = 0x0150E828, IdEnum = 0xE5AC921F;
    const uint IdStatus = 0x21537AD4, IdInfo = 0x507B4B59, IdControl = 0x23F1B133, IdSet = 0x0733E009;
    const int InfoSize = 0x182C, StatusSize = 0x1C28, ControlSize = 0x2420, Points = 128, MinVisibleMv = 700;

    FQuery? _qi; IntPtr _gpu;
    readonly byte[] _mask = new byte[32];
    uint _numClocks;
    public string? Error { get; private set; }
    public bool Ready => _gpu != IntPtr.Zero;

    public VfRaw()
    {
        try
        {
            if (!NativeLibrary.TryLoad("nvapi64.dll", out var lib)) { Error = "nvapi64.dll not found"; return; }
            if (!NativeLibrary.TryGetExport(lib, "nvapi_QueryInterface", out var q)) { Error = "nvapi_QueryInterface missing"; return; }
            _qi = Marshal.GetDelegateForFunctionPointer<FQuery>(q);
            var init = _qi(IdInit); var en = _qi(IdEnum);
            if (init == IntPtr.Zero || en == IntPtr.Zero) { Error = "NVAPI init/enum unavailable"; return; }
            int r = Marshal.GetDelegateForFunctionPointer<FInit>(init)();
            if (r != 0) { Error = $"NvAPI_Initialize failed ({r})"; return; }
            var arr = Marshal.AllocHGlobal(IntPtr.Size * 64);
            try
            {
                for (int i = 0; i < 64; i++) Marshal.WriteIntPtr(arr, i * IntPtr.Size, IntPtr.Zero);
                r = Marshal.GetDelegateForFunctionPointer<FEnum>(en)(arr, out var count);
                if (r != 0 || count == 0) { Error = $"no NVIDIA GPU found ({r})"; return; }
                _gpu = Marshal.ReadIntPtr(arr);
            }
            finally { Marshal.FreeHGlobal(arr); }
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    static byte[] NewBuf(int size) { var b = new byte[size]; BitConverter.GetBytes((uint)((1 << 16) | size)).CopyTo(b, 0); return b; }

    int Call(uint id, byte[] data)
    {
        var fn = _qi!(id);
        if (fn == IntPtr.Zero) return -9999;
        var d = Marshal.GetDelegateForFunctionPointer<FBuf>(fn);
        var p = Marshal.AllocHGlobal(data.Length);
        try { Marshal.Copy(data, 0, p, data.Length); int r = d(_gpu, p); Marshal.Copy(p, data, 0, data.Length); return r; }
        finally { Marshal.FreeHGlobal(p); }
    }

    // Step 1: which points are editable, and how many clocks the curve has.
    bool ReadInfo(out string err)
    {
        err = "";
        if (!Ready) { err = Error ?? "NVAPI not ready"; return false; }
        var b = NewBuf(InfoSize);
        for (int i = 0; i < 32; i++) b[4 + i] = 0xFF;
        int r = Call(IdInfo, b);
        if (r != 0) { err = $"info call failed (NVAPI status {r})"; return false; }
        Array.Copy(b, 4, _mask, 0, 32);
        _numClocks = BitConverter.ToUInt32(b, 0x14);
        if (_numClocks == 0 || _mask.All(x => x == 0)) { err = "the driver returned an empty curve description"; return false; }
        return true;
    }

    byte[]? ReadControl()
    {
        var b = NewBuf(ControlSize);
        Array.Copy(_mask, 0, b, 4, 32);
        return Call(IdControl, b) == 0 ? b : null;
    }

    public List<VfPoint> Read()
    {
        if (!ReadInfo(out var err)) throw new InvalidOperationException(err);
        var st = NewBuf(StatusSize);
        Array.Copy(_mask, 0, st, 4, 32);
        BitConverter.GetBytes(_numClocks).CopyTo(st, 0x24);
        int r = Call(IdStatus, st);
        if (r != 0) throw new InvalidOperationException($"status call failed (NVAPI status {r})");
        var ct = ReadControl() ?? throw new InvalidOperationException("control table read failed");
        var pts = new List<VfPoint>();
        for (int i = 0; i < Points; i++)
        {
            uint freq = BitConverter.ToUInt32(st, 0x48 + i * 0x1C), volt = BitConverter.ToUInt32(st, 0x48 + i * 0x1C + 4);
            if (freq == 0 || volt / 1000 < MinVisibleMv) continue; // unpopulated or idle placeholder
            int delta = BitConverter.ToInt32(ct, 0x44 + i * 0x24 + 0x14);
            pts.Add(new VfPoint
            {
                Index = i, Mv = volt / 1000.0, BaseMhz = (freq - (long)delta) / 1000.0, TargetMhz = freq / 1000.0,
                CurrentDeltaKHz = delta, Editable = (_mask[i / 8] & (1 << (i % 8))) != 0
            });
        }
        if (pts.Count < 2) throw new InvalidOperationException("the driver returned no usable curve points");
        return pts;
    }

    // Writes one point at a time (one mask bit per call, like Green Curve), then reads back to verify.
    public string Apply(List<VfPoint> pts, int minKHz, int maxKHz)
    {
        if (!ReadInfo(out var err)) return "Cannot prepare the curve write: " + err;
        var want = new Dictionary<int, int>(); int written = 0, skipped = 0; string? firstErr = null;
        foreach (var p in pts)
        {
            int d = Math.Clamp((int)Math.Round((p.TargetMhz - p.BaseMhz) * 1000), minKHz, maxKHz);
            want[p.Index] = d;
            if (d == p.CurrentDeltaKHz) continue;
            if (!p.Editable) { skipped++; continue; }
            var buf = ReadControl();
            if (buf is null) { firstErr ??= "control table read failed"; continue; }
            Array.Clear(buf, 4, 32);
            buf[4 + p.Index / 8] = (byte)(1 << (p.Index % 8));
            BitConverter.GetBytes(d).CopyTo(buf, 0x44 + p.Index * 0x24 + 0x14);
            int r = Call(IdSet, buf);
            if (r == 0) written++; else firstErr ??= $"point {p.Index}: NVAPI status {r}";
        }
        int ok = 0;
        try { ok = Read().Count(a => want.TryGetValue(a.Index, out var w) && Math.Abs(a.CurrentDeltaKHz - w) <= 15000); }
        catch (Exception ex) { firstErr ??= "read-back failed: " + ex.Message; }
        var msg = $"Wrote {written} point(s). The driver now reports {ok} of {want.Count} points at the requested offset.";
        if (skipped > 0) msg += $" {skipped} point(s) are locked by the driver.";
        if (firstErr is not null) msg += " First error: " + firstErr + ".";
        return msg;
    }
}
