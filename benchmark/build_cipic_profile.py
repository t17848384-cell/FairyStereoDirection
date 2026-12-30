#!/usr/bin/env python3
"""Build a 28-band binaural calibration profile (format=1) through the production C# DSP.

Works with any HorizontalHRTF bank:
  - Public UC Davis CIPIC HRIR subjects (train split: 003,008,009,010,011,012)
  - Built-in MIT analytical Woodworth-Schlosberg + pinna-notch HRTF (zero downloads)

Because excitation probes are processed by the exact C# MultiSourceDecomposer, the
resulting 28-band [ILD, Re(coh), Im(coh)] templates align bin-for-bin with live runtime.
"""
from __future__ import annotations

import argparse
import io
import json
from pathlib import Path
import sys
from typing import Dict, List, Sequence

import numpy as np

BENCH_DIR = Path(__file__).resolve().parent
REPO_ROOT = BENCH_DIR.parent
sys.path.insert(0, str(REPO_ROOT / "Engine"))
sys.path.insert(0, str(BENCH_DIR))

import binaural  # noqa: E402
from ipc_shm import ShmFrontBackPublisher  # noqa: E402
from hrtf_io import (  # noqa: E402
    CSharpDspBridge,
    HorizontalHRTF,
    build_synthetic_analytical_hrtf,
    load_cipic_subject,
    make_packet_reader,
)
from fetch_cipic import DEFAULT_CACHE_DIR, TRAIN_SUBJECTS  # noqa: E402

CORE_ANGLES = [42, 45, 48, 51, 54, 57, 60, 63, 66, 69, 72, 135, 138, 141, 144, 147, 150, 153, 156]
CROSSING_ANGLES = [32, 36, 40, 46, 52, 58, 64, 70, 76, 82, 88, 90, 92, 98, 104, 110, 116, 122, 128, 134, 140]
EXT_ANGLES = [float(a) for a in range(10, 175, 5)]  # 10..170 step 5 (33 angles)


def _pinkish_probe(n_samples: int, sr: int, rng: np.random.Generator) -> np.ndarray:
    """Broadband probe with smooth 1/f^0.35 spectral tilt covering 150 Hz .. 16 kHz."""
    w = rng.standard_normal(n_samples)
    spec = np.fft.rfft(w)
    freqs = np.fft.rfftfreq(n_samples, d=1.0 / sr)
    tilt = np.where(freqs >= 140.0, (np.maximum(freqs, 140.0) / 1000.0) ** (-0.35), 0.0)
    tilt *= np.where(freqs <= 16500.0, 1.0, 0.0)
    x = np.fft.irfft(spec * tilt, n=n_samples)
    x /= (float(np.max(np.abs(x))) + 1e-12)
    return x


def measure_hrtf_features(
    hrtfs: Sequence[HorizontalHRTF],
    angles_abs: Sequence[float],
    bridge: CSharpDspBridge,
    sr: int = 48000,
    seed: int = 20261230,
) -> Dict[float, np.ndarray]:
    """Measure folded (N_obs, 28, 3) binaural feature tensors per |azimuth| via production C# DSP."""
    hop = sr // 30
    active_blocks = 12
    gap_blocks = 4
    stride_blocks = active_blocks + gap_blocks
    rng = np.random.default_rng(seed)
    pub = make_packet_reader()

    obs_by_angle: Dict[float, List[np.ndarray]] = {float(a): [] for a in angles_abs}

    for hrtf in hrtfs:
        segments: List[np.ndarray] = []
        meta_plan: List[tuple] = []  # (abs_angle, side)
        for ang in angles_abs:
            for side in (1, -1):
                mono = _pinkish_probe(active_blocks * hop, sr, rng)
                stereo = hrtf.spatialize(mono, float(side * ang), sr)
                peak = float(np.max(np.abs(stereo))) + 1e-12
                stereo = stereo * (0.28 / peak)
                segments.append(stereo)
                segments.append(np.zeros((gap_blocks * hop, 2), dtype=np.float64))
                meta_plan.append((float(ang), int(side)))
        audio = np.vstack(segments)
        packets, _ = bridge.replay(audio, sample_rate=sr)

        for seg_idx, (ang, side) in enumerate(meta_plan):
            b0 = seg_idx * stride_blocks + 3  # skip attack settling
            b1 = min(len(packets), seg_idx * stride_blocks + active_blocks - 1)
            for bi in range(b0, b1):
                pub._mm = io.BytesIO(packets[bi].tobytes())
                s3 = pub.read_slot3_multitrack()
                if not s3:
                    continue
                live = [t for t in s3["tracks"] if float(t.get("rms", 0.0)) >= 0.0026 and t.get("bands") is not None]
                if not live:
                    continue
                tr = max(live, key=lambda t: float(t["rms"]))
                bands = binaural.validate_bands(tr["bands"])
                if bands is None:
                    continue
                feat = binaural.features(bands, side=side, channel_bias_db=0.0)
                obs_by_angle[ang].append(feat)

    return {a: (np.stack(v, axis=0) if v else np.zeros((1, binaural.BANDS, 3))) for a, v in obs_by_angle.items()}


def _aggregate_bank(obs: Dict[float, np.ndarray], angles: Sequence[float]) -> tuple:
    meds = []
    stds = []
    for a in angles:
        arr = obs[float(a)]  # (N, 28, 3)
        med = np.median(arr, axis=0)
        # Re-normalize cross-phase slightly only if median magnitude > 1.0
        mag = np.sqrt(med[:, 1] ** 2 + med[:, 2] ** 2)
        over = mag > 0.995
        if np.any(over):
            med[over, 1] *= 0.995 / mag[over]
            med[over, 2] *= 0.995 / mag[over]
        sd = np.std(arr, axis=0)
        meds.append(np.round(med, 4).tolist())
        stds.append(np.round(np.maximum(sd, 0.08), 4).tolist())
    return meds, stds


def build_profile_json(
    hrtfs: Sequence[HorizontalHRTF],
    bridge: CSharpDspBridge,
    out_path: Path,
    source_label: str,
    sr: int = 48000,
) -> Dict:
    all_unique = sorted(set([float(a) for a in CORE_ANGLES] + [float(a) for a in CROSSING_ANGLES] + EXT_ANGLES))
    obs = measure_hrtf_features(hrtfs, all_unique, bridge=bridge, sr=sr)

    core_tpl, _ = _aggregate_bank(obs, CORE_ANGLES)
    cross_tpl, _ = _aggregate_bank(obs, CROSSING_ANGLES)
    ext_tpl, ext_std = _aggregate_bank(obs, EXT_ANGLES)

    # Rear phase reference around 150-155 deg
    idx_155 = EXT_ANGLES.index(155.0)
    et_155 = np.asarray(ext_tpl[idx_155], dtype=np.float64)
    rear_phase = np.round(np.arctan2(et_155[:, 2], et_155[:, 1]), 4).tolist()

    payload = {
        "format": 1,
        "source": source_label,
        "sample_rate_hz": int(sr),
        "angles": CORE_ANGLES,
        "templates": core_tpl,
        "crossing": {
            "angles": CROSSING_ANGLES,
            "templates": cross_tpl,
        },
        "extended": {
            "angles": EXT_ANGLES,
            "templates": ext_tpl,
            "stds": ext_std,
            "rear_phase": rear_phase,
        },
    }
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(payload, separators=(",", ":")), encoding="utf-8")
    # Immediately validate against production BinauralProfile loader
    prof = binaural.BinauralProfile(out_path)
    assert prof.ext_templates is not None and prof.ext_templates.shape == (len(EXT_ANGLES), binaural.BANDS, 3)
    return payload


def main() -> int:
    ap = argparse.ArgumentParser(description="Build 28-band binaural calibration JSON via production C# DSP")
    ap.add_argument("--mode", choices=["cipic", "synthetic"], default="cipic")
    ap.add_argument("--cipic-dir", type=Path, default=DEFAULT_CACHE_DIR)
    ap.add_argument("--subjects", nargs="+", default=list(TRAIN_SUBJECTS))
    ap.add_argument("--out", type=Path, required=True)
    ap.add_argument("--sr", type=int, default=48000)
    args = ap.parse_args()

    bridge = CSharpDspBridge()
    if args.mode == "synthetic":
        hrtfs = [build_synthetic_analytical_hrtf(sr=args.sr, seed=0)]
        label = "MIT analytical Woodworth-Schlosberg + pinna-notch model"
    else:
        hrtfs = []
        for sid in args.subjects:
            p = args.cipic_dir / f"subject_{sid}_hrir_final.mat"
            if not p.is_file():
                raise FileNotFoundError(f"Missing CIPIC subject file: {p}. Run benchmark/fetch_cipic.py first.")
            hrtfs.append(load_cipic_subject(p, subject_id=f"cipic_{sid}"))
        label = f"CIPIC HRTF train subjects ({','.join(args.subjects)})"

    build_profile_json(hrtfs, bridge=bridge, out_path=args.out, source_label=label, sr=args.sr)
    print(f"Built & validated 28-band binaural profile: {args.out} ({args.out.stat().st_size:,} B) [{label}]")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
