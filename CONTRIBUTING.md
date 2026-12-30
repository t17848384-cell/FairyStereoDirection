# Contributing to Fairy.StereoDirection

Contributions from accessibility advocates, hard-of-hearing / single-sided-deafness (SSD) users, audio DSP engineers, and Windows developers are warmly welcome!

## Core Engineering Principles

1. **Strictly Read-Only Boundary**: Never introduce memory reading, DLL injection, graphics hooks, or kernel drivers. All audio must come from standard OS `WASAPI` loopback, optional visual orientation tracking must use read-only screen capture, and UI must stay inside official OS overlay hosts.
2. **Abstain Over Hallucinate**: In spatial accessibility, a wrong front/back flip is far worse than briefly abstaining. Every new localization or multi-source feature must maintain **0% false 360° triggers** on mono audio, zero-IPD amplitude panning, and non-target desktop frames.
3. **100% Open / Clean Assets**: Never commit proprietary media recordings, copyrighted audio extracts, or private screenshots. Use the open CIPIC/synthetic harness in `benchmark/` and the 100% MIT analytical template in `Engine/hrtf/binaural_profile_analytical.json`.

## High-Impact Ways to Contribute

- **Accessibility UX Feedback**: Report contrast, colorblind legibility (protanopia / deuteranopia / tritanopia), cognitive load, or peripheral-vision ergonomics issues.
- **New `YawProvider` Plugins (`Engine/providers/`)**: Implement `YawProvider` (`step()`, `stats()`, `close()`) for open heading sources (e.g., head-tracking IMU / OpenTrack UDP bridge, accessibility head/eye trackers, or circular compass layouts).
- **Scene Profiles (`Engine/profiles/`)**: Submit clean JSON profiles with non-copyrighted normalized geometry parameters.
- **Public HRTF / SOFA Loaders (`benchmark/hrtf_io.py`)**: Add support for SADIE II, HUTUBS, or standard `.sofa` files.

## Required Checks Before Opening a Pull Request

```powershell
# 1. C# DSP & multi-source self-tests
.\Desktop\StereoCapture.exe --selftest

# 2. Python engine, profile loader & audio-only provider self-tests
python -B .\Engine\fairy_core_engine.py --mode selftest

# 3. Open benchmark regression (offline zero-download or CIPIC)
python -B .\benchmark\run_benchmark.py --synthetic-only

# 4. Privacy & cleanliness audit (must report 0 blocking errors)
powershell -ExecutionPolicy Bypass -File .\scripts\check_oss_hygiene.ps1
```
