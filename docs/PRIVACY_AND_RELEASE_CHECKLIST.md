# Open-Source Privacy, Licensing & Release Checklist

Run `powershell -ExecutionPolicy Bypass -File .\scripts\check_oss_hygiene.ps1` before initializing a public Git repository or pushing commits.

## 1. Never Commit Private or Proprietary Artifacts
The repository `.gitignore` explicitly blocks:
- `verification/`, `WinG-App/` — local rollback builds, private test clips, regression outputs
- `HANDOFF-*.md`, `CHECKPOINT-*.md`, `SPEC.md` — personal developer logs containing local usernames and private paths
- `bin/`, `obj/`, `AppPackages/`, `BundleArtifacts/`, `Desktop/StereoCapture.exe` — compiled binaries & path-bearing build manifests
- `benchmark/.cache/`, `tools/.cache/` — temporary downloads and auto-compiled local helpers
- `*.mp4`, `*.wav`, `*.f32`, `*.rgb`, `*.raw`, `*.dat`, `*.pkl` — raw media captures
- `Engine/binaural_profile.json`, `Engine/hrtf/local_*.json`, `Engine/profiles/local_*.json` — local user-calibrated profiles

## 2. 100% MIT Default Acoustic Template
- The public repository ships **only** `Engine/hrtf/binaural_profile_analytical.json`, generated strictly from the MIT-licensed analytical Woodworth-Schlosberg + pinna-notch spherical-head model (`benchmark/hrtf_io.py`).
- End users who want personalized headset or spatial-audio templates generate their own local gitignored files via `tools/calibrate_binaural.py`.

## 3. Pre-Push Verification Checklist
- [ ] `powershell -ExecutionPolicy Bypass -File .\scripts\check_oss_hygiene.ps1` exits `0` with `0` errors and `0` warnings
- [ ] `Desktop\StereoCapture.exe --selftest` exits `0`
- [ ] `python -B Engine\fairy_core_engine.py --mode selftest` returns `"ok": true`
- [ ] `python -B Engine\fairy_core_engine.py --mode live --profile audio_only_generic --duration 1.0` returns `"requires_screen_capture": false`
