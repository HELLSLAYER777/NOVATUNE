using System.IO;
using System.Runtime.InteropServices;
namespace NovaTune;

// NVML (nvml.dll from the NVIDIA driver): VF offsets, power limit, fans, clock pin.
public sealed class NvmlApi : IDisposable
{
    public delegate int FInit();
    public delegate int FHandle(uint index, out IntPtr dev);
    public delegate int FRange(IntPtr dev, out int min, out int max);
    public delegate int FSetInt(IntPtr dev, int v);
    public delegate int FU2(IntPtr dev, out uint a, out uint b);
    public delegate int FU1(IntPtr dev, out uint a);
    public delegate int FSetU(IntPtr dev, uint v);
    public delegate int FFan(IntPtr dev, uint fan, uint v);
    public delegate int FDevFan(IntPtr dev, uint fan);
    public delegate int FLock(IntPtr dev, uint min, uint max);
    public delegate int FDev(IntPtr dev);
    public delegate int FGetInt(IntPtr dev, out int v);
    public delegate int FGetT(IntPtr dev, uint type, out uint v);
    public delegate int FSetThr(IntPtr dev, uint type, ref int temp);
    public delegate int FStrDev(IntPtr dev, IntPtr buf, uint len);
    public delegate int FStrSys(IntPtr buf, uint len);
    public delegate int FMemInfo(IntPtr dev, ref NvmlMemory m);
    public delegate int FUtil(IntPtr dev, ref NvmlUtil u);
    [StructLayout(LayoutKind.Sequential)] public struct NvmlMemory { public ulong Total, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] public struct NvmlUtil { public uint Gpu, Memory; }
    public delegate int FClockOffsets(IntPtr dev, ref ClockOffset info);

    // Layout of the driver's clock-offset request (24 bytes). Type 0 = graphics, 2 = memory; state 0 = the top performance state.
    [StructLayout(LayoutKind.Sequential)]
    public struct ClockOffset { public uint Version, Type, PState; public int OffsetMhz, MinMhz, MaxMhz; }
    public delegate int FFanOut(IntPtr dev, uint fan, out uint v);
    public delegate int FU64(IntPtr dev, out ulong v);

    IntPtr _lib, _dev;
    FRange? _gpcRange, _memRange; FSetInt? _setGpc, _setMem;
    FU2? _powerConstraints, _fanMinMax, _lockedNone; FU1? _powerDefault, _numFans; FSetU? _setPower;
    FU64? _throttle;
    FU1? _powerUsage, _powerLimit, _powerEnforced, _pcieGen, _pcieWidth, _pcieMaxGen, _pcieMaxWidth;
    FGetT? _temp, _clockInfo, _maxClock, _threshold, _pcieTp;
    FSetThr? _setThr; FStrDev? _name, _vbios, _uuid; FStrSys? _driverVer; FMemInfo? _memInfo; FUtil? _util; FGetInt? _pstate;
    FClockOffsets? _getOffsets, _setOffsets;
    FGetInt? _getGpcNow, _getMemNow;
    FFanOut? _getFan;
    FFan? _setFan, _policy; FDevFan? _defFan; FLock? _lock; FDev? _unlock;
    bool _fanManual;

    public string? Error { get; private set; }
    public bool Available => _dev != IntPtr.Zero;
    public int FanCount { get; private set; }
    public (int Min, int Max) FanRange { get; private set; } = (0, 100);

    T? Fn<T>(string n) where T : Delegate =>
        NativeLibrary.TryGetExport(_lib, n, out var p) ? Marshal.GetDelegateForFunctionPointer<T>(p) : null;

    public NvmlApi()
    {
        try
        {
            if (!NativeLibrary.TryLoad("nvml.dll", out _lib) && !NativeLibrary.TryLoad(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll"), out _lib))
            { Error = "nvml.dll not found"; return; }
            var init = Fn<FInit>("nvmlInit_v2"); var handle = Fn<FHandle>("nvmlDeviceGetHandleByIndex_v2");
            if (init is null || handle is null) { Error = "NVML entry points missing"; return; }
            int r = init(); if (r != 0) { Error = "nvmlInit failed: " + Err(r); return; }
            r = handle(0, out _dev); if (r != 0) { Error = "no NVML device: " + Err(r); _dev = IntPtr.Zero; return; }
            _gpcRange = Fn<FRange>("nvmlDeviceGetGpcClkMinMaxVfOffset"); _memRange = Fn<FRange>("nvmlDeviceGetMemClkMinMaxVfOffset");
            _setGpc = Fn<FSetInt>("nvmlDeviceSetGpcClkVfOffset"); _setMem = Fn<FSetInt>("nvmlDeviceSetMemClkVfOffset");
            _powerConstraints = Fn<FU2>("nvmlDeviceGetPowerManagementLimitConstraints");
            _powerDefault = Fn<FU1>("nvmlDeviceGetPowerManagementDefaultLimit"); _setPower = Fn<FSetU>("nvmlDeviceSetPowerManagementLimit");
            _numFans = Fn<FU1>("nvmlDeviceGetNumFans"); _fanMinMax = Fn<FU2>("nvmlDeviceGetMinMaxFanSpeed");
            _setFan = Fn<FFan>("nvmlDeviceSetFanSpeed_v2"); _policy = Fn<FFan>("nvmlDeviceSetFanControlPolicy");
            _defFan = Fn<FDevFan>("nvmlDeviceSetDefaultFanSpeed_v2");
            _powerUsage = Fn<FU1>("nvmlDeviceGetPowerUsage"); _powerLimit = Fn<FU1>("nvmlDeviceGetPowerManagementLimit"); _powerEnforced = Fn<FU1>("nvmlDeviceGetEnforcedPowerLimit");
            _pcieGen = Fn<FU1>("nvmlDeviceGetCurrPcieLinkGeneration"); _pcieWidth = Fn<FU1>("nvmlDeviceGetCurrPcieLinkWidth");
            _pcieMaxGen = Fn<FU1>("nvmlDeviceGetMaxPcieLinkGeneration"); _pcieMaxWidth = Fn<FU1>("nvmlDeviceGetMaxPcieLinkWidth");
            _temp = Fn<FGetT>("nvmlDeviceGetTemperature"); _clockInfo = Fn<FGetT>("nvmlDeviceGetClockInfo"); _maxClock = Fn<FGetT>("nvmlDeviceGetMaxClockInfo");
            _threshold = Fn<FGetT>("nvmlDeviceGetTemperatureThreshold"); _pcieTp = Fn<FGetT>("nvmlDeviceGetPcieThroughput");
            _setThr = Fn<FSetThr>("nvmlDeviceSetTemperatureThreshold");
            _name = Fn<FStrDev>("nvmlDeviceGetName"); _vbios = Fn<FStrDev>("nvmlDeviceGetVbiosVersion"); _uuid = Fn<FStrDev>("nvmlDeviceGetUUID");
            _driverVer = Fn<FStrSys>("nvmlSystemGetDriverVersion"); _memInfo = Fn<FMemInfo>("nvmlDeviceGetMemoryInfo");
            _util = Fn<FUtil>("nvmlDeviceGetUtilizationRates"); _pstate = Fn<FGetInt>("nvmlDeviceGetPerformanceState");
            _getOffsets = Fn<FClockOffsets>("nvmlDeviceGetClockOffsets"); _setOffsets = Fn<FClockOffsets>("nvmlDeviceSetClockOffsets");
            _getGpcNow = Fn<FGetInt>("nvmlDeviceGetGpcClkVfOffset"); _getMemNow = Fn<FGetInt>("nvmlDeviceGetMemClkVfOffset");
            _getFan = Fn<FFanOut>("nvmlDeviceGetFanSpeed_v2");
            _throttle = Fn<FU64>("nvmlDeviceGetCurrentClocksEventReasons") ?? Fn<FU64>("nvmlDeviceGetCurrentClocksThrottleReasons");
            _lock = Fn<FLock>("nvmlDeviceSetGpuLockedClocks"); _unlock = Fn<FDev>("nvmlDeviceResetGpuLockedClocks");
            if (_numFans is not null && _numFans(_dev, out var n) == 0) FanCount = (int)n;
            if (_fanMinMax is not null && _fanMinMax(_dev, out var a, out var b) == 0 && b > 0) FanRange = ((int)a, (int)b);
        }
        catch (Exception ex) { Error = ex.Message; _dev = IntPtr.Zero; }
    }

    static string Err(int r) => r switch
    {
        2 => "invalid argument", 3 => "not supported by this GPU/driver", 4 => "no permission (run as administrator)",
        15 => "not available", _ => $"NVML error {r}"
    };

    // Core offset in MHz. Memory offsets are shown in "display" MHz (NVML's wire value is twice that).
    const uint ClockOffsetVersion = 24u | (1u << 24); // structure size | (version 1 << 24)

    // Current driver interface (offsets per performance state). The older per-domain calls stay as a fallback.
    (int Min, int Max, int Now)? ReadOffset(uint type)
    {
        if (!Available || _getOffsets is null) return null;
        var i = new ClockOffset { Version = ClockOffsetVersion, Type = type, PState = 0 };
        return _getOffsets(_dev, ref i) == 0 ? (i.MinMhz, i.MaxMhz, i.OffsetMhz) : null;
    }

    string? WriteOffset(uint type, int wireMhz)
    {
        if (!Available || _setOffsets is null) return "not supported by this driver";
        var i = new ClockOffset { Version = ClockOffsetVersion, Type = type, PState = 0, OffsetMhz = wireMhz };
        return Ok(_setOffsets(_dev, ref i));
    }

    public (int Min, int Max)? CoreOffsetRange()
    {
        if (ReadOffset(0) is { } m) return (m.Min, m.Max);
        return Available && _gpcRange is not null && _gpcRange(_dev, out var a, out var b) == 0 ? (a, b) : null;
    }

    public (int Min, int Max)? MemOffsetRange()
    {
        if (ReadOffset(2) is { } m) return (m.Min / 2, m.Max / 2);
        return Available && _memRange is not null && _memRange(_dev, out var a, out var b) == 0 ? (a / 2, b / 2) : null;
    }

    // What the GPU reports right now, used to prove a write really took effect.
    public int? CoreOffsetNow() => ReadOffset(0) is { } m ? m.Now : Available && _getGpcNow is not null && _getGpcNow(_dev, out var v) == 0 ? v : null;
    public int? MemOffsetNowDisplay() => ReadOffset(2) is { } m ? m.Now / 2 : Available && _getMemNow is not null && _getMemNow(_dev, out var v) == 0 ? v / 2 : null;

    public string? SetCoreOffset(int mhz)
    {
        var e = WriteOffset(0, mhz);
        if (e is null) return null;
        return _setGpc is null ? e : Ok(_setGpc(_dev, mhz));
    }

    // The driver counts memory offsets in effective MHz, which is twice the value other tools display.
    public string? SetMemOffsetDisplay(int mhz)
    {
        var e = WriteOffset(2, mhz * 2);
        if (e is null) return null;
        return _setMem is null ? e : Ok(_setMem(_dev, mhz * 2));
    }

    static string? Ok(int r) => r == 0 ? null : Err(r);

    public (uint Min, uint Max, uint Def)? PowerLimitsMw()
    {
        if (!Available || _powerConstraints is null || _powerDefault is null) return null;
        if (_powerConstraints(_dev, out var lo, out var hi) != 0 || _powerDefault(_dev, out var def) != 0 || def == 0) return null;
        return (lo, hi, def);
    }

    public string? SetPowerPercent(double pct)
    {
        var l = PowerLimitsMw();
        if (l is null || _setPower is null) return "not supported by this driver";
        uint t = (uint)Math.Clamp(Math.Round(l.Value.Def * pct / 100.0), l.Value.Min, l.Value.Max);
        return Ok(_setPower(_dev, t));
    }

    // Manual fan speed on every fan (percent, clamped to what the card allows).
    public bool SetFan(int pct)
    {
        if (!Available || _setFan is null || FanCount == 0) return false;
        pct = Math.Clamp(pct, FanRange.Min, FanRange.Max);
        if (!_fanManual && _policy is not null)
        { for (uint f = 0; f < FanCount; f++) _policy(_dev, f, 1); _fanManual = true; }
        bool ok = true;
        for (uint f = 0; f < FanCount; f++) ok &= _setFan(_dev, f, (uint)pct) == 0;
        return ok;
    }

    public void FanAuto()
    {
        if (!Available || !_fanManual) return;
        for (uint f = 0; f < FanCount; f++) { _defFan?.Invoke(_dev, f); _policy?.Invoke(_dev, f, 0); }
        _fanManual = false;
    }

    public string? PinClock(uint mhz) => _lock is null || !Available ? "not supported by this driver" : Ok(_lock(_dev, mhz, mhz));
    public string? ReleasePin() => _unlock is null || !Available ? "not supported by this driver" : Ok(_unlock(_dev));
    // Current speed (%) of every fan control channel the driver exposes; -1 if a channel cannot be read.
    public int[] FanSpeeds()
    {
        var l = new List<int>();
        if (Available && _getFan is not null)
            for (uint f = 0; f < FanCount; f++) l.Add(_getFan(_dev, f, out var sp) == 0 ? (int)sp : -1);
        return l.ToArray();
    }

    // ---- readings and advanced controls ----
    uint? U(FU1? f) => Available && f is not null && f(_dev, out var v) == 0 ? v : null;
    uint? UT(FGetT? f, uint t) => Available && f is not null && f(_dev, t, out var v) == 0 ? v : null;
    public uint? PowerUsageMw() => U(_powerUsage);
    public uint? PowerLimitNowMw() => U(_powerLimit);
    public uint? PowerEnforcedMw() => U(_powerEnforced);
    public uint? PowerDefaultMw() => U(_powerDefault);
    public uint? TemperatureC() => UT(_temp, 0);
    public uint? Threshold(uint type) => UT(_threshold, type);   // 0 shutdown, 1 slowdown, 2 memory max, 3 GPU max, 4/5/6 target min/current/max
    public uint? ClockMhz(uint type) => UT(_clockInfo, type);    // 0 graphics, 1 SM, 2 memory, 3 video
    public uint? MaxClockMhz(uint type) => UT(_maxClock, type);
    public uint? PcieKBps(uint counter) => UT(_pcieTp, counter); // 0 transmit, 1 receive
    public uint? PcieGen() => U(_pcieGen);
    public uint? PcieWidth() => U(_pcieWidth);
    public uint? PcieMaxGen() => U(_pcieMaxGen);
    public uint? PcieMaxWidth() => U(_pcieMaxWidth);
    public int? PState() => Available && _pstate is not null && _pstate(_dev, out var p) == 0 ? p : null;

    public (ulong Total, ulong Free, ulong Used)? Memory()
    {
        if (!Available || _memInfo is null) return null;
        var m = new NvmlMemory();
        return _memInfo(_dev, ref m) == 0 ? (m.Total, m.Free, m.Used) : null;
    }

    public (uint Gpu, uint Mem)? Utilization()
    {
        if (!Available || _util is null) return null;
        var u = new NvmlUtil();
        return _util(_dev, ref u) == 0 ? (u.Gpu, u.Memory) : null;
    }

    string? ReadStr(Func<IntPtr, int> call)
    {
        var buf = Marshal.AllocHGlobal(128);
        try { for (int i = 0; i < 128; i++) Marshal.WriteByte(buf, i, 0); return call(buf) == 0 ? Marshal.PtrToStringAnsi(buf) : null; }
        finally { Marshal.FreeHGlobal(buf); }
    }
    public string? DeviceName() => Available && _name is not null ? ReadStr(b => _name(_dev, b, 128)) : null;
    public string? Vbios() => Available && _vbios is not null ? ReadStr(b => _vbios(_dev, b, 128)) : null;
    public string? Uuid() => Available && _uuid is not null ? ReadStr(b => _uuid(_dev, b, 128)) : null;
    public string? DriverVersion() => _driverVer is not null ? ReadStr(b => _driverVer(b, 128)) : null;

    // Power cap in watts, clamped to what the driver allows.
    public string? SetPowerWatts(double watts)
    {
        var l = PowerLimitsMw();
        if (l is null || _setPower is null) return "not supported by this driver";
        uint mw = (uint)Math.Clamp(Math.Round(watts * 1000), l.Value.Min, l.Value.Max);
        return Ok(_setPower(_dev, mw));
    }

    public string? SetThreshold(uint type, int temp) => !Available || _setThr is null ? "not supported by this driver" : Ok(_setThr(_dev, type, ref temp));
    public string? SetClockRange(uint minMhz, uint maxMhz) => !Available || _lock is null ? "not supported by this driver" : Ok(_lock(_dev, minMhz, maxMhz));
    public bool HasModernOffsets => ReadOffset(0) is not null;
    public bool HasLegacyOffsets => _setGpc is not null || _setMem is not null;

    public ulong? ThrottleReasons() => Available && _throttle is not null && _throttle(_dev, out var v) == 0 ? v : null;

    // Which limit is holding the GPU back: heat, the power limit, or nothing.
    public static (string Label, string Kind) Limiter(ulong? reasons)
    {
        if (reasons is not ulong r) return ("unknown", "unknown");
        if ((r & 0x60) != 0) return ("heat (thermal slowdown)", "thermal");
        if ((r & 0x80) != 0 || (r & 0x8) != 0) return ("hardware slowdown", "power");
        if ((r & 0x4) != 0) return ("power limit", "power");
        return ("none", "none");
    }

    public void Dispose() { try { FanAuto(); } catch { } }
}
