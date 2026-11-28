<p align="center"><img src="Assets/logo-1024.png" width="160" alt="NovaTune logo"></p>

# NovaTune

An open-source GPU tuning, cooling and monitoring tool for NVIDIA cards, built to go beyond MSI Afterburner.

## 1. What MSI Afterburner does

**Tuning:** core and memory clock offsets, core voltage (where allowed), a voltage/frequency curve editor, power and temperature limits, the OC Scanner (RTX 20 series and newer), manual or curve-based fan control, multi-GPU support.

**Monitoring:** live graphs (temperature, usage, clocks, voltage, fans, VRAM, power, framerate, frame time), logging to file, an in-game on-screen display through RivaTuner Statistics Server (RTSS), benchmark recording.

**Profiles and extras:** 5 profile slots with hotkeys, apply at startup, per-application profiles, screenshot and video capture, skins, a remote server for the phone app.

## 2. What NovaTune does

| Area | Features |
|---|---|
| **Overview** | A dashboard you build yourself: 16 values available as round gauges and as 5-minute graphs (GPU temperature, load, power, core and memory clock, VRAM, fan, voltage; CPU load and temperature; RAM; FPS and frame time from RTSS) plus three calculated analytics: **efficiency (MHz per watt)**, **performance per watt** and **thermal headroom**. Each graph shows its minimum, average and maximum. A live **limiter** badge tells you whether the power limit, heat or nothing is holding the GPU back. |
| **Telemetry** | Everything the driver reports in one table: clocks and maximums, board power and limits, performance state, utilization, temperatures (GPU, hotspot, memory junction, CPU), **every boost-limit reason**, VRAM, PCIe link and traffic, GPU name, driver, VBIOS and UUID. |
| **Advanced** | **Power cap in watts**, **temperature target**, **clock range and boost lock**, power-reading correction for shunt-modded cards, **5 profile slots** with a choice of startup profile and apply-then-exit, **editable global hotkeys**, **re-apply after sleep**, interface size, always on top, compact dashboard, copy summary, **self-test** and debug report. |
| **Analytics** | Session statistics table (now, min, average, max for every value), CSV report export, and plain-language **insights** ("the power limit held the GPU back for 40% of the time, raise the power target or undervolt"). |
| **Tuning** | One page for clocks, power and the voltage/frequency curve. Core and memory offsets and the power target as sliders **and typed boxes**, limited to what your driver allows. The core slider shifts the whole curve. The curve editor has **zoom (wheel), pan (right-drag), region selection, multi-point moves, undo/redo, fit**, a floating clock-speed note, **drop-tail or match-tail flatten**, quick undervolt by voltage and MHz, a typed point offset, voltage lock, **clock cap**, clock pin, live operating-point marker and a read-back check after applying. If the driver refuses a setting NovaTune tries NVAPI directly. **Quick profiles** (Eco, Balanced, Performance). |
| **Cooling & Safety** | Fan curve editor (drag points or use the arrow keys, double-click to add up to 8, right-click to remove) following the **GPU temperature, the hotspot, or both**, a **fixed fan speed** mode, hysteresis, a 0% point that hands the fans back to the card, live per-channel speeds, built-in presets and your own saved presets. **Safety watchdog:** forces fans to 100% above one temperature and removes the overclock above another. |
| **Games** | Running-program picker (RTSS-hooked games marked), per-game profiles with tuning, fan curve, undervolt and OSD on/off; auto-switch when a game starts and restore when it closes. |
| **OSD** | On-screen display through RTSS with **18 readings** (frame rate and statistics, frame time, temperatures including hotspot, load, power against the limit, clocks, VRAM, fan, what is limiting the GPU, CPU, RAM, active profile, boost lock), **reorderable**, one line or many, **Minimal/Standard/Full layouts and copy/paste sharing**. |
| **Sensors** | Searchable table of every sensor. |
| **Settings** | **Minimize to tray**, close-to-tray, start minimized, **start with Windows** (administrator, no prompt), **apply a startup profile** with a crash guard, CSV logging, save/load profile, **sensor driver** status. |

Every slider, switch and button has a short explanation underneath it and a tooltip. The interface is animated throughout: gauges sweep, graphs glide and pulse, cards rise into place and lift on hover, toggles slide, and pages fade in.

Sensors, drivers and the game scan run on a background thread, so the interface stays smooth.

## Command line

`NovaTune.exe --status` prints the GPU state as JSON. `--core N`, `--mem N`, `--power-pct N`, `--power-watts N` and `--reset` change settings without opening the window. `--read-only` opens the app (or runs a command) without allowing any change, and `--minimized` starts hidden in the tray. From PowerShell, pipe the output through `Out-Host` to see it.

## 3. Roadmap

1. AMD support
2. OSD styling (colours, size, position) and 1% / 0.1% lows
3. Several profile slots with hotkeys
4. Guided, stability-tested undervolt search

## Limits to know

- NovaTune does not edit voltage limits, BIOS values or the GPU's thermal inputs, and it does not read per-pin connector power. Those need undocumented interfaces or extra hardware.
- Telemetry, the temperature target, the power cap and the clock range come from the driver's own interface. Anything a particular GPU or driver does not support shows as n/a or is refused with a message.
- Changing GPU clocks, power or voltage can crash the system or damage hardware. Use at your own risk and change things in small steps.
- The V/F curve uses private driver calls. After every apply NovaTune reads the curve back and reports how many points the driver really accepted. NovaTune has not been verified on every GPU generation.
- CPU temperature needs the free, signed **PawnIO** driver (Settings shows whether it is installed). Without it the CPU temperature cannot be read.
- The OSD writes into RTSS, so RivaTuner Statistics Server must be running and hooked into the game. FPS comes from RTSS counters and is best-effort.
- The watchdog, game switching and fan curve only run while NovaTune is open. Hiding it to the tray keeps them running; closing it for real does not.
- The app must run as administrator (the manifest requests it).

## Build

Push to GitHub: the Actions workflow publishes a self-contained win-x64 folder as the `NovaTune-win-x64` artifact. Download it, extract the **whole folder**, and run `NovaTune.exe`.
Locally: `dotnet publish -c Release -r win-x64 --self-contained -o out`

If the app fails to start, an error box appears and the details are saved to `Documents\novatune-crash.log`.
