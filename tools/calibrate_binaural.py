#!/usr/bin/env python3
"""10-Second Interactive Local Binaural Calibration Wizard for Fairy.StereoDirection.

Fits a personalized 28-band binaural HRTF template (format=1) for ANY headset,
Windows Spatial Audio engine (Windows Sonic / Dolby Atmos / DTS:X), or application
through the exact production C# MultiSourceDecomposer — strictly locally, never
uploading any audio.

Outputs (both gitignored by default):
  - Engine/hrtf/local_<name>.json       (28-band binaural feature bank)
  - Engine/profiles/local_<name>.json   (ready-to-use scene profile)

Supported workflows:
  1. Interactive live WASAPI loopback (4 quick 2.5s captures = 10s total):
       python -B tools/calibrate_binaural.py --live --name my_headset
  2. From local stereo WAV clips with known azimuths (degrees, +right / -left):
       python -B tools/calibrate_binaural.py --name my_headset \
           --clip 45:front_right.wav --clip 90:right.wav --clip 135:back_right.wav
  3. From one continuous 360-degree orbit stereo WAV recording:
       python -B tools/calibrate_binaural.py --name my_headset \
           --orbit-wav orbit.wav --start-az 0 --end-az 360
  4. From a public CIPIC subject or built-in MIT analytical model:
       python -B tools/calibrate_binaural.py --name cipic015 --from-cipic 015
       python -B tools/calibrate_binaural.py --name open_default --from-analytical
"""
from __future__ import annotations

import argparse
import io
import json
import math
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from typing import Dict, List, Optional, Sequence, Tuple
import wave

import numpy as np

TOOLS_DIR = Path(__file__).resolve().parent
REPO_ROOT = TOOLS_DIR.parent
TOOLS_CACHE = TOOLS_DIR / ".cache"
sys.path.insert(0, str(REPO_ROOT / "Engine"))
sys.path.insert(0, str(REPO_ROOT / "benchmark"))

import binaural  # noqa: E402
import fairy_core_engine as fce  # noqa: E402
from fusion.kinematics import RingHeadingSyncBuffer  # noqa: E402
from fusion.multi_track import MultiTrackFrontBackManager  # noqa: E402
from hrtf_io import (  # noqa: E402
    CSharpDspBridge,
    build_synthetic_analytical_hrtf,
    load_cipic_subject,
    make_packet_reader,
    resample_audio,
)
from build_cipic_profile import (  # noqa: E402
    CORE_ANGLES,
    CROSSING_ANGLES,
    EXT_ANGLES,
    build_profile_json,
)
from fetch_cipic import DEFAULT_CACHE_DIR, fetch_cipic  # noqa: E402


# ---------------------------------------------------------------------------
# Standalone WASAPI loopback helper (auto-compiled with built-in csc.exe)
# ---------------------------------------------------------------------------

class LoopbackRecorder:
    def __init__(self, cache_dir: Path = TOOLS_CACHE) -> None:
        self.cache_dir = Path(cache_dir)
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self.exe_path = self.cache_dir / "loopback_capture.exe"
        self._ensure_compiled()

    def _find_csc(self) -> Path:
        win = Path(os.environ.get("WINDIR", r"C:\Windows"))
        cand = win / "Microsoft.NET" / "Framework64" / "v4.0.30319" / "csc.exe"
        if cand.is_file():
            return cand
        raise FileNotFoundError(f"Could not find .NET csc.exe at {cand}")

    def _ensure_compiled(self) -> None:
        sources = [
            REPO_ROOT / "Desktop" / "Com" / "WasapiInterop.cs",
            TOOLS_DIR / "LoopbackCapture.cs",
        ]
        newest = max(p.stat().st_mtime for p in sources)
        if self.exe_path.is_file() and self.exe_path.stat().st_mtime >= newest:
            return
        csc = self._find_csc()
        cmd = [str(csc), "/nologo", "/optimize+", "/platform:x64", f"/out:{self.exe_path}"] + [str(p) for p in sources]
        res = subprocess.run(cmd, capture_output=True, text=True)
        if res.returncode != 0:
            raise RuntimeError(f"LoopbackCapture compilation failed:\n{res.stdout}\n{res.stderr}")

    def record(self, out_wav: Path, duration_s: float) -> Dict:
        res = subprocess.run(
            [str(self.exe_path), str(out_wav), f"{duration_s:.2f}"],
            capture_output=True,
            text=True,
        )
        if res.returncode != 0:
            raise RuntimeError(f"Loopback capture failed ({res.returncode}): {res.stderr.strip()}")
        return json.loads(res.stdout.strip().splitlines()[-1])


# ---------------------------------------------------------------------------
# WAV I/O + 28-band feature extraction via production C# MultiSourceDecomposer
# ---------------------------------------------------------------------------

def load_stereo_wav(wav_path: Path, target_sr: int = 48000) -> Tuple[np.ndarray, int]:
    """Load 16-bit or 32-bit stereo WAV as float64 (N, 2) resampled to target_sr."""
    with wave.open(str(wav_path), "rb") as w:
        ch = w.getnchannels()
        sr = w.getframerate()
        sw = w.getsampwidth()
        raw = w.readframes(w.getnframes())
    if ch != 2:
        raise ValueError(f"{wav_path}: expected 2-channel stereo WAV, got {ch} channels")
    if sw == 2:
        arr = np.frombuffer(raw, dtype="<i2").astype(np.float64) / 32768.0
    elif sw == 4:
        arr = np.frombuffer(raw, dtype="<i4").astype(np.float64) / 2147483648.0
    else:
        raise ValueError(f"{wav_path}: unsupported WAV sample width {sw} bytes (use 16-bit PCM)")
    arr = arr.reshape(-1, 2)
    if sr != target_sr:
        arr = resample_audio(arr, sr, target_sr)
    return arr, target_sr


def extract_folded_features(
    stereo: np.ndarray,
    azimuth_deg: float,
    bridge: CSharpDspBridge,
    sr: int = 48000,
    channel_bias_db: float = 0.0,
) -> np.ndarray:
    """Run stereo clip through production C# DSP and return (N_valid, 28, 3) folded features."""
    side = 1 if azimuth_deg >= 0.0 else -1
    # Pad with brief silence before/after so STFT ring buffer settles cleanly
    pad = np.zeros((sr // 10, 2), dtype=np.float64)
    st = np.vstack((pad, stereo, pad))
    packets, _ = bridge.replay(st, sample_rate=sr)
    pub = make_packet_reader()

    feats: List[np.ndarray] = []
    for bi in range(len(packets)):
        pub._mm = io.BytesIO(packets[bi].tobytes())
        s3 = pub.read_slot3_multitrack()
        if not s3 or s3["self_fire"]:
            continue
        live = [t for t in s3["tracks"] if float(t.get("rms", 0.0)) >= 0.0026 and t.get("bands") is not None]
        if not live:
            continue
        tr = max(live, key=lambda t: float(t["rms"]))
        # Reject wrong-side bleed or near-center frames
        if float(tr["u_lat"]) * side < 0.08:
            continue
        bands = binaural.validate_bands(tr["bands"])
        if bands is None:
            continue
        feats.append(binaural.features(bands, side=side, channel_bias_db=channel_bias_db))
    return np.stack(feats, axis=0) if feats else np.zeros((0, binaural.BANDS, 3), dtype=np.float64)


def estimate_channel_bias_db(mono_stereo: np.ndarray) -> float:
    """Estimate static right-vs-left gain imbalance (dB) from a centered mono probe."""
    rms_l = float(np.sqrt(np.mean(mono_stereo[:, 0] ** 2))) + 1e-12
    rms_r = float(np.sqrt(np.mean(mono_stereo[:, 1] ** 2))) + 1e-12
    if max(rms_l, rms_r) < 0.003:
        return 0.0
    bias = 20.0 * math.log10(rms_r / rms_l)
    return float(np.clip(round(bias, 2), -6.0, 6.0))


# ---------------------------------------------------------------------------
# Physically consistent interpolation from sparse measured anchors -> full 360 bank
# ---------------------------------------------------------------------------

def _wrap_rad(a: np.ndarray) -> np.ndarray:
    return (a + np.pi) % (2.0 * np.pi) - np.pi


def _interp_feature_pair(f0: np.ndarray, f1: np.ndarray, alpha: float) -> np.ndarray:
    """Interpolate (28, 3) [ILD, Re(coh), Im(coh)] using shortest circular phase arc."""
    out = np.empty_like(f0)
    out[:, 0] = (1.0 - alpha) * f0[:, 0] + alpha * f1[:, 0]
    r0 = np.hypot(f0[:, 1], f0[:, 2])
    r1 = np.hypot(f1[:, 1], f1[:, 2])
    p0 = np.arctan2(f0[:, 2], f0[:, 1])
    p1 = np.arctan2(f1[:, 2], f1[:, 1])
    r = (1.0 - alpha) * r0 + alpha * r1
    p = p0 + alpha * _wrap_rad(p1 - p0)
    out[:, 1] = r * np.cos(p)
    out[:, 2] = r * np.sin(p)
    return out


def _extrapolate_toward_midline(f_anc: np.ndarray, anc_deg: float, target_deg: float) -> np.ndarray:
    """Extrapolate ILD and interaural phase smoothly toward 0 deg or 180 deg midline via sin(az)."""
    s_anc = max(0.22, math.sin(math.radians(anc_deg)))
    s_tgt = max(0.05, math.sin(math.radians(target_deg)))
    ratio = float(np.clip(s_tgt / s_anc, 0.12, 1.35))
    out = np.empty_like(f_anc)
    out[:, 0] = f_anc[:, 0] * ratio
    r = np.hypot(f_anc[:, 1], f_anc[:, 2])
    p = np.arctan2(f_anc[:, 2], f_anc[:, 1])
    p_scaled = _wrap_rad(p * ratio)
    out[:, 1] = r * np.cos(p_scaled)
    out[:, 2] = r * np.sin(p_scaled)
    return out


def synthesize_full_bank_from_anchors(
    anchor_obs: Dict[float, np.ndarray],
) -> Tuple[List[List[List[float]]], List[List[List[float]]], List[List[List[float]]], List[List[List[float]]], List[float]]:
    """Interpolate sparse measured |azimuth| anchors into core, crossing, and extended banks."""
    valid_anchors = sorted(a for a, arr in anchor_obs.items() if len(arr) >= 2)
    if not valid_anchors:
        raise ValueError("No valid binaural frames captured. Check audio playback volume and stereo routing.")
    has_front = any(a < 80.0 for a in valid_anchors)
    has_rear = any(a > 100.0 for a in valid_anchors)
    if not (has_front and has_rear):
        raise ValueError(
            f"Calibration requires at least one front (<80°) and one rear (>100°) anchor; got {valid_anchors}."
        )

    med_by_anc: Dict[float, np.ndarray] = {}
    std_by_anc: Dict[float, np.ndarray] = {}
    for a in valid_anchors:
        arr = anchor_obs[a]
        med = np.median(arr, axis=0)
        mag = np.hypot(med[:, 1], med[:, 2])
        over = mag > 0.995
        if np.any(over):
            med[over, 1] *= 0.995 / mag[over]
            med[over, 2] *= 0.995 / mag[over]
        med_by_anc[a] = med
        std_by_anc[a] = np.maximum(np.std(arr, axis=0), 0.14)

    def _eval_angle(deg: float) -> Tuple[np.ndarray, np.ndarray]:
        if deg <= valid_anchors[0]:
            a0 = valid_anchors[0]
            return _extrapolate_toward_midline(med_by_anc[a0], a0, deg), std_by_anc[a0] * 1.20
        if deg >= valid_anchors[-1]:
            a1 = valid_anchors[-1]
            return _extrapolate_toward_midline(med_by_anc[a1], a1, deg), std_by_anc[a1] * 1.20
        for i in range(len(valid_anchors) - 1):
            a0, a1 = valid_anchors[i], valid_anchors[i + 1]
            if a0 <= deg <= a1:
                alpha = (deg - a0) / max(1e-6, a1 - a0)
                f = _interp_feature_pair(med_by_anc[a0], med_by_anc[a1], alpha)
                sd = (1.0 - alpha) * std_by_anc[a0] + alpha * std_by_anc[a1]
                # Slightly widen variance midway between sparse anchors
                gap_inflate = 1.0 + 0.15 * min(1.0, (a1 - a0) / 45.0) * (4.0 * alpha * (1.0 - alpha))
                return f, sd * gap_inflate
        return med_by_anc[valid_anchors[0]], std_by_anc[valid_anchors[0]]

    def _build_grid(angles: Sequence[float]) -> Tuple[List, List]:
        tpls, stds = [], []
        for a in angles:
            f, sd = _eval_angle(float(a))
            tpls.append(np.round(f, 4).tolist())
            stds.append(np.round(np.maximum(sd, 0.10), 4).tolist())
        return tpls, stds

    core_tpl, _ = _build_grid(CORE_ANGLES)
    cross_tpl, _ = _build_grid(CROSSING_ANGLES)
    ext_tpl, ext_std = _build_grid(EXT_ANGLES)

    et_155 = np.asarray(ext_tpl[EXT_ANGLES.index(155.0)], dtype=np.float64)
    rear_phase = np.round(np.arctan2(et_155[:, 2], et_155[:, 1]), 4).tolist()
    return core_tpl, cross_tpl, ext_tpl, ext_std, rear_phase


def write_local_calibration(
    name: str,
    hrtf_payload: Dict,
    base_profile: str = "audio_only_generic",
    channel_bias_db: float = 0.0,
) -> Tuple[Path, Path]:
    safe_name = re.sub(r"[^a-zA-Z0-9_-]+", "_", name.strip()).strip("_").lower() or "custom"
    hrtf_dir = REPO_ROOT / "Engine" / "hrtf"
    prof_dir = REPO_ROOT / "Engine" / "profiles"
    hrtf_dir.mkdir(parents=True, exist_ok=True)
    prof_dir.mkdir(parents=True, exist_ok=True)

    hrtf_path = hrtf_dir / f"local_{safe_name}.json"
    prof_path = prof_dir / f"local_{safe_name}.json"

    hrtf_path.write_text(json.dumps(hrtf_payload, separators=(",", ":")), encoding="utf-8")
    # Strict schema validation via production loader
    binaural.BinauralProfile(hrtf_path)

    base_cfg = json.loads((prof_dir / f"{base_profile}.json").read_text(encoding="utf-8"))
    base_cfg["profile_id"] = f"local_{safe_name}"
    base_cfg["display_name"] = f"Local Calibrated Profile ({safe_name})"
    base_cfg["description"] = (
        f"User-calibrated local binaural profile ({hrtf_payload.get('source', 'local')}). "
        "Ignored by .gitignore."
    )
    base_cfg.setdefault("audio", {})["binaural_profile"] = True
    base_cfg["audio"]["binaural_profile_path"] = f"hrtf/local_{safe_name}.json"
    base_cfg["audio"]["channel_bias_db"] = float(round(channel_bias_db, 2))
    prof_path.write_text(json.dumps(base_cfg, indent=2), encoding="utf-8")
    return hrtf_path, prof_path


def self_verify_on_clips(
    prof_path: Path,
    clips: Sequence[Tuple[float, np.ndarray]],
    bridge: CSharpDspBridge,
    sr: int = 48000,
) -> Dict[str, float]:
    """Quick end-to-end check of the newly calibrated profile on the captured clips."""
    cfg = fce.load_config(profile=str(prof_path))
    pub = make_packet_reader()
    h_ok = h_bad = res = act = 0
    errs: List[float] = []
    for az_deg, stereo in clips:
        if abs(abs(az_deg) - 90.0) < 12.0:
            continue
        packets, _ = bridge.replay(stereo, sample_rate=sr)
        ring = RingHeadingSyncBuffer(max_gap_ms=float(cfg["kinematics"]["max_gap_ms"]))
        mgr = MultiTrackFrontBackManager(cfg)
        hop_ms = 1000.0 * (sr // 30) / float(sr)
        for bi in range(len(packets)):
            ts = (bi + 1) * hop_ms
            ring.push(ts, 0.0, epoch_id=1, speed_px_s=0.0)
            pub._mm = io.BytesIO(packets[bi].tobytes())
            s3 = pub.read_slot3_multitrack()
            if not s3:
                continue
            fbs = mgr.update_tracks(ts, s3["tracks"], ring, 0.0, True, bool(s3["self_fire"]), float(s3["utc_ms"]), s3.get("center_probe"), ring_delay_ms=0.0)
            live = [t for t in s3["tracks"] if float(t.get("rms", 0.0)) >= 0.0026]
            if not live:
                continue
            act += 1
            rh = [f for f in fbs if int(f["fb_code"]) != 0]
            if rh:
                res += 1
                pred = float(rh[0]["alpha_rel_deg"])
                err = abs(((pred - az_deg + 180.0) % 360.0) - 180.0)
                errs.append(err)
                if (abs(pred) < 90.0) == (abs(az_deg) < 90.0):
                    h_ok += 1
                else:
                    h_bad += 1
    return {
        "active_blocks": act,
        "resolved_blocks": res,
        "coverage_pct": round(100.0 * res / max(1, act), 1),
        "hemi_ok": h_ok,
        "hemi_bad": h_bad,
        "hemi_acc_pct": round(100.0 * h_ok / max(1, h_ok + h_bad), 2) if (h_ok + h_bad) else 0.0,
        "median_err_deg": round(float(np.median(errs)), 2) if errs else 0.0,
    }


def calibrate_from_clips(
    name: str,
    clips: Sequence[Tuple[float, np.ndarray]],
    bridge: CSharpDspBridge,
    base_profile: str = "audio_only_generic",
    channel_bias_db: float = 0.0,
    source_desc: str = "local WAV clips",
    sr: int = 48000,
) -> Tuple[Path, Path, Dict[str, float]]:
    anchor_obs: Dict[float, List[np.ndarray]] = {}
    for az_deg, stereo in clips:
        abs_az = abs(((float(az_deg) + 180.0) % 360.0) - 180.0)
        if abs_az < 8.0 or abs_az > 172.0:
            continue
        f = extract_folded_features(stereo, az_deg, bridge, sr=sr, channel_bias_db=channel_bias_db)
        if len(f) > 0:
            anchor_obs.setdefault(abs_az, []).append(f)

    merged_obs = {a: np.concatenate(v, axis=0) for a, v in anchor_obs.items()}
    core_tpl, cross_tpl, ext_tpl, ext_std, rear_phase = synthesize_full_bank_from_anchors(merged_obs)
    payload = {
        "format": 1,
        "source": f"{source_desc} (anchors: {sorted(merged_obs.keys())})",
        "sample_rate_hz": int(sr),
        "angles": CORE_ANGLES,
        "templates": core_tpl,
        "crossing": {"angles": CROSSING_ANGLES, "templates": cross_tpl},
        "extended": {
            "angles": EXT_ANGLES,
            "templates": ext_tpl,
            "stds": ext_std,
            "rear_phase": rear_phase,
        },
    }
    hrtf_p, prof_p = write_local_calibration(name, payload, base_profile=base_profile, channel_bias_db=channel_bias_db)
    verify = self_verify_on_clips(prof_p, clips, bridge, sr=sr)
    return hrtf_p, prof_p, verify


def run_interactive_live_orbit(
    name: str,
    base_profile: str,
    duration_s: float = 12.0,
    start_az: float = 0.0,
    end_az: float = 360.0,
) -> int:
    rec = LoopbackRecorder()
    bridge = CSharpDspBridge()
    print("=== Fairy.StereoDirection 12-Second Continuous Orbit Calibration (Recommended) ===")
    print("Keep your usual headset & Windows Spatial Audio / app HRTF active.")
    print(
        f"Play a steady broadband sound at {start_az:.0f}° (front), press Enter, and smoothly "
        f"rotate to {end_az:.0f}° at a constant speed over {duration_s:.1f} seconds.\n"
    )
    input(f"Press Enter to begin {duration_s:.1f}s continuous WASAPI loopback capture...")
    with tempfile.TemporaryDirectory(dir=TOOLS_CACHE) as td:
        wav_p = Path(td) / "orbit_live.wav"
        info = rec.record(wav_p, duration_s)
        print(f"Captured {info['sample_rate']} Hz | RMS L={info['rms_l']:.4f} R={info['rms_r']:.4f} Peak={info['peak']:.3f}")
        st, _ = load_stereo_wav(wav_p, target_sr=48000)

    n_slices = 24 if abs(end_az - start_az) > 200.0 else 16
    seg_len = len(st) // n_slices
    clips: List[Tuple[float, np.ndarray]] = []
    for i in range(n_slices):
        az = start_az + (end_az - start_az) * ((i + 0.5) / n_slices)
        az = ((az + 180.0) % 360.0) - 180.0
        if 12.0 <= abs(az) <= 168.0:
            clips.append((az, st[i * seg_len : (i + 1) * seg_len]))
    hrtf_p, prof_p, verify = calibrate_from_clips(
        name, clips, bridge, base_profile=base_profile,
        source_desc=f"live {duration_s:.0f}s continuous orbit ({start_az:.0f}->{end_az:.0f} deg)",
    )
    _print_done(hrtf_p, prof_p, verify, 0.0)
    return 0


def run_interactive_live(name: str, base_profile: str, duration_s: float = 2.5) -> int:
    rec = LoopbackRecorder()
    bridge = CSharpDspBridge()
    print("=== Fairy.StereoDirection 10-Second Local Binaural Calibration Wizard ===")
    print("Keep your usual headset & Windows Spatial Audio / app HRTF active.")
    print("Play a broadband sound (pink noise, speech, percussive transients, or spatial audio test) at each angle.\n")

    prompts = [
        (45.0, "Front-Right (+45°)"),
        (90.0, "Direct Right (+90°)"),
        (135.0, "Back-Right (+135°)"),
    ]
    clips: List[Tuple[float, np.ndarray]] = []
    channel_bias_db = 0.0

    with tempfile.TemporaryDirectory(dir=TOOLS_CACHE) as td:
        td_p = Path(td)
        for idx, (az, label) in enumerate(prompts, 1):
            input(f"[{idx}/{len(prompts)}] Position the sound at {label}, then press Enter to capture ({duration_s:.1f}s)...")
            wav_p = td_p / f"cap_{int(az)}.wav"
            info = rec.record(wav_p, duration_s)
            print(f"    Captured {info['sample_rate']} Hz | RMS L={info['rms_l']:.4f} R={info['rms_r']:.4f} Peak={info['peak']:.3f}")
            if max(info["rms_l"], info["rms_r"]) < 0.004:
                print("    [WARN] Very quiet audio detected; ensure playback is active on the default Windows output.")
            st, sr = load_stereo_wav(wav_p, target_sr=48000)
            clips.append((az, st))

        ans = input("\n[Optional] Measure static L/R channel balance on centered/mono sound? [y/N]: ").strip().lower()
        if ans == "y":
            input("    Position a centered/mono sound directly ahead (0°), then press Enter (2.0s)...")
            wav_m = td_p / "cap_mono.wav"
            rec.record(wav_m, 2.0)
            st_m, _ = load_stereo_wav(wav_m, target_sr=48000)
            channel_bias_db = estimate_channel_bias_db(st_m)
            print(f"    Estimated right-vs-left balance offset: {channel_bias_db:+.2f} dB")

    hrtf_p, prof_p, verify = calibrate_from_clips(
        name, clips, bridge, base_profile=base_profile,
        channel_bias_db=channel_bias_db, source_desc="live WASAPI loopback wizard",
    )
    _print_done(hrtf_p, prof_p, verify, channel_bias_db)
    return 0


def _print_done(hrtf_p: Path, prof_p: Path, verify: Optional[Dict], bias_db: float) -> None:
    print("\n=== Calibration Saved (Local, Gitignored) ===")
    print(f"  HRTF template : {hrtf_p}")
    print(f"  Scene profile : {prof_p}")
    if bias_db != 0.0:
        print(f"  Channel bias  : {bias_db:+.2f} dB")
    if verify is not None:
        print(
            f"  Self-check    : cov={verify['coverage_pct']}% | "
            f"hemi={verify['hemi_ok']}/{verify['hemi_ok']+verify['hemi_bad']} ({verify['hemi_acc_pct']}%) | "
            f"median_err={verify['median_err_deg']}°"
        )
    print("\nTo activate:")
    print(f'  1. Test live : python -B Engine/fairy_core_engine.py --mode live --profile {prof_p.stem} --duration 3.0')
    print(f'  2. Make default: set "active_profile": "{prof_p.stem}" in Engine/config.json')


def main() -> int:
    ap = argparse.ArgumentParser(description="10-Second Local Binaural Calibration Wizard")
    ap.add_argument("--name", type=str, default="custom", help="Short identifier for local_<name>.json")
    ap.add_argument("--base-profile", choices=["audio_only_generic", "visual_compass_overlay"], default="audio_only_generic")
    ap.add_argument("--live", action="store_true", help="Interactive 3-angle live WASAPI loopback capture")
    ap.add_argument("--live-orbit", action="store_true", help="Recommended: single 12-second continuous 360-deg orbit live capture")
    ap.add_argument("--orbit-sec", type=float, default=12.0, help="Duration for --live-orbit (default 12.0s)")
    ap.add_argument("--capture-sec", type=float, default=2.5, help="Duration per angle in --live mode")
    ap.add_argument("--clip", action="append", default=[], help="Anchor clip spec '<az_deg>:<path.wav>' (repeatable)")
    ap.add_argument("--orbit-wav", type=Path, default=None, help="Single continuous 360-degree orbit stereo WAV")
    ap.add_argument("--start-az", type=float, default=0.0, help="Start azimuth (deg) for --orbit-wav")
    ap.add_argument("--end-az", type=float, default=360.0, help="End azimuth (deg) for --orbit-wav")
    ap.add_argument("--from-cipic", type=str, default=None, help="Build directly from CIPIC subject ID (e.g. 015)")
    ap.add_argument("--cipic-dir", type=Path, default=DEFAULT_CACHE_DIR)
    ap.add_argument("--from-analytical", action="store_true", help="Build from built-in MIT analytical HRTF")
    ap.add_argument("--channel-bias-db", type=float, default=0.0)
    args = ap.parse_args()

    if args.live_orbit:
        return run_interactive_live_orbit(
            args.name, args.base_profile,
            duration_s=args.orbit_sec, start_az=args.start_az, end_az=args.end_az,
        )
    if args.live:
        return run_interactive_live(args.name, args.base_profile, duration_s=args.capture_sec)

    bridge = CSharpDspBridge()

    if args.from_analytical:
        hrtf = build_synthetic_analytical_hrtf(sr=48000, seed=0)
        with tempfile.TemporaryDirectory(dir=TOOLS_CACHE) as td:
            tmp_p = Path(td) / "tmp.json"
            payload = build_profile_json([hrtf], bridge, tmp_p, "MIT analytical Woodworth-Schlosberg + pinna-notch")
        hrtf_p, prof_p = write_local_calibration(args.name, payload, base_profile=args.base_profile, channel_bias_db=args.channel_bias_db)
        _print_done(hrtf_p, prof_p, None, args.channel_bias_db)
        return 0

    if args.from_cipic:
        sid = args.from_cipic.strip().zfill(3)
        mat = args.cipic_dir / f"subject_{sid}_hrir_final.mat"
        if not mat.is_file():
            fetch_cipic(args.cipic_dir, subjects=(sid,))
        hrtf = load_cipic_subject(mat, subject_id=f"cipic_{sid}")
        with tempfile.TemporaryDirectory(dir=TOOLS_CACHE) as td:
            tmp_p = Path(td) / "tmp.json"
            payload = build_profile_json([hrtf], bridge, tmp_p, f"UC Davis CIPIC subject_{sid}")
        hrtf_p, prof_p = write_local_calibration(args.name, payload, base_profile=args.base_profile, channel_bias_db=args.channel_bias_db)
        _print_done(hrtf_p, prof_p, None, args.channel_bias_db)
        return 0

    clips: List[Tuple[float, np.ndarray]] = []
    if args.orbit_wav is not None:
        st, sr = load_stereo_wav(args.orbit_wav, target_sr=48000)
        n_slices = 18
        seg_len = len(st) // n_slices
        for i in range(n_slices):
            az = args.start_az + (args.end_az - args.start_az) * ((i + 0.5) / n_slices)
            az = ((az + 180.0) % 360.0) - 180.0
            if 15.0 <= abs(az) <= 165.0:
                clips.append((az, st[i * seg_len : (i + 1) * seg_len]))
        hrtf_p, prof_p, verify = calibrate_from_clips(
            args.name, clips, bridge, base_profile=args.base_profile,
            channel_bias_db=args.channel_bias_db, source_desc=f"360 orbit WAV ({args.orbit_wav.name})",
        )
        _print_done(hrtf_p, prof_p, verify, args.channel_bias_db)
        return 0

    if args.clip:
        for spec in args.clip:
            if ":" not in spec:
                raise ValueError(f"Invalid --clip {spec!r}; expected '<az_deg>:<path.wav>'")
            az_s, path_s = spec.split(":", 1)
            st, _ = load_stereo_wav(Path(path_s), target_sr=48000)
            clips.append((float(az_s), st))
        hrtf_p, prof_p, verify = calibrate_from_clips(
            args.name, clips, bridge, base_profile=args.base_profile,
            channel_bias_db=args.channel_bias_db, source_desc="local WAV clips",
        )
        _print_done(hrtf_p, prof_p, verify, args.channel_bias_db)
        return 0

    ap.print_help()
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
