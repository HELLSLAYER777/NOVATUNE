using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
namespace NovaTune;

public record RtssApp(string Name, int Pid, double Fps, double FrameMs);

// Talks to RivaTuner Statistics Server through its shared memory ("RTSSSharedMemoryV2"):
// writes OSD text into a free OSD slot and reads the apps RTSS has hooked (with FPS).
public sealed class RtssOsd : IDisposable
{
    const string Owner = "NovaTune";
    MemoryMappedFile? _mmf;
    MemoryMappedViewAccessor? _v;
    uint _ver, _appSize, _appOff, _appCount, _osdSize, _osdOff, _osdCount;
    public bool Connected => _v is not null;

    public bool Open()
    {
        if (Connected) return true;
        try
        {
            _mmf = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.ReadWrite);
            _v = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            if (U(0) != 0x52545353) throw new InvalidDataException("RTSS signature mismatch");
            _ver = U(4); _appSize = U(8); _appOff = U(12); _appCount = U(16);
            _osdSize = U(20); _osdOff = U(24); _osdCount = U(28);
            return true;
        }
        catch { Close(); return false; }
    }

    uint U(long o) => _v!.ReadUInt32(o);

    string Str(long off, int len)
    {
        var buf = new byte[len];
        _v!.ReadArray(off, buf, 0, len);
        int n = Array.IndexOf(buf, (byte)0); if (n < 0) n = len;
        return Encoding.Latin1.GetString(buf, 0, n);
    }

    void PutStr(long off, int len, string s)
    {
        var bytes = Encoding.Latin1.GetBytes(s);
        int n = Math.Min(bytes.Length, len - 1);
        _v!.WriteArray(off, bytes, 0, n);
        _v.Write(off + n, (byte)0);
    }

    void Bump() => _v!.Write(32, U(32) + 1u); // dwOSDFrame: tells RTSS the OSD changed

    public List<RtssApp> Apps()
    {
        var l = new List<RtssApp>();
        if (!Connected) return l;
        try
        {
            for (uint i = 0; i < _appCount; i++)
            {
                long b = _appOff + (long)i * _appSize;
                if (U(b) == 0) continue;
                string name = Str(b + 4, 260);
                uint t0 = U(b + 268), t1 = U(b + 272), frames = U(b + 276), frameUs = U(b + 280);
                double fps = t1 > t0 && frames > 0 ? 1000.0 * frames / (t1 - t0) : 0;
                l.Add(new RtssApp(Path.GetFileNameWithoutExtension(name), (int)U(b), fps, frameUs / 1000.0));
            }
        }
        catch { Close(); }
        return l;
    }

    public bool Write(string text)
    {
        if (!Open()) return false;
        try
        {
            for (uint i = 1; i < _osdCount; i++) // slot 0 belongs to RTSS itself
            {
                long b = _osdOff + (long)i * _osdSize;
                var owner = Str(b, 256);
                if (owner != "" && owner != Owner) continue;
                if (owner == "") PutStr(b, 256, Owner);
                if (_ver >= 0x00020007 && _osdSize >= 256 + 256 + 4096) PutStr(b + 512, 4096, text);
                else PutStr(b + 256, 256, text);
                Bump();
                return true;
            }
        }
        catch { Close(); }
        return false;
    }

    public void Clear()
    {
        if (!Connected) return;
        try
        {
            for (uint i = 1; i < _osdCount; i++)
            {
                long b = _osdOff + (long)i * _osdSize;
                if (Str(b, 256) != Owner) continue;
                PutStr(b + 256, 256, ""); PutStr(b, 256, ""); Bump();
                return;
            }
        }
        catch { Close(); }
    }

    void Close() { _v?.Dispose(); _mmf?.Dispose(); _v = null; _mmf = null; }
    public void Dispose() { Clear(); Close(); }
}
