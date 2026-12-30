# Scene Profiles (`Engine/profiles/`)

Profiles decouple the core spatial-audio and circular Bayesian fusion engine from any specific desktop environment or visual layout.

## Built-in Profiles

| Profile ID | Yaw Provider | Screen Capture | Use Case |
|---|---|---|---|
| `audio_only_generic` **(Default)** | `audio_only` | **None** (`0` GDI calls) | Universal accessibility mode for any desktop app, video, conference, or spatial audio stream |
| `visual_compass_overlay` | `circular_minimap` | Read-only GDI crop | Optional visual orientation mode for circular rotating compass / map dials (adds spherical kinematics + periodic-pulse fusion) |

## Selecting a Profile

Precedence order (highest first):
1. CLI flag: `python -B Engine/fairy_core_engine.py --mode live --profile audio_only_generic`
2. Environment variable: `FAIRY_STEREO_PROFILE=audio_only_generic`
3. Base config field: `"active_profile"` in `Engine/config.json`

List available profiles:
```powershell
python -B Engine/fairy_core_engine.py --list-profiles
```

## Creating a Custom Local Profile

Run `python -B tools/calibrate_binaural.py --live-orbit --name my_headset` or save custom JSON files as `Engine/profiles/local_<name>.json` (ignored by `.gitignore`). You can override:
- `yaw_provider.type`: `"audio_only"` or `"circular_minimap"`
- `audio.binaural_profile_path`: relative or absolute path to a 28-band binaural template JSON (defaults to the 100% MIT `hrtf/binaural_profile_analytical.json`)
- `audio.channel_bias_db`: static right-vs-left gain offset compensation in dB
- `minimap.prior`: normalized `(ref_width, ref_height, cx, cy, r_outer, r_inner_ratio)` for any circular rotating visual compass
