# Fairy.StereoDirection

[![License](https://img.shields.io/badge/license-MIT%20%2B%20MS%20Sample-blue)](LICENSE) [![Language](https://img.shields.io/badge/language-C%23-512BD4)](https://github.com/t17848384-cell/FairyStereoDirection) [![Last commit](https://img.shields.io/github/last-commit/t17848384-cell/FairyStereoDirection)](https://github.com/t17848384-cell/FairyStereoDirection/commits) [![Website](https://img.shields.io/badge/website-yizhiqianxingzhe.me-38d6f5)](https://yizhiqianxingzhe.me)

![Illustration of a ring highlighting a source 55° right of center.](docs/direction.svg)

[Try the stereo panning demo](https://yizhiqianxingzhe.me/#demo) · [Inspect the benchmark](benchmark/README.md)

The demo lets you place a sound by hand. The Windows widget estimates direction from system audio.

**Non-invasive, read-only 360° spatial sound-field visualization engine for Windows accessibility.**

[English](README.md) | [简体中文](README.zh-CN.md)

Fairy.StereoDirection translates stereo and binaural system audio into a low-cognitive-load, peripheral-vision 360° directional ring hosted inside the native Windows `Win+G` overlay framework (Xbox Game Bar widget API). It is designed for **single-sided deafness (SSD)**, **hard-of-hearing users**, spatial-audio researchers, and anyone working or watching media in **muted or speaker-only** environments.

> **Read-Only Architecture & Privacy Boundary**
> - **Zero memory reading, zero DLL injection, zero API hooking.** Audio is read exclusively via standard Windows `WASAPI` loopback; the default `audio_only_generic` profile performs **zero screen capture** (`0` GDI calls); optional visual heading plugins use read-only `GDI BitBlt` capture only when explicitly enabled.
> - **100% MIT open-source templates.** This repository ships exclusively with a clean analytical Woodworth-Schlosberg + pinna-notch binaural profile (`Engine/hrtf/binaural_profile_analytical.json`) and never distributes proprietary or private audio assets.

---

## Key Capabilities

- **Real-Time Multi-Source Decomposition (`Desktop/Dsp/`)**: Zero-allocation 512-point STFT-DUET separator tracks up to **4 simultaneous directional sound sources** at 30 Hz, with high-sample-rate (44.1–192 kHz) support, centered burst suppression, and discrete 5.1/7.1 Gerzon bearing fallback.
- **Lock-Free 8 KB Seqlock Shared Memory (`Shared/StereoIpcProtocol.cs`, `Engine/ipc_shm.py`)**: Zero-disk-polling IPC connecting the C# WASAPI loopback process, Python spatial fusion engine, and UWP directional ring overlay.
- **Stationary & Moving 360° Front/Back Disambiguation (`Engine/`)**:
  - **28-band binaural CASA Glimpse likelihood** (`Engine/binaural.py`) resolves front vs. back even when the listener is completely stationary, guarded by a zero-IPD null-hypothesis gate so plain amplitude-panned stereo never triggers false 360° locks.
  - **72-bin world-frame circular Bayesian tracker** (`Engine/fusion/circular_tracker.py`) fuses binaural cues, spherical kinematics (`Engine/fusion/kinematics.py`), and periodic-pulse harmonic tracking (`Engine/pulse_bearing.py`).
- **Pluggable `YawProvider` & Scene Profiles (`Engine/providers/`, `Engine/profiles/`)**:
  - `audio_only_generic` (**Default**): **Zero screen capture** (`0` GDI calls). Runs pure-audio binaural 360° visualization across any Windows desktop application, video, conference, or VR/spatial media stream.
  - `visual_compass_overlay`: Optional read-only visual orientation plugin using overlay-immune log-polar FFT + 2D phase correlation (`Engine/vision/minimap_tracker.py`) with configurable ROI geometry.
- **Accessibility-First Hollow Ring UI (`RadarOverlayView.cs`, `StereoPage.cs`)**:
  - Pure-360° directional chevrons + dual rear-alert wings (redundant shape + color encoding), 25%–95% single-layer opacity slider, and **3 built-in accessible color themes**:
    1. **Classic Red** (`经典红`)
    2. **Colorblind-Safe Blue / Orange** (`色盲蓝橙`, Okabe-Ito / Paul Tol CVD-safe)
    3. **WCAG High Contrast** (`高对比`, cyan/yellow with dark contrast halo)

---

## Architecture

```mermaid
flowchart LR
    A["Windows Audio Endpoint<br/>(Read-Only WASAPI Loopback)"] --> B["Desktop/StereoCapture.exe<br/>(C# 512-pt STFT-DUET, 4 Tracks)"]
    B -->|"Slots 1 & 3 (8 KB Seqlock SHM)"| C["Engine/fairy_core_engine.py<br/>(Profile Loader + MultiTrack Fusion)"]
    P["Engine/providers/<br/>audio_only (default) OR visual_compass"] -->|"YawSample (CW deg, epoch)"| C
    C -->|"28-band CASA Glimpse<br/>72-bin Circular Bayes<br/>Spherical Kinematics"| D["Slots 2 & 4<br/>(Per-Track 360° Bearings)"]
    D --> E["Windows Win+G UWP Overlay<br/>(Hollow Accessible 360° Ring)"]
    E -->|"Slot 0 Lease + Toggle"| B
```

---

## Quick Start (Developer Build)

### Prerequisites
- Windows 10/11 (x64, Developer Mode enabled for local sideloading)
- Visual Studio 2022/2026 with **Universal Windows Platform development** workload & Windows SDK (`10.0.26100.0`)
- Python 3.10+ with `numpy` and `Pillow` (`pip install numpy pillow`)

### 1. One-Command Environment Check, Build & Install
```powershell
# Preflight check (auto-discovers MSBuild, Windows SDK, .NET csc, Python 3.10+ / numpy / pillow)
powershell -ExecutionPolicy Bypass -File .\scripts\install_dev.ps1 -CheckOnly

# Build, SHA-256 verify, self-test, and register in Windows Win+G overlay (pure-audio default)
powershell -ExecutionPolicy Bypass -File .\scripts\install_dev.ps1 -Profile audio_only_generic
```

**Upgrading to v1.4.3.1** — Stop the session and close the widget before upgrading. Keep the registered app folder in place. The installer stages each build in a new folder and checks that the old UI and worker have stopped. Use `-BuildOnly` to verify a build without registering it. See [session recovery and tests](ReleaseTools/README.md).

### 2. Calibrate for Your Own Headset / Spatial Audio (10–12 Seconds, 100% Local)
Personalized binaural calibration increases stationary 360° coverage by **3.4×** (`13.9% → 47.6%`, `97.8%` accuracy, `1.0°` median error on unseen human CIPIC ears) without uploading any audio:
```powershell
# Option A (Recommended): 12-second continuous 360° orbit live WASAPI loopback capture
python -B .\tools\calibrate_binaural.py --live-orbit --name my_headset

# Option B: Interactive 3-angle live WASAPI capture (+45°, +90°, +135° + optional L/R balance)
python -B .\tools\calibrate_binaural.py --live --name my_headset

# Option C: Calibrate from local stereo WAV clips or a public CIPIC subject
python -B .\tools\calibrate_binaural.py --name my_headset --clip 45:front_r.wav --clip 90:right.wav --clip 135:back_r.wav
python -B .\tools\calibrate_binaural.py --name cipic017 --from-cipic 017
```
Generated `Engine/hrtf/local_*.json` and `Engine/profiles/local_*.json` files are automatically excluded by `.gitignore`.

### 3. Run Pure-Audio Probe & Built-In Self-Tests
```powershell
.\Desktop\StereoCapture.exe --selftest
python -B .\Engine\fairy_core_engine.py --mode selftest
python -B .\Engine\fairy_core_engine.py --list-profiles
python -B .\Engine\fairy_core_engine.py --mode live --profile audio_only_generic --duration 2.0
```

### 4. Run Reproducible Open Benchmark (CIPIC HRTF or Offline MIT Synthetic)
```powershell
# Option A: Real human UC Davis CIPIC HRTF (12 subjects: 6 train / 6 strictly unseen)
python -B .\benchmark\run_benchmark.py --download-cipic
python -B .\benchmark\plot_results.py

# Option B: 100% offline zero-download mode (MIT analytical Woodworth + pinna HRTF)
python -B .\benchmark\run_benchmark.py --synthetic-only
```

### 5. Pre-Push Privacy & Cleanliness Check
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\check_oss_hygiene.ps1
```

---

## Reproducible Open Benchmark Results (`benchmark/`)

All plots and metrics below are generated directly from the **production C# STFT-DUET DSP (`Desktop/Dsp/*.cs`)** and **production Python fusion/vision engine (`Engine/`)** on the public **UC Davis CIPIC Real Human HRTF database** (6 training subjects `003–012` vs. 6 strictly unseen held-out human subjects `015–021`), with zero proprietary media assets. See [`benchmark/README.md`](benchmark/README.md) and [`benchmark/results/summary.json`](benchmark/results/summary.json).

### 1. Single-Source Broadband Panning vs. STFT-DUET + CASA Glimpse 360°
![Single vs Multi-Source 360 Decomposition](benchmark/results/fig1_single_vs_multisource.png)

### 2. Cross-Subject Generalization, Noise Sweep & Zero-False-Trigger Controls
![CIPIC 360 Generalization, SNR Sweep & Negative Controls](benchmark/results/fig2_cipic_360_and_snr.png)

### 3. Visual Overlay Immunity & Real-Time Processing Latency
![Overlay-Immune Visual Tracking & Real-Time Latency](benchmark/results/fig3_overlay_and_latency.png)

| Open CIPIC Benchmark Suite (12 Real Human Subjects) | Measured Result (`v1.4.3.0`) | Notes |
|---|---|---|
| **Dual opposite-hemisphere concurrent impulses** (`-45°` Front + `+135°` Rear, `0°` turn) | Baseline collapses **`90.0%`** → Fairy **`57/57 (100.0%)`**, med `5.0°` | Pure-audio `audio_only_generic` |
| **Dual rear sources** (`-135°` & `+135°`, `0°` turn) | Baseline collapses **`90.2%`** → Fairy **`51/51 (100.0%)`**, med `5.0°` | Pure-audio `audio_only_generic` |
| **6 strictly unseen humans — stationary (`0°`, population profile)** | `13.9%` cov · **`246/266 (92.48%)`** · med `4.5°` | Strictly abstains on mismatched pinnae |
| **6 strictly unseen humans — stationary (`0°`, personalized 28-band calib.)** | **`47.6%` cov (3.4×)** · **`894/914 (97.81%)`** · med **`1.0°`** | Demonstrates value of local headset calibration |
| **6 strictly unseen humans — `+22°` head glance (cross-modal fusion)** | **`35.2%` cov (2.5×)** · **`629/659 (95.45%)`** · med `7.0°` | Kinematics rescues cross-subject HRTF mismatch |
| **Diffuse pink noise sweep** (Clean / `+12` / `+6` / `+3` / `0 dB`) | **`172/172 (100.0%)`** across all 5 SNRs | Graceful abstention under heavy noise |
| **6-way perturbation matrix** (`44.1 / 48 / 96 kHz`, L↔R mirror, `±1 dB`) | **`362/362 (100.0%)`** · exact mirror symmetry | Zero hemisphere flips |
| **Strict negative controls** (mono / zero-IPD stereo / centered burst / non-compass UI) | **`0/90`** · **`0/125`** · **`0/90`** · **`0/60`** | **`0.00%`** false triggers |
| **Heavy concentric ring overlay tracking** (`MapRotationTracker` vs `OverlayImmuneTracker`) | `11.2%` lock (`41.9°`) → **`100.0%` lock (`0.23°` med)** | Procedural floorplan + white/color rings |
| **Real-time processing latency** (`30 Hz` budget = `33.3 ms`) | Pure-Audio **`0.53 ms` p50** (`0.79 ms` p95) · Visual+Audio **`2.59 ms` p50** (`3.05 ms` p95) | C# DSP `0.10 ms` + Py Fusion `0.43 ms` + Visual `2.06 ms` |

### Known Limitations (Transparent by Design)
- **HRTF Individuality**: Stationary binaural front/back matching relies on how closely the loaded HRTF template matches your headset and spatializer (Windows Sonic, Dolby Atmos, DTS:X, etc.). Use `tools/calibrate_binaural.py` for a 10–12 second local calibration to maximize coverage.
- **Tightly Overlapping Static Dual Sources**: To preserve 0-error robustness across brief silence gaps (`>= 60 ms` re-confirmation guard), simultaneous same-frame dual 360° output remains conservative when two stationary sources overlap continuously in both time and frequency.
- **Developer Sideloading**: Windows `Win+G` UWP overlay widgets currently require Windows Developer Mode sideloading and a local Python 3.10+ (`numpy`, `Pillow`) runtime.

---

## Roadmap

- **Milestone 1 (Completed)**: Decoupled `YawProvider` plugin architecture (`audio_only` + `visual_compass_overlay`), JSON scene profiles, 3 WCAG/colorblind-safe ring themes, privacy/hygiene scanner, bilingual docs.
- **Milestone 2 (Completed)**: Public reproducible 5-suite `benchmark/` harness running production C# DSP + Python Engine on 12 real human UC Davis CIPIC subjects (plus zero-download MIT analytical HRTF mode), 100% MIT default template (`Engine/hrtf/binaural_profile_analytical.json`), and visual benchmark reports.
- **Milestone 3 (Completed)**: Interactive local binaural calibration wizard (`tools/calibrate_binaural.py` + standalone WASAPI `tools/LoopbackCapture.cs`), universal auto-discovering developer installer (`scripts/install_dev.ps1`), and `CONTRIBUTING.md`.

---

## Contributing & License

Contributions are welcome — see [`CONTRIBUTING.md`](CONTRIBUTING.md).
MIT License — see [`LICENSE`](LICENSE) and [`LICENSE-Microsoft-Sample.txt`](LICENSE-Microsoft-Sample.txt).
