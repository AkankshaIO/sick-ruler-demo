# SICK Ruler roller demo — usage

Standalone tools for a **SICK Ruler3000-series** camera (e.g. Ruler3020 / 3120) with an Omron-style **HTL encoder** on a roller. No TwinCAT or plant PLC required.

| Script | What it does |
|--------|----------------|
| `run_live_view.ps1` | Live reflectance / range window, record passes, ROI, encoder or free-run |
| `run_roller_demo.ps1` | Three-pane demo: live · depth · across-belt profile (3 frames per rev) |
| `run_watch_encoder.ps1` | Prints encoder count, pulses/s, and A/B line levels |
| `run_watch_pin10.ps1` | Prints frame-trigger input (pin 10) HIGH/LOW |

---

## Prerequisites

1. **Windows x64** with **.NET Framework 4.x** (uses `csc.exe` under `Framework64\v4.0.30319`).
2. **SICK 3D Stream SDK** `3D_Stream_SDK-4.3.0.20661` as a **sibling** of this folder:

   ```text
   parent/
     3D_Stream_SDK-4.3.0.20661/
     sick_ruler_scripts/       ← these scripts (or sick-ruler-demo clone)
   ```

   Or set environment variable `SICK_3D_STREAM_SDK` to the SDK root (any location).
3. Laptop NIC on the camera subnet (link-local often `169.254.0.x`).
4. Close **Stream Setup** or any other app that holds the GigE camera — only one client at a time.

---

## PowerShell execution policy

If Windows blocks `.ps1` files:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
```

Or run a script once without changing policy:

```powershell
powershell -ExecutionPolicy Bypass -File .\run_live_view.ps1 169.254.0.82
```

`Scope Process` lasts for that PowerShell window only.

---

## Quick start

From this folder (after `cd` into it):

```powershell
# Live view
.\run_live_view.ps1 169.254.0.82

# Roller demo (encoder / A-only by default)
.\run_roller_demo.ps1 169.254.0.82

# Roller demo without encoder (fixed line rate; no UI label)
.\run_roller_demo.ps1 169.254.0.82 freerun

# Watch encoder pulses (A-only SingleChannel by default)
.\run_watch_encoder.ps1 169.254.0.82

# Watch encoder in A+B FourPhase mode
.\run_watch_encoder.ps1 169.254.0.82 ab

# Watch pin 10 (photoelectric / frame trigger)
.\run_watch_pin10.ps1 169.254.0.82
```

Replace the IP with your camera. Omit the IP only if the first discovered camera is the one you want (live view / roller); watch tools expect an IP or their built-in default.

Each `run_*.ps1` compiles the matching `.cs` into `bin\`, copies GenICam / GigE DLLs next to the exe, then starts it.

---

## Encoder notes (Omron HTL / Line24V)

- Factory camera default is often **RS-422**. These tools set **Line24V** on `EncoderAInput` / `EncoderBInput` for single-ended 24 V HTL.
- If **B stays LOW** and the count never moves in `ab` mode, use **A-only** (`EncoderMode=SingleChannel`, `EncoderOutputMode=Motion`). Live view has an **“A-only encoder”** checkbox; watch_encoder and roller_demo default to A-only.
- Typical roller bench: **1000 P/R**, circumference **228 mm** → **0.228 mm/count**, divider **1**.

---

## Tool details

### Live view (`run_live_view.ps1`)

- Press **Apply** after changing settings.
- **Encoder advances each row** — line rate ignored; tick **A-only encoder** if B is unwired.
- **Record (R)** — press once to start stacking, again to save under `bin\captures` (or the working directory captures folder).
- Optional photoelectric box uses **pin 10** to start/stop saving.

### Roller demo (`run_roller_demo.ps1`)

- Three panes update as the roller turns (or in `freerun` without shaft motion).
- Height **333** profiles ≈ one third of a **1000**-count revolution.
- CLI only for free-run: pass `freerun` / `free-run` / `noencoder` (any order with the IP). The UI does not label drive mode.
- **Stop motor** / **Run motor** halt and resume the Nucleo over ST-LINK via `pyocd` (`pip install pyocd`). Does not rewrite Nucleo flash. Keep the Mini-B cable plugged into the Nucleo ST-LINK port.

### Watch encoder (`run_watch_encoder.ps1`)

- Prints `count`, `pulses/s`, and A/B **HIGH/LOW**.
- Default **A-only**; pass `ab` for FourPhase (needs both channels switching).
- Ctrl+C to stop.

### Watch pin 10 (`run_watch_pin10.ps1`)

- Polls **FrameTriggerInput** line status and the frame-trigger counter.
- Useful to confirm a photoelectric or hand trigger on pin 10.
- Ctrl+C to stop.

---

## Troubleshooting

| Symptom | What to try |
|---------|-------------|
| `SDK assembly not found` | Put `3D_Stream_SDK-4.3.0.20661` next to this folder, or set `SICK_3D_STREAM_SDK`. |
| Connect / busy errors | Close Stream Setup and other GenICam apps. |
| Execution policy error | Use `-ExecutionPolicy Bypass` (see above). |
| Encoder count stuck at 0, A toggles, B always LOW | Use A-only / omit `ab`; check B wiring later. |
| Roller panes freeze waiting for motion | Turn the shaft, or restart with `freerun`. |
| Black range / no laser in ROI | Open full sensor / widen Region 1; raise laser / exposure. |
