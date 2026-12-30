#!/usr/bin/env python3
"""Reproducible 5-suite benchmark for Fairy.StereoDirection (production C# DSP + Python Engine).

Zero proprietary media assets required. Runs on either:
  - Public UC Davis CIPIC HRTF (12 human subjects: 6 train / 6 strictly unseen held-out), OR
  - Built-in MIT analytical Woodworth-Schlosberg + pinna-notch HRTF (--synthetic-only).

Suites:
  1. Single-Source Broadband Panning vs STFT-DUET 4-Track + CASA Glimpse 360 (dual concurrent)
  2. 360 Azimuth & Cross-Subject Generalization (unseen population vs personalized vs head-turn fusion)
  3. Diffuse Background Noise SNR Sweep (+12/+6/+3/0 dB) & Perturbation Matrix (SR, mirror, +/-1 dB)
  4. Strict Negative Controls (mono fold, zero-IPD stereo, centered self-audio, non-minimap UI)
  5. Overlay-Immune Minimap Rotation Tracking (with concentric HUD distractors) & End-to-End Latency
"""
from __future__ import annotations

import argparse
import io
import json
import math
from pathlib import Path
import sys
import time
from typing import Any, Dict, List, Optional, Sequence, Tuple

import numpy as np

BENCH_DIR = Path(__file__).resolve().parent
REPO_ROOT = BENCH_DIR.parent
RESULTS_DIR = BENCH_DIR / "results"
sys.path.insert(0, str(REPO_ROOT / "Engine"))
sys.path.insert(0, str(BENCH_DIR))

import fairy_core_engine as fce  # noqa: E402
from fusion.kinematics import RingHeadingSyncBuffer  # noqa: E402
from fusion.multi_track import MultiTrackFrontBackManager  # noqa: E402
from vision.minimap_tracker import (  # noqa: E402
    AdaptiveBezelGate,
    ExposureGate,
    MapRotationTracker,
    MinimapAutoCalibrator,
    create_overlay_immune_tracker,
    tracker_yaw_to_clockwise_listener_yaw,
    wrap_deg,
)
from hrtf_io import (  # noqa: E402
    CSharpDspBridge,
    HorizontalHRTF,
    build_synthetic_analytical_hrtf,
    load_cipic_subject,
    make_packet_reader,
)
from fetch_cipic import DEFAULT_CACHE_DIR, TEST_SUBJECTS, TRAIN_SUBJECTS, fetch_cipic  # noqa: E402
from build_cipic_profile import build_profile_json  # noqa: E402


# ---------------------------------------------------------------------------
# Procedural excitation signals (broadband impulsive trains, diffuse room noise, centered bursts)
# ---------------------------------------------------------------------------

def make_broadband_step_train(
    duration_s: float,
    sr: int,
    rng: np.random.Generator,
    cadence_s: float = 0.34,
    offset_s: float = 0.05,
    step_ms: float = 190.0,
) -> np.ndarray:
    """Realistic broadband impulsive burst train with natural low-mid body and high-frequency decay."""
    n = int(round(duration_s * sr))
    out = np.zeros(n, dtype=np.float64)
    step_n = max(64, int(round(step_ms * 1e-3 * sr)))
    freqs = np.fft.rfftfreq(step_n, d=1.0 / sr)
    # Spectral shaping: low-mid impulse body (~240 Hz) + broadband upper spectrum (0.7-14 kHz)
    shaping = (
        0.55 * np.exp(-0.5 * ((freqs - 240.0) / 110.0) ** 2)
        + 0.90 * np.where((freqs >= 700.0) & (freqs <= 14000.0), (np.maximum(freqs, 700.0) / 2500.0) ** (-0.20), 0.0)
    )
    t_env = np.arange(step_n, dtype=np.float64) / float(sr)
    env = (1.0 - np.exp(-t_env / 0.008)) * np.exp(-t_env / 0.085)

    t = offset_s
    while t < duration_s - 0.06:
        i0 = int(round(t * sr))
        i1 = min(n, i0 + step_n)
        L = i1 - i0
        if L <= 16:
            break
        w = rng.standard_normal(step_n)
        burst = np.fft.irfft(np.fft.rfft(w) * shaping, n=step_n) * env
        burst /= (float(np.max(np.abs(burst))) + 1e-12)
        out[i0:i1] += burst[:L] * float(rng.uniform(0.85, 1.0))
        t += cadence_s * float(rng.uniform(0.96, 1.04))
    peak = float(np.max(np.abs(out))) + 1e-12
    return out / peak


def make_broadband_bed(duration_s: float, sr: int, rng: np.random.Generator) -> np.ndarray:
    """Smooth broadband textured sound (excites full 28-band spectrum)."""
    n = int(round(duration_s * sr))
    w = rng.standard_normal(n)
    freqs = np.fft.rfftfreq(n, d=1.0 / sr)
    tilt = np.where((freqs >= 150.0) & (freqs <= 15500.0), (np.maximum(freqs, 150.0) / 1000.0) ** (-0.30), 0.0)
    x = np.fft.irfft(np.fft.rfft(w) * tilt, n=n)
    # Gentle amplitude modulation (syllable/movement envelope)
    t = np.arange(n, dtype=np.float64) / float(sr)
    mod = 0.65 + 0.35 * np.sin(2.0 * np.pi * 3.1 * t + float(rng.uniform(0, 6.28)))
    x *= mod
    return x / (float(np.max(np.abs(x))) + 1e-12)


def make_diffuse_pink_noise(n_samples: int, sr: int, rng: np.random.Generator) -> np.ndarray:
    """Decorrelated stereo diffuse pink noise simulating realistic ambient room background."""
    freqs = np.fft.rfftfreq(n_samples, d=1.0 / sr)
    tilt = np.where((freqs >= 80.0) & (freqs <= 16000.0), (np.maximum(freqs, 80.0) / 500.0) ** (-0.50), 0.0)
    l = np.fft.irfft(np.fft.rfft(rng.standard_normal(n_samples)) * tilt, n=n_samples)
    r = np.fft.irfft(np.fft.rfft(rng.standard_normal(n_samples)) * tilt, n=n_samples)
    # Slight diffuse correlation (~0.25)
    L = 0.88 * l + 0.25 * r
    R = 0.88 * r + 0.25 * l
    st = np.column_stack((L, R))
    rms = float(np.sqrt(np.mean(st ** 2))) + 1e-12
    return st / rms


def spatialize_moving_yaw(
    mono: np.ndarray,
    hrtf: HorizontalHRTF,
    world_az_deg: float,
    yaw_curve_deg: np.ndarray,
    sr: int,
    block_len: int = 1600,
) -> np.ndarray:
    """Constant-overlap-add (COLA) time-varying HRIR convolution as listener rotates."""
    n = len(mono)
    hop = block_len // 2
    # Pad edges by hop so Hann 50%-overlap sums to exact 1.0 across [0..n)
    padded_x = np.pad(mono, (hop, hop), mode="edge")
    padded_y = np.pad(yaw_curve_deg, (hop, hop), mode="edge")
    n_pad = len(padded_x)
    win = np.hanning(block_len)
    out = np.zeros((n_pad, 2), dtype=np.float64)
    w_acc = np.zeros(n_pad, dtype=np.float64)
    for i0 in range(0, n_pad - block_len + 1, hop):
        i1 = i0 + block_len
        mid = min(n_pad - 1, (i0 + i1) // 2)
        rel_az = float(wrap_deg(world_az_deg - padded_y[mid]))
        st = hrtf.spatialize(padded_x[i0:i1], rel_az, sr)
        out[i0:i1] += st * win[:, None]
        w_acc[i0:i1] += win
    valid = w_acc > 0.25
    out[valid] /= w_acc[valid, None]
    return out[hop : hop + n]


def make_engine_cfg(profile_name: str, binaural_path: Optional[Path]) -> Dict[str, Any]:
    cfg = fce.load_config(profile=profile_name)
    if binaural_path is not None:
        cfg["audio"]["binaural_profile"] = True
        cfg["audio"]["binaural_profile_path"] = str(binaural_path)
    else:
        cfg["audio"]["binaural_profile"] = False
    return cfg


def run_engine_on_packets(
    packets: np.ndarray,
    cfg: Dict[str, Any],
    yaw_per_block: Optional[Sequence[float]] = None,
    epoch_per_block: Optional[Sequence[int]] = None,
    sr: int = 48000,
) -> Tuple[List[Dict[str, Any]], List[float]]:
    """Run production MultiTrackFrontBackManager across 30 Hz packets and record per-frame timings."""
    pub = make_packet_reader()
    ring = RingHeadingSyncBuffer(max_gap_ms=float(cfg["kinematics"]["max_gap_ms"]))
    mgr = MultiTrackFrontBackManager(cfg)
    hop_ms = 1000.0 * (sr // 30) / float(sr)

    rows: List[Dict[str, Any]] = []
    frame_ms_list: List[float] = []
    prev_ep = 1
    for bi in range(len(packets)):
        ts_ms = (bi + 1) * hop_ms
        yaw = float(yaw_per_block[bi]) if yaw_per_block is not None else 0.0
        ep = int(epoch_per_block[bi]) if epoch_per_block is not None else 1
        if ep != prev_ep:
            ring.reset_epoch()
            mgr.reset()
            prev_ep = ep
        pub._mm = io.BytesIO(packets[bi].tobytes())
        s1 = pub.read_slot1_telemetry()
        s3 = pub.read_slot3_multitrack()
        t0 = time.perf_counter()
        ring.push(ts_ms, yaw, epoch_id=ep, speed_px_s=0.0)
        fbs: List[Dict[str, Any]] = []
        if s3 is not None:
            fbs = mgr.update_tracks(
                ts_ms,
                s3["tracks"],
                ring,
                yaw,
                True,
                bool(s3["self_fire"]),
                float(s3["utc_ms"]),
                s3.get("center_probe"),
                ring_delay_ms=0.0,
            )
        dt_ms = (time.perf_counter() - t0) * 1000.0
        frame_ms_list.append(dt_ms)
        live = [t for t in (s3["tracks"] if s3 else []) if float(t.get("rms", 0.0)) >= 0.0026]
        resolved = [f for f in fbs if int(f["fb_code"]) != 0]
        rows.append({
            "bi": bi,
            "t_s": round(ts_ms / 1000.0, 4),
            "yaw": yaw,
            "pan_wide": float(s1["pan_dir"]) if s1 else 0.0,
            "self_fire": bool(s3["self_fire"]) if s3 else False,
            "n_live": len(live),
            "live_u": [round(float(t["u_lat"]), 3) for t in live],
            "resolved": [
                {
                    "tid": int(f["track_id"]),
                    "fb": int(f["fb_code"]),
                    "deg": round(float(f["alpha_rel_deg"]), 2),
                    "conf": round(float(f["confidence"]), 3),
                }
                for f in resolved
            ],
        })
    return rows, frame_ms_list


def match_1to1_errors(preds_deg: Sequence[float], gts_deg: Sequence[float]) -> List[Tuple[float, float, float]]:
    """Strict 1-to-1 greedy nearest assignment returning (pred, gt, abs_err_deg)."""
    rem_gt = list(gts_deg)
    pairs: List[Tuple[float, float, float]] = []
    for p in preds_deg:
        if not rem_gt:
            break
        best_j = min(range(len(rem_gt)), key=lambda j: abs(float(wrap_deg(p - rem_gt[j]))))
        gt = rem_gt.pop(best_j)
        pairs.append((p, gt, abs(float(wrap_deg(p - gt)))))
    return pairs


# ---------------------------------------------------------------------------
# Experiment 1: Single-Source Panning vs STFT-DUET + CASA Glimpse 360
# ---------------------------------------------------------------------------

def run_exp1_multisource(
    hrtf: HorizontalHRTF,
    profile_path: Path,
    bridge: CSharpDspBridge,
    sr: int = 48000,
) -> Dict[str, Any]:
    rng = np.random.default_rng(101)
    cfg = make_engine_cfg("audio_only_generic", profile_path)

    scenarios = [
        ("dual_fb_0db", -45.0, +135.0, 0.0, "steps", "Front-Left (-45°) + Back-Right (+135°), 0 dB Impulses"),
        ("dual_fb_minus6db", -45.0, +135.0, -6.0, "steps", "Front-Left (-45°) + Back-Right (+135°), Rear -6 dB"),
        ("dual_rear_0db", -135.0, +135.0, 0.0, "steps", "Dual Rear Sources (-135° & +135°), 0 dB"),
        ("dual_continuous_fb", -50.0, +140.0, 0.0, "bed", "Concurrent Voices/Beds (-50° Front + +140° Rear), 0 dB"),
    ]
    results: Dict[str, Any] = {}
    showcase_trace = None

    for key, az_a, az_b, gain_b_db, mode_sig, desc in scenarios:
        dur_s = 6.0
        if mode_sig == "bed":
            # Overlapping modulated broadband beds (alternating speech/activity syllables)
            t = np.arange(int(round(dur_s * sr)), dtype=np.float64) / float(sr)
            src_a = make_broadband_bed(dur_s, sr, rng) * (0.55 + 0.45 * np.sin(2.0 * np.pi * 1.4 * t))
            src_b = make_broadband_bed(dur_s, sr, rng) * (0.55 + 0.45 * np.cos(2.0 * np.pi * 1.7 * t + 0.8))
        else:
            src_a = make_broadband_step_train(dur_s, sr, rng, cadence_s=0.33, offset_s=0.04, step_ms=210.0)
            src_b = make_broadband_step_train(dur_s, sr, rng, cadence_s=0.37, offset_s=0.11, step_ms=210.0)
        st_a = hrtf.spatialize(src_a, az_a, sr)
        st_b = hrtf.spatialize(src_b, az_b, sr)
        st_a *= 0.25 / (float(np.max(np.abs(st_a))) + 1e-12)
        st_b *= (0.25 * (10.0 ** (gain_b_db / 20.0))) / (float(np.max(np.abs(st_b))) + 1e-12)
        mix = np.clip(st_a + st_b, -0.98, 0.98)

        # Compute per-block ground-truth active source mask (energy above threshold in block)
        hop = sr // 30
        n_blk = len(mix) // hop
        gt_active_per_blk: List[List[float]] = []
        for bi in range(n_blk):
            s0, s1 = bi * hop, (bi + 1) * hop
            rms_a = float(np.sqrt(np.mean(st_a[s0:s1] ** 2)))
            rms_b = float(np.sqrt(np.mean(st_b[s0:s1] ** 2)))
            gts = []
            if rms_a >= 0.008:
                gts.append(az_a)
            if rms_b >= 0.008:
                gts.append(az_b)
            gt_active_per_blk.append(gts)

        packets, _ = bridge.replay(mix, sample_rate=sr)
        rows, _ = run_engine_on_packets(packets, cfg, sr=sr)

        ov_frames = sep_frames = any360_frames = dual360_frames = 0
        naive_center_collapse = 0
        h_ok = h_bad = hit15 = tot_matches = 0
        errs: List[float] = []

        for bi, row in enumerate(rows[:n_blk]):
            gts = gt_active_per_blk[bi]
            if not gts:
                continue
            is_overlap = len(gts) == 2
            if is_overlap:
                ov_frames += 1
                if abs(row["pan_wide"]) < 0.25:
                    naive_center_collapse += 1
                if row["n_live"] >= 2 and any(u < 0 for u in row["live_u"]) and any(u > 0 for u in row["live_u"]):
                    sep_frames += 1
            preds = [r["deg"] for r in row["resolved"]]
            if preds:
                if is_overlap:
                    any360_frames += 1
                    if len(preds) >= 2:
                        dual360_frames += 1
                for p, gt, e in match_1to1_errors(preds, gts):
                    tot_matches += 1
                    errs.append(e)
                    if e <= 15.0:
                        hit15 += 1
                    if (abs(p) < 90.0) == (abs(gt) < 90.0):
                        h_ok += 1
                    else:
                        h_bad += 1

        results[key] = {
            "description": desc,
            "az_a": az_a,
            "az_b": az_b,
            "gain_b_db": gain_b_db,
            "overlap_frames": ov_frames,
            "naive_pan_center_collapse_pct": round(100.0 * naive_center_collapse / max(1, ov_frames), 1),
            "duet_dual_track_sep_pct": round(100.0 * sep_frames / max(1, ov_frames), 1),
            "any360_overlap_pct": round(100.0 * any360_frames / max(1, ov_frames), 1),
            "dual360_overlap_frames": dual360_frames,
            "matched_360_total": tot_matches,
            "hemi_ok": h_ok,
            "hemi_bad": h_bad,
            "hemi_acc_pct": round(100.0 * h_ok / max(1, h_ok + h_bad), 2),
            "within_15deg_pct": round(100.0 * hit15 / max(1, tot_matches), 1),
            "median_err_deg": round(float(np.median(errs)), 2) if errs else None,
        }
        if key == "dual_fb_0db":
            showcase_trace = {
                "az_a": az_a,
                "az_b": az_b,
                "t_s": [r["t_s"] for r in rows[:n_blk]],
                "naive_pan": [round(r["pan_wide"], 3) for r in rows[:n_blk]],
                "resolved": [r["resolved"] for r in rows[:n_blk]],
                "gt_active": gt_active_per_blk[:n_blk],
            }

    return {"scenarios": results, "showcase_trace": showcase_trace}


# ---------------------------------------------------------------------------
# Experiment 2: 360 Azimuth & Cross-Subject Generalization (12 CIPIC Subjects)
# ---------------------------------------------------------------------------

def _eval_azimuth_sweep(
    hrtfs: Sequence[HorizontalHRTF],
    profile_paths: Sequence[Path],
    bridge: CSharpDspBridge,
    angles_deg: Sequence[float],
    sr: int = 48000,
    head_turn_deg: float = 0.0,
    seed: int = 202,
) -> Dict[str, Any]:
    rng = np.random.default_rng(seed)
    hop = sr // 30
    active_blk = 36 if head_turn_deg != 0.0 else 24  # 1.20 s glance window vs 0.80 s stationary
    gap_blk = 6
    stride = active_blk + gap_blk

    per_angle: Dict[str, Dict[str, Any]] = {}
    all_errs: List[float] = []
    tot_act = tot_res = tot_h_ok = tot_h_bad = tot_15 = 0

    for hrtf, prof_p in zip(hrtfs, profile_paths):
        cfg = make_engine_cfg("visual_compass_overlay" if head_turn_deg != 0.0 else "audio_only_generic", prof_p)
        segments: List[np.ndarray] = []
        yaw_blocks: List[float] = []
        epoch_blocks: List[int] = []
        plan: List[Tuple[float, List[float]]] = []

        for ti_idx, az in enumerate(angles_deg):
            ep_id = ti_idx + 1
            dur_s = active_blk / 30.0
            mono = make_broadband_bed(dur_s, sr, rng)
            if head_turn_deg != 0.0:
                n_samp = active_blk * hop
                # Realistic quick glance: steady 0.20 s -> smooth turn over 0.55 s -> steady hold 0.45 s
                t_s = np.arange(n_samp, dtype=np.float64) / float(sr)
                t_norm = np.clip((t_s - 0.18) / 0.55, 0.0, 1.0)
                yaw_samp = head_turn_deg * (0.5 - 0.5 * np.cos(np.pi * t_norm))
                st = spatialize_moving_yaw(mono[:n_samp], hrtf, float(az), yaw_samp, sr, block_len=hop)
                seg_yaws = [float(yaw_samp[min(n_samp - 1, bi * hop + hop // 2)]) for bi in range(active_blk)]
            else:
                st = hrtf.spatialize(mono[: active_blk * hop], float(az), sr)
                seg_yaws = [0.0] * active_blk
            st *= 0.25 / (float(np.max(np.abs(st))) + 1e-12)
            segments.append(st)
            segments.append(np.zeros((gap_blk * hop, 2), dtype=np.float64))
            yaw_blocks.extend(seg_yaws + [seg_yaws[-1]] * gap_blk)
            epoch_blocks.extend([ep_id] * (active_blk + gap_blk))
            plan.append((float(az), seg_yaws))

        audio = np.vstack(segments)
        packets, _ = bridge.replay(audio, sample_rate=sr)
        rows, _ = run_engine_on_packets(
            packets, cfg,
            yaw_per_block=yaw_blocks[: len(packets)],
            epoch_per_block=epoch_blocks[: len(packets)],
            sr=sr,
        )

        for ti, (world_az, seg_yaws) in enumerate(plan):
            b0 = ti * stride + (16 if head_turn_deg != 0.0 else 4)
            b1 = min(len(rows), ti * stride + active_blk)
            key = f"{world_az:+.0f}"
            st_d = per_angle.setdefault(key, {"az": world_az, "act": 0, "res": 0, "h_ok": 0, "h_bad": 0, "errs": []})
            for bi in range(b0, b1):
                gt_rel = float(wrap_deg(world_az - seg_yaws[bi - ti * stride]))
                st_d["act"] += 1
                tot_act += 1
                if rows[bi]["resolved"]:
                    pred = rows[bi]["resolved"][0]["deg"]
                    e = abs(float(wrap_deg(pred - gt_rel)))
                    st_d["res"] += 1
                    st_d["errs"].append(e)
                    all_errs.append(e)
                    tot_res += 1
                    if e <= 15.0:
                        tot_15 += 1
                    if abs(abs(gt_rel) - 90.0) >= 12.0:
                        if (abs(pred) < 90.0) == (abs(gt_rel) < 90.0):
                            st_d["h_ok"] += 1
                            tot_h_ok += 1
                        else:
                            st_d["h_bad"] += 1
                            tot_h_bad += 1

    angle_summary = {}
    for k, v in per_angle.items():
        angle_summary[k] = {
            "az": v["az"],
            "coverage_pct": round(100.0 * v["res"] / max(1, v["act"]), 1),
            "hemi_acc_pct": round(100.0 * v["h_ok"] / max(1, v["h_ok"] + v["h_bad"]), 1) if (v["h_ok"] + v["h_bad"]) else None,
            "median_err_deg": round(float(np.median(v["errs"])), 2) if v["errs"] else None,
        }
    return {
        "n_subjects": len(hrtfs),
        "active_blocks": tot_act,
        "resolved_blocks": tot_res,
        "coverage_pct": round(100.0 * tot_res / max(1, tot_act), 1),
        "hemi_ok": tot_h_ok,
        "hemi_bad": tot_h_bad,
        "hemi_acc_pct": round(100.0 * tot_h_ok / max(1, tot_h_ok + tot_h_bad), 2),
        "within_15deg_pct": round(100.0 * tot_15 / max(1, tot_res), 1),
        "median_err_deg": round(float(np.median(all_errs)), 2) if all_errs else None,
        "per_angle": angle_summary,
    }


def run_exp2_cipic_generalization(
    test_hrtfs: Sequence[HorizontalHRTF],
    pop_profile: Path,
    matched_profiles: Sequence[Path],
    bridge: CSharpDspBridge,
    sr: int = 48000,
) -> Dict[str, Any]:
    angles = [-155, -145, -135, -120, -65, -55, -45, -35, +35, +45, +55, +65, +120, +135, +145, +155]
    return {
        "stationary_unseen_population": _eval_azimuth_sweep(
            test_hrtfs, [pop_profile] * len(test_hrtfs), bridge, angles, sr=sr, head_turn_deg=0.0, seed=210
        ),
        "stationary_personalized": _eval_azimuth_sweep(
            test_hrtfs, matched_profiles, bridge, angles, sr=sr, head_turn_deg=0.0, seed=220
        ),
        "headturn_22deg_unseen_population": _eval_azimuth_sweep(
            test_hrtfs, [pop_profile] * len(test_hrtfs), bridge, angles, sr=sr, head_turn_deg=22.0, seed=230
        ),
    }


# ---------------------------------------------------------------------------
# Experiment 3: Diffuse Noise SNR Sweep & Perturbation Matrix
# ---------------------------------------------------------------------------

def run_exp3_snr_and_perturbations(
    hrtf: HorizontalHRTF,
    profile_path: Path,
    bridge: CSharpDspBridge,
) -> Dict[str, Any]:
    angles = [-145, -135, -55, -45, +45, +55, +135, +145]
    cfg = make_engine_cfg("audio_only_generic", profile_path)

    def _run_cond(sr: int, snr_db: Optional[float], gain_r_db: float = 0.0, mirror: bool = False, seed: int = 301) -> Dict[str, Any]:
        rng = np.random.default_rng(seed)
        hop = sr // 30
        active_blk = 20
        gap_blk = 5
        stride = active_blk + gap_blk
        segments: List[np.ndarray] = []
        gt_angles: List[float] = []
        for az in angles:
            mono = make_broadband_bed(active_blk / 30.0, sr, rng)[: active_blk * hop]
            st = hrtf.spatialize(mono, float(az), sr)
            st *= 0.25 / (float(np.max(np.abs(st))) + 1e-12)
            if snr_db is not None:
                sig_rms = float(np.sqrt(np.mean(st ** 2))) + 1e-12
                noise = make_diffuse_pink_noise(len(st), sr, rng) * (sig_rms * (10.0 ** (-snr_db / 20.0)))
                st = np.clip(st + noise, -0.98, 0.98)
            if gain_r_db != 0.0:
                st[:, 1] *= 10.0 ** (gain_r_db / 20.0)
            if mirror:
                st = st[:, ::-1].copy()
                gt_angles.append(-float(az))
            else:
                gt_angles.append(float(az))
            segments.append(st)
            segments.append(np.zeros((gap_blk * hop, 2), dtype=np.float64))

        packets, timing = bridge.replay(np.vstack(segments), sample_rate=sr)
        rows, _ = run_engine_on_packets(packets, cfg, sr=sr)
        act = res = h_ok = h_bad = hit15 = 0
        errs: List[float] = []
        for ti, gt in enumerate(gt_angles):
            for bi in range(ti * stride + 4, min(len(rows), ti * stride + active_blk)):
                act += 1
                if rows[bi]["resolved"]:
                    pred = rows[bi]["resolved"][0]["deg"]
                    e = abs(float(wrap_deg(pred - gt)))
                    res += 1
                    errs.append(e)
                    if e <= 15.0:
                        hit15 += 1
                    if (abs(pred) < 90.0) == (abs(gt) < 90.0):
                        h_ok += 1
                    else:
                        h_bad += 1
        return {
            "active_blocks": act,
            "resolved_blocks": res,
            "coverage_pct": round(100.0 * res / max(1, act), 1),
            "hemi_ok": h_ok,
            "hemi_bad": h_bad,
            "hemi_acc_pct": round(100.0 * h_ok / max(1, h_ok + h_bad), 2),
            "within_15deg_pct": round(100.0 * hit15 / max(1, res), 1),
            "median_err_deg": round(float(np.median(errs)), 2) if errs else None,
            "csharp_dsp_p50_ms": timing.get("p50_ms"),
        }

    snr_sweep = {}
    for label, snr in [("clean", None), ("+12dB", 12.0), ("+6dB", 6.0), ("+3dB", 3.0), ("0dB", 0.0)]:
        snr_sweep[label] = _run_cond(48000, snr, seed=310 + (0 if snr is None else int(snr)))

    perturbations = {
        "44.1kHz": _run_cond(44100, None, seed=350),
        "48kHz": _run_cond(48000, None, seed=351),
        "96kHz": _run_cond(96000, None, seed=352),
        "mirror_LR": _run_cond(48000, None, mirror=True, seed=351),
        "gain_R_+1dB": _run_cond(48000, None, gain_r_db=+1.0, seed=353),
        "gain_R_-1dB": _run_cond(48000, None, gain_r_db=-1.0, seed=354),
    }
    return {"snr_sweep": snr_sweep, "perturbations": perturbations}


# ---------------------------------------------------------------------------
# Experiment 4: Strict Negative Controls
# ---------------------------------------------------------------------------

def run_exp4_negatives(profile_path: Path, bridge: CSharpDspBridge, sr: int = 48000) -> Dict[str, Any]:
    rng = np.random.default_rng(404)
    cfg = make_engine_cfg("audio_only_generic", profile_path)

    # 1. Mono folded stereo (L == R)
    mono_sig = make_broadband_step_train(3.0, sr, rng) * 0.30
    mono_st = np.column_stack((mono_sig, mono_sig))
    pk_m, _ = bridge.replay(mono_st, sample_rate=sr)
    rows_m, _ = run_engine_on_packets(pk_m, cfg, sr=sr)
    mono_false = sum(1 for r in rows_m if r["resolved"])

    # 2. Zero-IPD pure amplitude-panned stereo (+3, +6, +9, +12, +15 dB, zero phase delay)
    hop = sr // 30
    segs = []
    for ild_db in (3.0, 6.0, 9.0, 12.0, 15.0):
        x = make_broadband_bed(0.70, sr, rng) * 0.25
        g_l = 10.0 ** (-ild_db / 40.0)
        g_r = 10.0 ** (+ild_db / 40.0)
        segs.append(np.column_stack((x * g_l, x * g_r)))
        segs.append(np.zeros((4 * hop, 2), dtype=np.float64))
    pk_z, _ = bridge.replay(np.vstack(segs), sample_rate=sr)
    rows_z, _ = run_engine_on_packets(pk_z, cfg, sr=sr)
    zero_ipd_false = sum(1 for r in rows_z if r["resolved"])

    # 3. Centered broadband self-audio burst (high-RMS centered percussive impulses)
    bursts = make_broadband_step_train(3.0, sr, rng, cadence_s=0.11, step_ms=70.0) * 0.65
    # Add mild symmetrical stereo reverb tail
    rev_l = np.convolve(bursts, np.exp(-np.arange(800) / 180.0) * rng.standard_normal(800) * 0.015, mode="same")
    rev_r = np.convolve(bursts, np.exp(-np.arange(800) / 180.0) * rng.standard_normal(800) * 0.015, mode="same")
    self_st = np.clip(np.column_stack((bursts + rev_l, bursts + rev_r)), -0.98, 0.98)
    pk_s, _ = bridge.replay(self_st, sample_rate=sr)
    rows_s, _ = run_engine_on_packets(pk_s, cfg, sr=sr)
    self_false = sum(1 for r in rows_s if r["resolved"])

    # 4. Non-compass synthetic UI / desktop frames (60 diverse frames)
    cfg_mm = fce.load_config(profile="visual_compass_overlay")
    cal = MinimapAutoCalibrator(cfg_mm)
    bezel = AdaptiveBezelGate(cfg_mm)
    exp_g = ExposureGate(cfg_mm)
    non_mm_locks = 0
    n_non_mm = 60
    for i in range(n_non_mm):
        img = np.zeros((400, 400, 3), dtype=np.uint8)
        mode = i % 5
        if mode == 0:  # Dark desktop with rectangular window borders
            img[:] = (24, 28, 36)
            img[50:350, 50:350] = (46, 52, 64)
            img[50:54, 50:350] = (200, 205, 215)
        elif mode == 1:  # Bright white flash / solid light window
            img[:] = (245, 245, 248)
        elif mode == 2:  # Rectangular settings/menu panel with horizontal bars
            img[:] = (18, 22, 28)
            for row_y in range(40, 360, 26):
                img[row_y : row_y + 10, 40:360] = (140, 145, 152)
        elif mode == 3:  # Random colorful gradient (video / browser page)
            yy, xx = np.mgrid[0:400, 0:400]
            img[:, :, 0] = ((xx + i * 7) % 255).astype(np.uint8)
            img[:, :, 1] = ((yy + i * 11) % 255).astype(np.uint8)
            img[:, :, 2] = 120
        else:  # Solid dark noise (no floorplan walls)
            img[:] = rng.integers(10, 35, size=(400, 400, 3), dtype=np.uint8)
        roi = cal.calibrate(img, prior=(200.0, 200.0, 118.0), search_radius_px=18)
        if roi.calibrated and exp_g.accepts(exp_g.measure(img)):
            tr = create_overlay_immune_tracker(cfg_mm, allow_rekey=True)
            tr.seed(img, cx=int(round(roi.cx)), cy=int(round(roi.cy)), radius=int(round(roi.r_inner)))
            if tr.last_feature_std >= 0.25 and tr.last_wall_score >= float(cfg_mm["minimap"]["wall_structure_min"]):
                non_mm_locks += 1

    return {
        "mono_fold": {"false_360": mono_false, "total_blocks": len(rows_m)},
        "zero_ipd_stereo": {"false_360": zero_ipd_false, "total_blocks": len(rows_z)},
        "centered_self_audio": {"false_360": self_false, "total_blocks": len(rows_s)},
        "non_minimap_ui_frames": {"false_locks": non_mm_locks, "total_frames": n_non_mm},
    }


# ---------------------------------------------------------------------------
# Experiment 5: Overlay-Immune Visual Minimap Tracking & End-to-End Latency
# ---------------------------------------------------------------------------

def _make_procedural_floorplan(size: int = 512) -> np.ndarray:
    """Create a 100% original subtle neutral-gray architectural floorplan with realistic thin walls."""
    img = np.full((size, size, 3), 38, dtype=np.uint8)
    rooms = [
        (90, 90, 220, 195), (210, 120, 360, 210), (130, 190, 240, 370),
        (230, 270, 410, 365), (320, 130, 425, 290), (85, 280, 185, 420),
    ]
    for x0, y0, x1, y1 in rooms:
        img[y0:y1, x0:x1] = (86, 90, 95)
    # Realistic subtle 2-3 px walls (moderate contrast, easily overwhelmed by bright white HUD rings)
    for x0, y0, x1, y1 in rooms:
        img[y0 : y0 + 3, x0:x1] = (146, 150, 154)
        img[y1 - 3 : y1, x0:x1] = (146, 150, 154)
        img[y0:y1, x0 : x0 + 3] = (146, 150, 154)
        img[y0:y1, x1 - 3 : x1] = (146, 150, 154)
    img[140:185, 205:230] = (86, 90, 95)
    img[190:215, 165:210] = (86, 90, 95)
    img[270:320, 225:255] = (86, 90, 95)
    img[215:245, 265:295] = (150, 154, 158)
    img[145:165, 305:345] = (150, 154, 158)
    img[310:345, 145:175] = (150, 154, 158)
    for k in range(110):
        xx = 120 + k
        yy = 115 + int(k * 0.65)
        img[yy : yy + 3, xx : xx + 3] = (156, 160, 164)
    return img


def _render_minimap_frame(
    floorplan: np.ndarray,
    yaw_cw_deg: float,
    add_concentric_overlay: bool = False,
    out_size: int = 280,
    r_outer: int = 126,
) -> np.ndarray:
    """Render a circular rotating minimap frame (CCW rotation = +yaw_cw) with optional HUD rings."""
    from PIL import Image, ImageDraw

    pil = Image.fromarray(floorplan)
    rot = pil.rotate(float(yaw_cw_deg), resample=Image.BILINEAR, center=(256, 256))
    cx_f, cy_f = 256, 256
    half = out_size // 2
    crop = rot.crop((cx_f - half, cy_f - half, cx_f + half, cy_f + half))

    frame = np.full((out_size, out_size, 3), 16, dtype=np.uint8)
    arr = np.asarray(crop)
    yy, xx = np.mgrid[0:out_size, 0:out_size]
    rr = np.hypot(xx - half, yy - half)
    inside = rr <= (r_outer - 2)
    bezel = (rr >= r_outer - 2) & (rr <= r_outer + 2)
    frame[inside] = arr[inside]
    frame[bezel] = (178, 184, 190)

    if add_concentric_overlay:
        # Heavy static white/green/red concentric rangefinder HUD rings + subtle translucent FOV cone + center icon
        pil_o = Image.fromarray(frame).convert("RGBA")
        ov = Image.new("RGBA", (out_size, out_size), (0, 0, 0, 0))
        dr = ImageDraw.Draw(ov)
        # Subtle translucent orientation sector
        dr.polygon([(half, half), (half - 26, half - 56), (half + 26, half - 56)], fill=(230, 238, 245, 36))
        # Bright static concentric ring overlay distractors (pure white chroma=0 + colored rings)
        for rad, col, w in (
            (28, (252, 252, 252, 235), 3),
            (50, (252, 252, 252, 235), 3),
            (74, (250, 250, 250, 235), 3),
            (96, (248, 248, 248, 235), 3),
            (62, (60, 245, 95, 220), 3),
            (85, (245, 65, 65, 220), 3),
        ):
            dr.ellipse((half - rad, half - rad, half + rad, half + rad), outline=col, width=w)
        # Static center reference marker (inside r < 14 px)
        dr.ellipse((half - 9, half - 9, half + 9, half + 9), fill=(255, 255, 255, 255))
        frame = np.asarray(Image.alpha_composite(pil_o, ov).convert("RGB"))
    return frame


def run_exp5_overlay_and_latency(
    hrtf: HorizontalHRTF,
    profile_path: Path,
    bridge: CSharpDspBridge,
    sr: int = 48000,
) -> Dict[str, Any]:
    cfg_mm = fce.load_config(profile="visual_compass_overlay")
    floorplan = _make_procedural_floorplan(512)
    n_frames = 180  # 6.0 s @ 30 Hz
    t_arr = np.arange(n_frames, dtype=np.float64) / 30.0
    # Smooth realistic camera sweeps: 0 -> +135 deg -> -45 deg
    gt_yaw = 90.0 * np.sin(2.0 * np.pi * t_arr / 6.0) + 45.0 * (1.0 - np.cos(np.pi * t_arr / 6.0))
    gt_yaw -= gt_yaw[0]

    overlay_results: Dict[str, Any] = {}
    minimap_lat_ms: List[float] = []

    for cond_name, with_overlay in [("clean_minimap", False), ("concentric_overlay_distractor", True)]:
        frames = [_render_minimap_frame(floorplan, float(y), add_concentric_overlay=with_overlay) for y in gt_yaw]

        for tr_name, make_tr in [
            ("naive_tracker", lambda: MapRotationTracker(allow_rekey=True)),
            ("overlay_immune_tracker", lambda: create_overlay_immune_tracker(cfg_mm, allow_rekey=True)),
        ]:
            tr = make_tr()
            tr.seed(frames[0], cx=140, cy=140, radius=118)
            locks = 0
            errs: List[float] = []
            est_series: List[Optional[float]] = [0.0]
            for i in range(1, n_frames):
                t0 = time.perf_counter()
                res = tr.process(frames[i], float(t_arr[i]), cx=140, cy=140, radius=118)
                dt = (time.perf_counter() - t0) * 1000.0
                if tr_name == "overlay_immune_tracker" and with_overlay:
                    minimap_lat_ms.append(dt)
                if res.unwrapped_yaw_deg is not None:
                    locks += 1
                    est = tracker_yaw_to_clockwise_listener_yaw(res.unwrapped_yaw_deg)
                    est_series.append(round(est, 2))
                    errs.append(abs(float(wrap_deg(est - gt_yaw[i]))))
                else:
                    est_series.append(None)

            overlay_results[f"{cond_name}__{tr_name}"] = {
                "lock_rate_pct": round(100.0 * locks / (n_frames - 1), 1),
                "median_err_deg": round(float(np.median(errs)), 3) if errs else None,
                "p95_err_deg": round(float(np.percentile(errs, 95)), 3) if errs else None,
                "gt_yaw": [round(float(y), 2) for y in gt_yaw] if (with_overlay and tr_name == "overlay_immune_tracker") else None,
                "est_yaw": est_series if with_overlay else None,
            }

    # Measure real C# DSP + Python fusion latencies on a 10 s dual-source stream (300 blocks)
    rng = np.random.default_rng(505)
    s_a = hrtf.spatialize(make_broadband_step_train(10.0, sr, rng, cadence_s=0.33), -45.0, sr)
    s_b = hrtf.spatialize(make_broadband_step_train(10.0, sr, rng, cadence_s=0.37), +135.0, sr)
    mix = np.clip(0.22 * s_a / (np.max(np.abs(s_a)) + 1e-12) + 0.22 * s_b / (np.max(np.abs(s_b)) + 1e-12), -0.98, 0.98)
    packets, csharp_timing = bridge.replay(mix, sample_rate=sr)
    cfg_ao = make_engine_cfg("audio_only_generic", profile_path)
    _, py_fusion_ms = run_engine_on_packets(packets, cfg_ao, sr=sr)

    def _pcts(vals: List[float]) -> Dict[str, float]:
        arr = np.asarray(vals, dtype=np.float64)
        return {
            "mean_ms": round(float(arr.mean()), 3),
            "p50_ms": round(float(np.percentile(arr, 50)), 3),
            "p95_ms": round(float(np.percentile(arr, 95)), 3),
            "p99_ms": round(float(np.percentile(arr, 99)), 3),
        }

    return {
        "overlay_tracking": overlay_results,
        "latency": {
            "csharp_stft_duet_33ms_block": csharp_timing,
            "python_fusion_audio_only": _pcts(py_fusion_ms),
            "python_overlay_immune_minimap": _pcts(minimap_lat_ms),
            "budget_30hz_ms": 33.33,
        },
    }


# ---------------------------------------------------------------------------
# Main CLI entry
# ---------------------------------------------------------------------------

def main() -> int:
    ap = argparse.ArgumentParser(description="Run Fairy.StereoDirection reproducible 5-suite benchmark")
    ap.add_argument("--cipic-dir", type=Path, default=DEFAULT_CACHE_DIR, help="Directory with CIPIC subject_*_hrir_final.mat files")
    ap.add_argument("--download-cipic", action="store_true", help="Download public 12-subject CIPIC HRIR files into benchmark/.cache/cipic/")
    ap.add_argument("--synthetic-only", action="store_true", help="Run strictly offline using built-in MIT analytical HRTF (no CIPIC files needed)")
    ap.add_argument("--out-dir", type=Path, default=RESULTS_DIR)
    args = ap.parse_args()

    t_all = time.perf_counter()
    bridge = CSharpDspBridge()
    cache_prof_dir = BENCH_DIR / ".cache" / "profiles"
    cache_prof_dir.mkdir(parents=True, exist_ok=True)

    use_cipic = not args.synthetic_only
    if use_cipic:
        if args.download_cipic:
            fetch_cipic(args.cipic_dir)
        have_all = all((args.cipic_dir / f"subject_{sid}_hrir_final.mat").is_file() for sid in TRAIN_SUBJECTS + TEST_SUBJECTS)
        if not have_all:
            print(f"[INFO] CIPIC files not found in {args.cipic_dir}; falling back to built-in MIT analytical HRTF.")
            print("       Pass --download-cipic or --cipic-dir <path> to benchmark on 12 real human CIPIC subjects.")
            use_cipic = False

    if use_cipic:
        dataset_label = "UC Davis CIPIC Real Human HRTF (6 train / 6 strictly unseen held-out subjects)"
        print(f"=== Loading 12 Real Human CIPIC Subjects from {args.cipic_dir} ===")
        train_hrtfs = [load_cipic_subject(args.cipic_dir / f"subject_{s}_hrir_final.mat", f"cipic_{s}") for s in TRAIN_SUBJECTS]
        test_hrtfs = [load_cipic_subject(args.cipic_dir / f"subject_{s}_hrir_final.mat", f"cipic_{s}") for s in TEST_SUBJECTS]
        pop_prof = cache_prof_dir / "cipic_train6_profile.json"
        print("Building 28-band population profile on 6 training subjects (003..012)...")
        build_profile_json(train_hrtfs, bridge, pop_prof, f"CIPIC train ({','.join(TRAIN_SUBJECTS)})")
        matched_profs = []
        print("Building personalized profiles for 6 held-out subjects (015..021)...")
        for h in test_hrtfs:
            mp = cache_prof_dir / f"{h.name}_profile.json"
            build_profile_json([h], bridge, mp, f"CIPIC personalized ({h.name})")
            matched_profs.append(mp)
        primary_hrtf = test_hrtfs[1] if len(test_hrtfs) > 1 else test_hrtfs[0]
        primary_prof = matched_profs[1] if len(matched_profs) > 1 else matched_profs[0]
    else:
        dataset_label = "Built-in MIT Analytical Woodworth-Schlosberg + Pinna-Notch HRTF (offline mode)"
        print(f"=== Running Offline Analytical Synthetic HRTF Mode ===")
        train_hrtfs = [build_synthetic_analytical_hrtf(sr=48000, seed=s) for s in (0, 1, 2)]
        test_hrtfs = [build_synthetic_analytical_hrtf(sr=48000, seed=s) for s in (10, 11, 12)]
        pop_prof = cache_prof_dir / "synthetic_pop_profile.json"
        build_profile_json(train_hrtfs, bridge, pop_prof, "Synthetic analytical train")
        matched_profs = []
        for h in test_hrtfs:
            mp = cache_prof_dir / f"{h.name}_profile.json"
            build_profile_json([h], bridge, mp, f"Synthetic personalized ({h.name})")
            matched_profs.append(mp)
        primary_hrtf = test_hrtfs[1] if len(test_hrtfs) > 1 else test_hrtfs[0]
        primary_prof = matched_profs[1] if len(matched_profs) > 1 else matched_profs[0]

    print("[1/5] Running Exp 1: Single-Source Panning vs STFT-DUET + CASA Glimpse 360...")
    exp1 = run_exp1_multisource(primary_hrtf, primary_prof, bridge)

    print("[2/5] Running Exp 2: 360 Azimuth & Cross-Subject Generalization...")
    exp2 = run_exp2_cipic_generalization(test_hrtfs, pop_prof, matched_profs, bridge)

    print("[3/5] Running Exp 3: Diffuse Noise SNR Sweep & Perturbation Matrix...")
    exp3 = run_exp3_snr_and_perturbations(primary_hrtf, primary_prof, bridge)

    print("[4/5] Running Exp 4: Strict Negative Controls...")
    exp4 = run_exp4_negatives(primary_prof, bridge)

    print("[5/5] Running Exp 5: Overlay-Immune Minimap Tracking & End-to-End Latency...")
    exp5 = run_exp5_overlay_and_latency(primary_hrtf, primary_prof, bridge)

    elapsed_s = round(time.perf_counter() - t_all, 2)
    summary = {
        "benchmark_version": "1.0.0",
        "dataset": dataset_label,
        "used_real_cipic": use_cipic,
        "elapsed_s": elapsed_s,
        "exp1_multisource": exp1,
        "exp2_generalization": exp2,
        "exp3_snr_perturbations": exp3,
        "exp4_negatives": exp4,
        "exp5_overlay_latency": exp5,
    }

    args.out_dir.mkdir(parents=True, exist_ok=True)
    out_json = args.out_dir / "summary.json"
    out_json.write_text(json.dumps(summary, indent=2, ensure_ascii=False), encoding="utf-8")

    # Compact console summary
    print(f"\n=== Benchmark Complete ({elapsed_s:.2f}s) -> {out_json} ===")
    for k, v in exp1["scenarios"].items():
        print(f"  Exp1 {k:18s}: naive_collapse={v['naive_pan_center_collapse_pct']:5.1f}% | DUET_sep={v['duet_dual_track_sep_pct']:5.1f}% | any360={v['any360_overlap_pct']:5.1f}% | dual360={v['dual360_overlap_frames']:2d} | hemi={v['hemi_ok']}/{v['hemi_ok']+v['hemi_bad']} ({v['hemi_acc_pct']}%) | med={v['median_err_deg']}°")
    for k, v in exp2.items():
        print(f"  Exp2 {k:32s}: cov={v['coverage_pct']:5.1f}% | hemi={v['hemi_ok']}/{v['hemi_ok']+v['hemi_bad']} ({v['hemi_acc_pct']}%) | <=15°={v['within_15deg_pct']}% | med={v['median_err_deg']}°")
    for k, v in exp3["snr_sweep"].items():
        print(f"  Exp3 SNR {k:6s}: cov={v['coverage_pct']:5.1f}% | hemi={v['hemi_ok']}/{v['hemi_ok']+v['hemi_bad']} ({v['hemi_acc_pct']}%) | med={v['median_err_deg']}°")
    for k, v in exp3["perturbations"].items():
        print(f"  Exp3 Perturb {k:11s}: cov={v['coverage_pct']:5.1f}% | hemi={v['hemi_ok']}/{v['hemi_ok']+v['hemi_bad']} ({v['hemi_acc_pct']}%) | med={v['median_err_deg']}°")
    print(f"  Exp4 Negatives: mono={exp4['mono_fold']['false_360']}/{exp4['mono_fold']['total_blocks']} | zeroIPD={exp4['zero_ipd_stereo']['false_360']}/{exp4['zero_ipd_stereo']['total_blocks']} | selfAudio={exp4['centered_self_audio']['false_360']}/{exp4['centered_self_audio']['total_blocks']} | nonMinimapUI={exp4['non_minimap_ui_frames']['false_locks']}/{exp4['non_minimap_ui_frames']['total_frames']}")
    ov = exp5["overlay_tracking"]
    print(f"  Exp5 Overlay (distractor): naive={ov['concentric_overlay_distractor__naive_tracker']['lock_rate_pct']}% (med={ov['concentric_overlay_distractor__naive_tracker']['median_err_deg']}°) -> immune={ov['concentric_overlay_distractor__overlay_immune_tracker']['lock_rate_pct']}% (med={ov['concentric_overlay_distractor__overlay_immune_tracker']['median_err_deg']}°)")
    lat = exp5["latency"]
    print(f"  Exp5 Latency: C# DSP p50={lat['csharp_stft_duet_33ms_block']['p50_ms']:.2f}ms (p95={lat['csharp_stft_duet_33ms_block']['p95_ms']:.2f}ms) | Py fusion p50={lat['python_fusion_audio_only']['p50_ms']:.2f}ms (p95={lat['python_fusion_audio_only']['p95_ms']:.2f}ms) | Minimap p50={lat['python_overlay_immune_minimap']['p50_ms']:.2f}ms (p95={lat['python_overlay_immune_minimap']['p95_ms']:.2f}ms)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
