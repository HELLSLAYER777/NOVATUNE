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
    public delegate int FFanOut(IntPtr dev, uint fan, out uint v);
    public delegate int FU64(IntPtr dev, out ulong v);

    IntPtr _lib, _dev;
    FRange? _gpcRange, _memRange; FSetInt? _setGpc, _setMem;
    FU2? _powerConstraints, _fanMinMax, _lockedNone; FU1? _powerDefault, _numFans; FSetU? _setPower;
    FU64? _throttle;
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
    public (int Min, int Max)? CoreOffsetRange() => Available && _gpcRange is not null && _gpcRange(_dev, out var a, out var b) == 0 ? (a, b) : null;
    public (int Min, int Max)? MemOffsetRange() => Available && _memRange is not null && _memRange(_dev, out var a, out var b) == 0 ? (a / 2, b / 2) : null;
    public string? SetCoreOffset(int mhz) => _setGpc is null ? "not supported by this driver" : Ok(_setGpc(_dev, mhz));
    public string? SetMemOffsetDisplay(int mhz) => _setMem is null ? "not supported by this driver" : Ok(_setMem(_dev, mhz * 2));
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
