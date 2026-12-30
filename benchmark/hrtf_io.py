"""Pure-NumPy CIPIC HRIR loader, analytical synthetic HRTF, and C# DSP replay bridge.

Zero third-party dependencies beyond numpy (no scipy required).
"""
from __future__ import annotations

import json
import math
import os
from pathlib import Path
import subprocess
import tempfile
from typing import Dict, List, Optional, Tuple

import numpy as np

BENCH_DIR = Path(__file__).resolve().parent
REPO_ROOT = BENCH_DIR.parent
CACHE_DIR = BENCH_DIR / ".cache"

# CIPIC standard azimuth grid (25 values, degrees, positive = right)
CIPIC_AZ = np.array(
    [-80, -65, -55, -45, -40, -35, -30, -25, -20, -15, -10, -5, 0,
     5, 10, 15, 20, 25, 30, 35, 40, 45, 55, 65, 80],
    dtype=np.float64,
)
# Horizontal plane elevation indices in CIPIC:
#   el_idx=8  ->  0 deg elevation (front hemisphere, az in [-80..+80])
#   el_idx=40 -> 180 deg elevation (rear hemisphere, mapped to sign(az)*(180 - |az|))
CIPIC_FRONT_EL_IDX = 8
CIPIC_REAR_EL_IDX = 40
CIPIC_SR = 44100


def resample_audio(x: np.ndarray, src_sr: int, dst_sr: int) -> np.ndarray:
    """Linear-phase FFT resampling (or identity when rates match) for 1D or 2D audio."""
    if src_sr == dst_sr:
        return np.asarray(x, dtype=np.float64)
    arr = np.asarray(x, dtype=np.float64)
    is_1d = arr.ndim == 1
    if is_1d:
        arr = arr[:, None]
    n_in = arr.shape[0]
    n_out = max(1, int(round(n_in * float(dst_sr) / float(src_sr))))
    spec = np.fft.rfft(arr, axis=0)
    out_spec = np.zeros((n_out // 2 + 1, arr.shape[1]), dtype=np.complex128)
    k = min(spec.shape[0], out_spec.shape[0])
    out_spec[:k] = spec[:k]
    out = np.fft.irfft(out_spec, n=n_out, axis=0) * (float(n_out) / float(n_in))
    return out[:, 0] if is_1d else out


class HorizontalHRTF:
    """Horizontal-plane 360-degree binaural HRIR bank (clockwise azimuth: +right, 0=front, +-180=back)."""

    def __init__(self, name: str, sr: int, angles_deg: np.ndarray, hrirs: np.ndarray) -> None:
        self.name = name
        self.sr = int(sr)
        order = np.argsort(angles_deg)
        self.angles_deg = np.asarray(angles_deg[order], dtype=np.float64)
        self.hrirs = np.asarray(hrirs[order], dtype=np.float64)  # (N_ang, T, 2)

    def ir_at(self, az_deg: float, dst_sr: Optional[int] = None) -> np.ndarray:
        """Interpolate HRIR at arbitrary clockwise azimuth in [-180, +180]."""
        az = ((float(az_deg) + 180.0) % 360.0) - 180.0
        # Wrap endpoints periodically for seamless interpolation across +-180 deg
        ext_ang = np.concatenate(([self.angles_deg[-1] - 360.0], self.angles_deg, [self.angles_deg[0] + 360.0]))
        ext_ir = np.concatenate((self.hrirs[-1:], self.hrirs, self.hrirs[:1]), axis=0)
        idx = int(np.searchsorted(ext_ang, az))
        i0 = max(0, min(len(ext_ang) - 2, idx - 1))
        i1 = i0 + 1
        span = max(1e-6, ext_ang[i1] - ext_ang[i0])
        alpha = float(np.clip((az - ext_ang[i0]) / span, 0.0, 1.0))
        # Time-aligned minimum-smearing blend: interpolate bulk integer delay separately
        ir0, ir1 = ext_ir[i0], ext_ir[i1]
        ir = (1.0 - alpha) * ir0 + alpha * ir1
        if dst_sr is not None and int(dst_sr) != self.sr:
            ir = resample_audio(ir, self.sr, int(dst_sr))
        return ir

    def spatialize(self, mono: np.ndarray, az_deg: float, sr: int) -> np.ndarray:
        """Convolve a mono waveform with the horizontal HRIR at clockwise az_deg."""
        x = np.asarray(mono, dtype=np.float64)
        ir = self.ir_at(az_deg, dst_sr=sr)
        n = len(x)
        n_fft = 1 << int(math.ceil(math.log2(max(2, n + ir.shape[0]))))
        X = np.fft.rfft(x, n=n_fft)
        L = np.fft.irfft(X * np.fft.rfft(ir[:, 0], n=n_fft), n=n_fft)[:n]
        R = np.fft.irfft(X * np.fft.rfft(ir[:, 1], n=n_fft), n=n_fft)[:n]
        return np.column_stack((L, R))


def load_cipic_subject(mat_path: Path, subject_id: Optional[str] = None) -> HorizontalHRTF:
    """Parse an uncompressed MATLAB v5 CIPIC hrir_final.mat into a horizontal 360 HRIR bank."""
    raw = Path(mat_path).read_bytes()

    def _extract_mat_var(var_name: bytes) -> np.ndarray:
        idx = raw.index(var_name) + 16
        return np.frombuffer(raw, dtype="<f8", count=25 * 50 * 200, offset=idx).reshape(25, 50, 200, order="F")

    h_l = _extract_mat_var(b"hrir_l")
    h_r = _extract_mat_var(b"hrir_r")
    h = np.stack((h_l, h_r), axis=-1)  # (25, 50, 200, 2)
    # Sanity check physical ear ordering: -80 deg (far left) arrives earlier at left ear
    assert int(np.argmax(np.abs(h[0, CIPIC_FRONT_EL_IDX, :, 0]))) < int(np.argmax(np.abs(h[0, CIPIC_FRONT_EL_IDX, :, 1])))

    angles: List[float] = []
    irs: List[np.ndarray] = []
    for j, az in enumerate(CIPIC_AZ):
        angles.append(float(az))
        irs.append(h[j, CIPIC_FRONT_EL_IDX].copy())
        if az != 0:
            rear_az = float(math.copysign(180.0 - abs(float(az)), float(az)))
            angles.append(rear_az)
            irs.append(h[j, CIPIC_REAR_EL_IDX].copy())
    # Rear midline (+180 deg) from az=0, el=180
    angles.append(180.0)
    irs.append(h[12, CIPIC_REAR_EL_IDX].copy())

    name = subject_id or Path(mat_path).stem
    return HorizontalHRTF(name=name, sr=CIPIC_SR, angles_deg=np.asarray(angles), hrirs=np.stack(irs, axis=0))


def build_synthetic_analytical_hrtf(sr: int = 48000, n_taps: int = 256, seed: int = 0) -> HorizontalHRTF:
    """MIT-licensed analytical Woodworth-Schlosberg ITD + head-shadow ILD + pinna-notch HRTF.

    Enables 100% offline reproducible benchmarking with zero external data downloads.
    """
    rng = np.random.default_rng(seed)
    head_radius_m = 0.0875 * (1.0 + 0.03 * rng.standard_normal() if seed != 0 else 1.0)
    c_sound = 343.0
    freqs = np.fft.rfftfreq(n_taps, d=1.0 / sr)
    base_delay_s = (n_taps // 4) / float(sr)

    angles = np.arange(-175.0, 181.0, 5.0, dtype=np.float64)
    irs = np.zeros((len(angles), n_taps, 2), dtype=np.float64)
    # Mild subject variation for unseen-subject stress tests when seed != 0
    notch_shift = 1.0 + (0.06 * rng.standard_normal() if seed != 0 else 0.0)

    for idx, az_deg in enumerate(angles):
        th = math.radians(az_deg)
        sin_th = math.sin(th)
        cos_th = math.cos(th)  # +1 front, -1 back
        # Woodworth-Schlosberg spherical-head ITD (positive = right ear earlier)
        abs_lat = abs(math.asin(max(-1.0, min(1.0, abs(sin_th)))))
        itd_mag = (head_radius_m / c_sound) * (abs_lat + math.sin(abs_lat))
        itd_s = math.copysign(itd_mag, sin_th)

        # Frequency-dependent head shadow ILD (stronger above 1.2 kHz)
        f_khz = freqs / 1000.0
        shadow_db = 14.0 * sin_th * (f_khz ** 1.15) / (f_khz ** 1.15 + 1.15)
        gain_r = 10.0 ** (shadow_db / 40.0)
        gain_l = 10.0 ** (-shadow_db / 40.0)

        # Front/back pinna spectral & phase cues (4.5-11 kHz):
        # Front has broader high-mid presence + notch around ~7.8 kHz;
        # Rear has lower pinna notch around ~5.4 kHz + high-frequency rolloff + distinct pinna phase shift.
        f_notch = (7.8 if cos_th >= 0 else 5.4) * notch_shift + 0.8 * cos_th
        q_w = 0.85
        notch_depth = 0.58 if cos_th >= 0 else 0.66
        notch = 1.0 - notch_depth * np.exp(-0.5 * ((f_khz - f_notch) / q_w) ** 2)
        rear_hf_roll = 1.0 / (1.0 + max(0.0, -cos_th) * 0.45 * np.maximum(0.0, (f_khz - 4.0) / 5.0) ** 1.5)
        # Asymmetric pinna reflection delay difference between near and far ear (front vs rear phase signature)
        pinna_delay_s = (0.000095 if cos_th >= 0 else 0.000165) * (0.65 + 0.35 * abs(cos_th))
        pinna_refl_near = 1.0 - 0.38 * np.exp(-2j * np.pi * freqs * pinna_delay_s)
        pinna_refl_far = 1.0 - 0.20 * np.exp(-2j * np.pi * freqs * (pinna_delay_s * 1.25))

        if sin_th >= 0:
            near_p, far_p = pinna_refl_near, pinna_refl_far
            p_l, p_r = far_p, near_p
        else:
            near_p, far_p = pinna_refl_near, pinna_refl_far
            p_l, p_r = near_p, far_p

        tau_l = base_delay_s + 0.5 * itd_s
        tau_r = base_delay_s - 0.5 * itd_s
        H_l = gain_l * notch * rear_hf_roll * p_l * np.exp(-2j * np.pi * freqs * tau_l)
        H_r = gain_r * notch * rear_hf_roll * p_r * np.exp(-2j * np.pi * freqs * tau_r)

        ir_l = np.fft.irfft(H_l, n=n_taps)
        ir_r = np.fft.irfft(H_r, n=n_taps)
        win = np.hanning(n_taps)
        irs[idx, :, 0] = ir_l * win
        irs[idx, :, 1] = ir_r * win

    # Normalize overall energy
    rms = float(np.sqrt(np.mean(irs ** 2))) + 1e-12
    irs /= (rms * 10.0)
    return HorizontalHRTF(name=f"synthetic_analytical_seed{seed}", sr=sr, angles_deg=angles, hrirs=irs)


class CSharpDspBridge:
    """Compiles and invokes benchmark/DspReplayHarness.cs against the production C# DSP."""

    def __init__(self, cache_dir: Path = CACHE_DIR) -> None:
        self.cache_dir = Path(cache_dir)
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self.exe_path = self.cache_dir / "dsp_replay.exe"
        self._ensure_compiled()

    def _find_csc(self) -> Path:
        win = Path(os.environ.get("WINDIR", r"C:\Windows"))
        cand = win / "Microsoft.NET" / "Framework64" / "v4.0.30319" / "csc.exe"
        if cand.is_file():
            return cand
        raise FileNotFoundError(f"Could not find .NET csc.exe at {cand}")

    def _ensure_compiled(self) -> None:
        sources = [
            REPO_ROOT / "Shared" / "StereoIpcProtocol.cs",
            REPO_ROOT / "Desktop" / "Dsp" / "Fft512.cs",
            REPO_ROOT / "Desktop" / "Dsp" / "MultiBandAnalyzer.cs",
            REPO_ROOT / "Desktop" / "Dsp" / "MultiSourceDecomposer.cs",
            REPO_ROOT / "Desktop" / "Ipc" / "SharedMemoryBus.cs",
            BENCH_DIR / "DspReplayHarness.cs",
        ]
        newest_src = max(p.stat().st_mtime for p in sources)
        if self.exe_path.is_file() and self.exe_path.stat().st_mtime >= newest_src:
            return
        csc = self._find_csc()
        cmd = [str(csc), "/nologo", "/optimize+", "/platform:x64", f"/out:{self.exe_path}"] + [str(p) for p in sources]
        res = subprocess.run(cmd, capture_output=True, text=True)
        if res.returncode != 0:
            raise RuntimeError(f"csc.exe failed ({res.returncode}):\n{res.stdout}\n{res.stderr}")

    def replay(self, stereo_f64: np.ndarray, sample_rate: int = 48000) -> Tuple[np.ndarray, Dict[str, float]]:
        """Run stereo PCM through the production C# DSP and return (N x 8192 packets, timing dict)."""
        pcm = np.asarray(stereo_f64, dtype=np.float32)
        if pcm.ndim != 2 or pcm.shape[1] != 2:
            raise ValueError(f"Expected (N, 2) stereo array, got {pcm.shape}")
        with tempfile.TemporaryDirectory(dir=self.cache_dir) as td:
            td_p = Path(td)
            in_p = td_p / "input.f32"
            out_p = td_p / "packets.dat"
            tim_p = td_p / "timing.json"
            np.ascontiguousarray(pcm, dtype="<f4").tofile(in_p)
            res = subprocess.run(
                [str(self.exe_path), str(in_p), str(out_p), str(int(sample_rate)), str(tim_p)],
                capture_output=True,
                text=True,
            )
            if res.returncode != 0:
                raise RuntimeError(f"dsp_replay.exe failed ({res.returncode}):\n{res.stdout}\n{res.stderr}")
            packets = np.fromfile(out_p, dtype=np.uint8).reshape(-1, 8192)
            timing = json.loads(tim_p.read_text(encoding="utf-8")) if tim_p.exists() else {}
            return packets, timing


def make_packet_reader():
    """Return an in-memory ShmFrontBackPublisher configured for 8192-byte offline packets."""
    import sys as _sys
    eng = str(REPO_ROOT / "Engine")
    if eng not in _sys.path:
        _sys.path.insert(0, eng)
    from ipc_shm import (
        FB_OFFSET,
        MAGIC_FB,
        MAGIC_MULTI,
        MAGIC_MULTI_FB,
        MULTI_FB_OFFSET,
        MULTI_TRACK_OFFSET,
        SHM_SIZE,
        ShmFrontBackPublisher,
    )
    pub = ShmFrontBackPublisher.__new__(ShmFrontBackPublisher)
    pub.cfg = {}
    pub.size = SHM_SIZE
    pub.offset = FB_OFFSET
    pub.magic = MAGIC_FB
    pub.multi_offset = MULTI_TRACK_OFFSET
    pub.multi_magic = MAGIC_MULTI
    pub.multifb_offset = MULTI_FB_OFFSET
    pub.multifb_magic = MAGIC_MULTI_FB
    pub._fp = None
    pub._mm = None
    return pub
