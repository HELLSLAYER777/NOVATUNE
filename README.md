<p align="center"><img src="Assets/logo-1024.png" width="160" alt="NovaTune logo"></p>

# NovaTune

An open-source GPU/PC tuning and monitoring tool, built to go beyond MSI Afterburner.

## 1. What MSI Afterburner does

**Tuning**
- Core clock and memory clock offsets
- Core voltage control (where the card allows it)
- Voltage/frequency curve editor (Ctrl+F)
- Power limit and temperature limit (with priority between them)
- OC Scanner: automatic overclock and stability scan (RTX 20 series and newer)
- Fan control: manual, or a custom temperature-to-speed curve
- Multi-GPU support, with optional synchronized settings

**Monitoring**
- Live graphs: GPU/CPU temperature, usage, clocks, voltages, fan RPM, VRAM, RAM, power, framerate, frametime
- Logging of monitoring data to file
- On-screen display (OSD) in games, through RivaTuner Statistics Server (RTSS)
- Framerate cap and benchmark recording (min / avg / max, 1% lows)

**Profiles & extras**
- 5 profile slots, with hotkeys
- Apply settings at Windows startup
- Per-application profiles (through RTSS)
- Screenshot and video capture
- Skins / UI themes
- Kombustor stress test (separate download)
- Remote server for the Afterburner Android/iOS app

## 2. What NovaTune has now

The interface has eight pages: **Overview** (four live gauges and four 5-minute charts), **Tuning**, **V/F Curve**, **Cooling & Safety**, **Games**, **OSD**, **Sensors** (searchable) and **Settings**. Gauges and charts are drawn in code, so there is no charting dependency.


| Feature | Status |
|---|---|
| CPU/GPU/RAM/storage sensors (temps, load, clocks, power, fans) | Working (LibreHardwareMonitor) |
| Fan curve editor: drag points, add/remove (up to 8), hysteresis, built-in presets (Silent, Balanced, Performance, Aggressive, Max) and your own saved presets | Working |
| Manual fan control | In `SensorService.SetFan` (no UI slider yet) |
| Power limit (NVIDIA) | Working (via `nvidia-smi -pl`) |
| Clock lock min/max (NVIDIA) | Working (via `nvidia-smi -lgc`) |
| Core and memory clock offsets (NVIDIA) | NVAPI, P-State 2.0 deltas on P0, clamped to driver limits |
| Power target in % (NVIDIA) | NVAPI power policies, clamped to driver limits |
| Show driver limits / current deltas | Working |
| Live graphs (temperature, load, power, last 5 minutes) | Working |
| Safety watchdog (fans 100% above one limit, overclock reset above another) | Working |
| Per-game profiles with a process picker (running programs, RTSS-hooked games marked), saved-games table, per-game OSD on/off and per-game undervolt | Working |
| V/F curve editor (drag points, flatten above a voltage, quick undervolt, offset all, voltage lock, live voltage marker) | Experimental, see limits |
| RTSS on-screen display (FPS, frame time, GPU temp/load/power/clock, VRAM, CPU load/temp), single-line or multi-line | Working if RTSS is running |
| Energy counter and cost (kWh from logged GPU watts, price per kWh) | Working |
| Phone dashboard (read-only web page on your network, port 8765) | Working |
| CSV logging | Working |
| Profile save/load (JSON) | Working (single slot) |
| Fans returned to automatic on exit | Working |

## 3. Roadmap: where NovaTune can beat Afterburner

1. **AMD** support via ADLX
2. **Safe auto-undervolt tuner**: step the voltage down, run a stability test, and roll back automatically on a crash or driver reset
3. **Per-process GPU/VRAM usage**
4. **OSD styling** (colours, size, position tags) and 1% / 0.1% lows from RTSS
5. **Benchmark mode** with frametime stats and 1% lows
6. **Alerts** beyond the watchdog (fan failure, notifications to the phone)
7. Several profile slots with hotkeys, and apply-at-startup

## Limits to know

- **V/F curve:** uses private NVAPI calls laid out like the Green Curve project (credit in `THIRD-PARTY-NOTICES.md`), which is validated on Pascal to Blackwell. NovaTune's port of that sequence has not been run on real hardware by its author. After every apply it reads the curve back and reports how many points really changed. Clock offsets, power, fans and the clock pin go through NVML.
- **RTSS OSD:** NovaTune writes into RTSS's shared memory, so RivaTuner Statistics Server must be running and hooked into the game. The OSD text is plain; RTSS styling tags are not used yet. FPS is read from RTSS's per-app counters and is best-effort.

- Settings that change GPU voltage or clocks can crash the system or damage hardware. Use at your own risk and test in small steps.
- Offsets and the power target use NVAPI functions marked private/undocumented by NvAPIWrapper. Some cards and drivers refuse them (the error text is shown). The driver's reported memory delta may be half the effective clock shown in Afterburner, so start with small values and read them back with *Show driver limits*.
- The in-game OSD is hard: Afterburner uses RTSS to hook the graphics API. NovaTune should reuse RTSS rather than reinvent it.
- The app must run as administrator (the manifest requests it).
- The phone dashboard is read-only but unencrypted (HTTP). Anyone on your network with the URL (it contains a random token) can see it. Windows Firewall may ask you to allow the app. Use it on a trusted network only.
- The watchdog and per-game profiles run only while NovaTune is open. If the app is closed or crashes, nothing protects the card.
- Per-game profiles apply their overclock automatically when the game starts, so test each saved profile for stability first.

## Build

Push to GitHub: the Actions workflow publishes a self-contained win-x64 folder as the `NovaTune-win-x64` artifact.
Download it, extract the **whole folder** (the exe needs the DLLs next to it), and run `NovaTune.exe` (it asks for administrator rights).
Locally: `dotnet publish -c Release -r win-x64 --self-contained -o out`

If the app fails to start, an error box appears and the details are saved to `Documents\novatune-crash.log`.
