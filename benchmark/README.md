# Reproducible Open Benchmark Suite (`benchmark/`)

This directory contains a fully self-contained, legally clean evaluation harness that exercises the **exact production C# DSP (`Desktop/Dsp/*.cs`)** and **production Python fusion/vision engine (`Engine/`)** with zero proprietary media assets.

## Quick Run

### Option A — Real Human CIPIC HRTF (12 Subjects: 6 Train / 6 Strictly Unseen Held-Out)
```powershell
# Downloads 12 public UC Davis CIPIC HRIR files into gitignored benchmark/.cache/cipic/
python -B benchmark/run_benchmark.py --download-cipic
python -B benchmark/plot_results.py
```

### Option B — Strictly Offline Zero-Download Mode (Built-In MIT Analytical HRTF)
```powershell
python -B benchmark/run_benchmark.py --synthetic-only
python -B benchmark/plot_results.py
```

### Build a Local 28-Band Calibration Profile Only
```powershell
python -B benchmark/build_cipic_profile.py --mode cipic --out Engine/hrtf/local_cipic_profile.json
```

## What Is Measured (5 Suites)

1. **Single-Source Broadband Panning vs. STFT-DUET + CASA Glimpse 360°**: Dual simultaneous opposite-hemisphere broadband impulsive and continuous sources (`0 dB`, `-6 dB`, dual-rear), comparing naive broadband panning collapse against multi-source 360° disambiguation in zero-turn `audio_only_generic` mode.
2. **360° Azimuth & Cross-Subject Generalization**: 16 azimuths across 6 strictly unseen human CIPIC subjects (`015, 017, 018, 019, 020, 021`), contrasting:
   - Unseen human, stationary (`0°` turn) with population profile trained on subjects `003..012`
   - Personalized calibration, stationary (`0°` turn)
   - Unseen human with a natural `22°` head glance (cross-modal kinematic + circular Bayesian fusion)
3. **Diffuse Noise SNR Sweep & Perturbation Matrix**: Clean down to `0 dB` decorrelated pink noise, plus `44.1 / 48 / 96 kHz`, L↔R mirror symmetry, and `±1 dB` static channel gain offset.
4. **Strict Negative Controls**: Mono-folded audio, zero-IPD pure amplitude-panned stereo (`+3..+15 dB`), centered broadband impulsive bursts, and 60 synthetic non-compass UI/desktop frames (target: `0%` false triggers).
5. **Overlay-Immune Visual Rotation Tracking & End-to-End Processing Latency**: Procedural rotating circular dial under bright concentric ring distractors (`MapRotationTracker` vs `OverlayImmuneTracker`) plus microsecond-instrumented C# DSP and Python engine latency vs. the `33.3 ms` (30 Hz) frame budget.

## Attribution & Data Hygiene
- **UC Davis CIPIC HRTF Database**: Copyright (c) 2001 The Regents of the University of California. All Rights Reserved. Raw `.mat` files are downloaded locally into `benchmark/.cache/cipic/` (excluded by `.gitignore`) and are never redistributed in this repository.
- Compiled `benchmark/.cache/dsp_replay.exe` and temporary profiles are also gitignored; only source scripts, `results/summary.json`, and rendered `results/*.png` figures are tracked.
