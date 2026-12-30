"""Unified overlay-immune rotating minimap tracker and scale-adaptive bezel calibrator."""
from __future__ import annotations

from dataclasses import dataclass
import math
from typing import Any, Dict, Optional, Tuple

import numpy as np
from PIL import Image

CHROMA_LIMIT = 22.0
ANGLE_BINS = 360
FEATURE_SIZE = 128
WALL_BINS = 36


def wrap_deg(a: Any) -> Any:
    return ((a + 180.0) % 360.0) - 180.0


def tracker_yaw_to_clockwise_listener_yaw(unwrapped_tracker_yaw_deg: float) -> float:
    """Convert tracker unwrapped yaw (CCW-positive) to clockwise-positive listener yaw."""
    return -float(unwrapped_tracker_yaw_deg)


@dataclass(slots=True)
class CompassResult:
    t_s: float
    yaw_deg: Optional[float]
    unwrapped_yaw_deg: Optional[float]
    confidence: float
    epoch_id: int
    dx: Optional[float] = None
    dy: Optional[float] = None
    psr: float = 0.0
    ncc: float = 0.0
    spectral_z: float = 0.0
    reason: str = ""


@dataclass(slots=True)
class _Estimate:
    yaw: float
    dx: float
    dy: float
    confidence: float
    psr: float
    ncc: float
    spectral_z: float
    current_polar_fft: np.ndarray


class MapRotationTracker:
    """Base log-polar FFT + phase correlation rotating minimap tracker (no unbounded event log)."""

    def __init__(self, allow_rekey: bool = True) -> None:
        self.allow_rekey = allow_rekey
        self.epoch_id = 0
        self.reference: Optional[np.ndarray] = None
        self.reference_polar_fft: Optional[np.ndarray] = None
        self.reference_base_yaw = 0.0
        self.previous_unwrapped: Optional[float] = None
        self.consecutive_rejects = 0
        self.last_wall_score = 0.0
        self.last_feature_std = 0.0
        self.prev_structured = False
        self.gap_pending = False

        yy, xx = np.mgrid[:FEATURE_SIZE, :FEATURE_SIZE].astype(np.float32)
        radius = np.hypot(xx - 63.5, yy - 63.5)
        self.window = np.clip((61.0 - radius) / 5.0, 0.0, 1.0).astype(np.float32)
        self.window[radius < 4.0] = 0.0
        self.ncc_mask = radius < 56.0
        self.rot_dx = xx - 63.5
        self.rot_dy = yy - 63.5
        self.box_offsets = np.arange(9)

        angles = np.arange(ANGLE_BINS, dtype=np.float32) * (np.pi / ANGLE_BINS)
        radii = np.linspace(5.0, 57.0, 24, dtype=np.float32)
        px = 64.0 + radii[None, :] * np.cos(angles[:, None])
        py = 64.0 + radii[None, :] * np.sin(angles[:, None])
        self.polar_x0 = np.floor(px).astype(np.intp)
        self.polar_y0 = np.floor(py).astype(np.intp)
        self.polar_fx = (px - self.polar_x0).astype(np.float32)
        self.polar_fy = (py - self.polar_y0).astype(np.float32)
        self.polar_x1 = self.polar_x0 + 1
        self.polar_y1 = self.polar_y0 + 1
        self.row_mirror = (-np.arange(FEATURE_SIZE)) % FEATURE_SIZE
        self.flip_ramp = np.exp(
            -2j * np.pi * (np.fft.fftfreq(FEATURE_SIZE)[:, None] + np.fft.rfftfreq(FEATURE_SIZE)[None, :])
        )

    def extract_feature(
        self, rgb: np.ndarray, cx: int = 136, cy: int = 184, radius: int = 118, already_cropped: bool = False
    ) -> np.ndarray:
        if not already_cropped and rgb.shape[0] >= cy + radius and rgb.shape[1] >= cx + radius:
            rgb = rgb[cy - radius : cy + radius, cx - radius : cx + radius]
        image = Image.fromarray(rgb, "RGB").resize((FEATURE_SIZE, FEATURE_SIZE), Image.Resampling.BILINEAR)
        a = np.asarray(image, dtype=np.float32)
        r, g, b = a[:, :, 0], a[:, :, 1], a[:, :, 2]
        high = np.maximum(np.maximum(r, g), b)
        chroma = high - np.minimum(np.minimum(r, g), b)
        luma = (r + g + b) * (1.0 / 3.0)
        valid = (chroma < CHROMA_LIMIT) & (high > 57.0)
        gx = np.zeros_like(luma)
        gy = np.zeros_like(luma)
        gx[:, 1:-1] = 0.5 * (luma[:, 2:] - luma[:, :-2])
        gy[1:-1, :] = 0.5 * (luma[2:, :] - luma[:-2, :])
        masked_gx = gx * valid
        masked_gy = gy * valid
        magnitude = np.hypot(masked_gx, masked_gy)
        wall_energy = (magnitude[::2, ::2] * self.window[::2, ::2]) ** 2
        orientation = np.arctan2(masked_gy[::2, ::2], masked_gx[::2, ::2]) % np.pi
        bins = np.minimum((orientation * (WALL_BINS / np.pi)).astype(np.int32), WALL_BINS - 1)
        hist = np.bincount(bins.ravel(), weights=wall_energy.ravel(), minlength=WALL_BINS)
        total = float(hist.sum())
        if total > 1e-9:
            hist /= total
            self.last_wall_score = float((hist + np.roll(hist, WALL_BINS // 2)).max())
        else:
            self.last_wall_score = 0.0
        magnitude[magnitude < 2.2] = 0.0
        feature = magnitude * self.window
        feature -= feature.sum() / max(1.0, float(self.window.sum()))
        feature *= self.window
        scale = float(feature.std())
        if scale > 1e-6:
            feature /= scale
            self.last_feature_std = 1.0
        else:
            self.last_feature_std = scale
        return feature.astype(np.float32, copy=False)

    def _polar_from_half(self, half_spectrum: np.ndarray) -> np.ndarray:
        mag = np.log1p(np.abs(half_spectrum))
        full = np.empty((FEATURE_SIZE, FEATURE_SIZE), dtype=np.float32)
        full[:, : FEATURE_SIZE // 2 + 1] = mag
        full[:, FEATURE_SIZE // 2 + 1 :] = mag[self.row_mirror][:, FEATURE_SIZE // 2 - 1 : 0 : -1]
        spectrum = np.fft.fftshift(full)
        x0, y0, x1, y1 = self.polar_x0, self.polar_y0, self.polar_x1, self.polar_y1
        fx, fy = self.polar_fx, self.polar_fy
        gx1 = 1.0 - fx
        top = spectrum[y0, x0] * gx1 + spectrum[y0, x1] * fx
        bottom = spectrum[y1, x0] * gx1 + spectrum[y1, x1] * fx
        polar = top * (1.0 - fy) + bottom * fy
        polar -= polar.mean(axis=0, keepdims=True)
        polar /= float(polar.std()) + 1e-6
        return np.fft.rfft(polar, axis=0)

    def _polar_fft(self, feature: np.ndarray) -> np.ndarray:
        return self._polar_from_half(np.fft.rfft2(feature))

    def _rotate_reference(self, angle_deg: float) -> np.ndarray:
        theta = math.radians(angle_deg)
        c, s = math.cos(theta), -math.sin(theta)
        sx = c * self.rot_dx + s * self.rot_dy + 63.5
        sy = -s * self.rot_dx + c * self.rot_dy + 63.5
        x0f = np.floor(sx)
        y0f = np.floor(sy)
        fx = (sx - x0f).astype(np.float32)
        fy = (sy - y0f).astype(np.float32)
        x0 = x0f.astype(np.int32)
        y0 = y0f.astype(np.int32)
        valid = (x0 >= 0) & (x0 < FEATURE_SIZE - 1) & (y0 >= 0) & (y0 < FEATURE_SIZE - 1)
        flat = self.reference.ravel()
        row0 = y0 * FEATURE_SIZE + x0
        g0 = flat.take(row0, mode="clip")
        g1 = flat.take(row0 + 1, mode="clip")
        g2 = flat.take(row0 + FEATURE_SIZE, mode="clip")
        g3 = flat.take(row0 + FEATURE_SIZE + 1, mode="clip")
        gx1 = 1.0 - fx
        gy1 = 1.0 - fy
        out = (g0 * gx1 + g1 * fx) * gy1 + (g2 * gx1 + g3 * fx) * fy
        return (out * valid).astype(np.float32, copy=False)

    def _phase_from_cross(
        self, a: np.ndarray, norm_a: float, cross: np.ndarray, rotated_reference: np.ndarray
    ) -> Tuple[float, float, float, float]:
        cross = cross / np.maximum(np.abs(cross), 1e-6)
        correlation = np.fft.irfft2(cross, s=(FEATURE_SIZE, FEATURE_SIZE))
        py, px = np.unravel_index(int(np.argmax(correlation)), correlation.shape)
        peak = float(correlation[py, px])
        rows = (py - 4 + self.box_offsets) % FEATURE_SIZE
        cols = (px - 4 + self.box_offsets) % FEATURE_SIZE
        box = correlation[np.ix_(rows, cols)]
        n_bg = FEATURE_SIZE * FEATURE_SIZE - 81
        mean_bg = (float(correlation.sum()) - float(box.sum())) / n_bg
        var_bg = (float(np.sum(correlation * correlation)) - float(np.sum(box * box))) / n_bg - mean_bg * mean_bg
        psr = (peak - mean_bg) / (math.sqrt(max(var_bg, 0.0)) + 1e-6)
        dx = float(px if px <= FEATURE_SIZE // 2 else px - FEATURE_SIZE)
        dy = float(py if py <= FEATURE_SIZE // 2 else py - FEATURE_SIZE)
        aligned = np.roll(rotated_reference, (int(py), int(px)), axis=(0, 1))
        b = aligned[self.ncc_mask]
        ncc = float(np.dot(a, b) / (norm_a * np.linalg.norm(b) + 1e-6))
        return dx, dy, psr, ncc

    def _estimate(self, feature: np.ndarray) -> _Estimate:
        current_half = np.fft.rfft2(feature)
        current_polar_fft = self._polar_from_half(current_half)
        angular = np.fft.irfft(current_polar_fft * np.conj(self.reference_polar_fft), n=ANGLE_BINS, axis=0).sum(axis=1)
        peak_index = int(np.argmax(angular))
        peak = float(angular[peak_index])
        spectral_z = (peak - float(angular.mean())) / (float(angular.std()) + 1e-6)
        left = float(angular[(peak_index - 1) % ANGLE_BINS])
        right = float(angular[(peak_index + 1) % ANGLE_BINS])
        denominator = left - 2.0 * peak + right
        fraction = 0.5 * (left - right) / denominator if abs(denominator) > 1e-9 else 0.0
        shift = peak_index + float(np.clip(fraction, -0.75, 0.75))
        rotation = (-shift * 180.0 / ANGLE_BINS) % 180.0
        rotated = self._rotate_reference(rotation)
        fr = np.fft.rfft2(rotated)
        a = feature[self.ncc_mask]
        norm_a = float(np.linalg.norm(a))
        dx0, dy0, psr0, ncc0 = self._phase_from_cross(a, norm_a, current_half * np.conj(fr), rotated)
        confidence0 = float(
            np.clip(0.45 * (ncc0 - 0.04) / 0.65 + 0.35 * (psr0 - 3.0) / 18.0 + 0.20 * (spectral_z - 2.0) / 15.0, 0.0, 1.0)
        )
        best = _Estimate((-rotation) % 360.0, dx0, dy0, confidence0, psr0, ncc0, spectral_z, current_polar_fft)
        if ncc0 >= 0.55:
            return best
        dx1, dy1, psr1, ncc1 = self._phase_from_cross(a, norm_a, current_half * fr * self.flip_ramp, rotated[::-1, ::-1])
        confidence1 = float(
            np.clip(0.45 * (ncc1 - 0.04) / 0.65 + 0.35 * (psr1 - 3.0) / 18.0 + 0.20 * (spectral_z - 2.0) / 15.0, 0.0, 1.0)
        )
        other = _Estimate((-(rotation + 180.0)) % 360.0, dx1, dy1, confidence1, psr1, ncc1, spectral_z, current_polar_fft)
        return max((best, other), key=lambda item: item.ncc + 0.012 * min(item.psr, 25.0))

    def seed(self, rgb: np.ndarray, cx: int = 136, cy: int = 184, radius: int = 118, already_cropped: bool = False) -> None:
        self.reference = self.extract_feature(rgb, cx, cy, radius, already_cropped)
        self.reference_polar_fft = self._polar_fft(self.reference)
        self.reference_base_yaw = 0.0
        self.previous_unwrapped = 0.0
        self.consecutive_rejects = 0
        self.gap_pending = False

    def _new_reference(self, feature: np.ndarray) -> None:
        self.reference = feature
        self.reference_polar_fft = self._polar_fft(feature)
        self.reference_base_yaw = 0.0
        self.previous_unwrapped = 0.0

    def process(
        self, rgb: np.ndarray, t_s: float, cx: int = 136, cy: int = 184, radius: int = 118, already_cropped: bool = False
    ) -> CompassResult:
        feature = self.extract_feature(rgb, cx, cy, radius, already_cropped)
        if self.last_feature_std < 0.25:
            return self._reject(t_s, 0.0, "featureless")
        structured = self.last_wall_score >= 0.16
        prev_struct = self.prev_structured
        self.prev_structured = structured
        if self.reference is None:
            if not structured:
                return self._reject(t_s, 0.0, "unstructured")
            self._new_reference(feature)
            self.consecutive_rejects = 0
            self.gap_pending = False
            return CompassResult(t_s, 0.0, 0.0, 1.0, self.epoch_id, 0.0, 0.0, reason="keyframe")
        estimate = self._estimate(feature)
        isolated_dip = prev_struct and estimate.ncc >= 0.60 and estimate.psr >= 20.0
        correlated = estimate.ncc >= 0.50 and estimate.psr >= 10.0 and estimate.spectral_z >= 2.0 and (structured or isolated_dip)
        if self.allow_rekey and self.consecutive_rejects >= 3 and structured:
            self.epoch_id += 1
            self._new_reference(feature)
            self.consecutive_rejects = 0
            self.gap_pending = False
            return CompassResult(t_s, 0.0, 0.0, 1.0, self.epoch_id, 0.0, 0.0, reason="keyframe")
        if not correlated:
            return self._reject(t_s, estimate.confidence, "low_correlation", estimate)
        delta = wrap_deg(estimate.yaw - self.previous_unwrapped)
        if abs(delta) > 45.0:
            if self.allow_rekey:
                self.epoch_id += 1
                self.reference = None
                self.reference_polar_fft = None
                self.reference_base_yaw = 0.0
                self.previous_unwrapped = None
                self.consecutive_rejects = 0
                self.gap_pending = False
            return CompassResult(
                t_s, None, None, estimate.confidence, self.epoch_id,
                reason="rotation_cut", psr=estimate.psr, ncc=estimate.ncc, spectral_z=estimate.spectral_z,
            )
        self.gap_pending = False
        unwrapped = self.previous_unwrapped + delta
        self.consecutive_rejects = 0
        absolute_yaw = self.reference_base_yaw + unwrapped
        if (
            estimate.ncc >= 0.52
            and estimate.psr >= 14.0
            and structured
            and (abs(unwrapped) >= 25.0 or math.hypot(estimate.dx, estimate.dy) >= 7.0)
        ):
            self.reference = feature
            self.reference_polar_fft = estimate.current_polar_fft
            self.reference_base_yaw = absolute_yaw
            self.previous_unwrapped = 0.0
        else:
            self.previous_unwrapped = unwrapped
        return CompassResult(
            t_s, absolute_yaw % 360.0, absolute_yaw, estimate.confidence, self.epoch_id,
            estimate.dx, estimate.dy, estimate.psr, estimate.ncc, estimate.spectral_z, "tracked",
        )

    def _reject(self, t_s: float, confidence: float, reason: str, estimate: Optional[_Estimate] = None) -> CompassResult:
        self.gap_pending = True
        self.consecutive_rejects += 1
        return CompassResult(
            t_s, None, None, confidence, self.epoch_id,
            psr=estimate.psr if estimate else 0.0,
            ncc=estimate.ncc if estimate else 0.0,
            spectral_z=estimate.spectral_z if estimate else 0.0,
            reason=reason,
        )


class OverlayImmuneTracker(MapRotationTracker):
    """Overlay-immune rotation tracker resilient to static concentric ring overlays."""

    _N_ANG = 720

    def __init__(self, cfg: Dict[str, Any], allow_rekey: bool = True) -> None:
        super().__init__(allow_rekey=allow_rekey)
        self.mm_cfg = cfg["minimap"]
        yy, xx = np.mgrid[:FEATURE_SIZE, :FEATURE_SIZE].astype(np.float32)
        dx = xx - 63.5
        dy = yy - 63.5
        rad = np.hypot(dx, dy)
        self._ux = dx / np.maximum(1e-6, rad)
        self._uy = dy / np.maximum(1e-6, rad)
        self._r_idx = np.clip(np.rint(rad).astype(np.int32), 0, 64)
        self._r_counts = np.bincount(self._r_idx.ravel(), minlength=65).astype(np.float32)

        theta = np.deg2rad(np.arange(self._N_ANG, dtype=np.float32) * (360.0 / self._N_ANG))
        radius = np.arange(18, 56, 2, dtype=np.float32)[:, None]
        sx, sy = 63.5 + radius * np.cos(theta), 63.5 + radius * np.sin(theta)
        self._ix, self._iy = sx.astype(np.int32), sy.astype(np.int32)
        self._fx, self._fy = (sx - self._ix).astype(np.float32), (sy - self._iy).astype(np.float32)

        self.last_valid = None
        self.last_valid_mask: Optional[np.ndarray] = None
        self.bridge_streak = 0
        self.window = np.clip((61.0 - rad) / 5.0, 0.0, 1.0).astype(np.float32)
        self.window[rad < 15.0] = 0.0
        cone_mask = (yy >= 38) & (yy <= 64) & (np.abs(dx) <= 0.48 * (64.0 - yy) + 3.0)
        self.window[cone_mask] = 0.0
        self.ncc_mask = (rad >= 15.0) & (rad < 56.0) & (~cone_mask)

    def _sample_polar(self, arr: np.ndarray) -> np.ndarray:
        ix, iy, fx, fy = self._ix, self._iy, self._fx, self._fy
        top = arr[iy, ix] * (1.0 - fx) + arr[iy, ix + 1] * fx
        bottom = arr[iy + 1, ix] * (1.0 - fx) + arr[iy + 1, ix + 1] * fx
        return top * (1.0 - fy) + bottom * fy

    def _angular_profile(self, feature: np.ndarray, valid_mask: np.ndarray) -> Tuple[np.ndarray, np.ndarray, np.ndarray]:
        m = (self._sample_polar(valid_mask) > 0.5).astype(np.float32)
        p = self._sample_polar(feature) * m
        counts = np.maximum(1.0, m.sum(axis=1, keepdims=True))
        mean = p.sum(axis=1, keepdims=True) / counts
        p = (p - mean) * m
        return np.fft.rfft(p, axis=1), np.fft.rfft(p * p, axis=1), np.fft.rfft(m, axis=1)

    def extract_feature(
        self, rgb: np.ndarray, cx: int = 136, cy: int = 184, radius: int = 118, already_cropped: bool = False
    ) -> np.ndarray:
        if not already_cropped and rgb.shape[0] >= cy + radius and rgb.shape[1] >= cx + radius:
            rgb = rgb[cy - radius : cy + radius, cx - radius : cx + radius]
        image = Image.fromarray(rgb, "RGB").resize((FEATURE_SIZE, FEATURE_SIZE), Image.Resampling.BILINEAR)
        a = np.asarray(image, dtype=np.float32)
        r, g, b = a[:, :, 0], a[:, :, 1], a[:, :, 2]
        high = np.maximum(np.maximum(r, g), b)
        chroma = high - np.minimum(np.minimum(r, g), b)
        luma = (r + g + b) * (1.0 / 3.0)

        colored = chroma >= CHROMA_LIMIT
        co_dil = colored.copy()
        co_dil[:, 1:] |= colored[:, :-1]
        co_dil[:, :-1] |= colored[:, 1:]
        co_dil[1:, :] |= colored[:-1, :]
        co_dil[:-1, :] |= colored[1:, :]
        valid = (~co_dil) & (high > 57.0)

        gx = np.zeros_like(luma)
        gy = np.zeros_like(luma)
        gx[:, 1:-1] = 0.5 * (luma[:, 2:] - luma[:, :-2])
        gy[1:-1, :] = 0.5 * (luma[2:, :] - luma[:-2, :])
        mgx = gx * valid
        mgy = gy * valid
        mag = np.hypot(mgx, mgy)

        radial_align = np.abs(mgx * self._ux + mgy * self._uy) / np.maximum(1e-6, mag)
        is_radial_edge = (mag > 3.0) & (radial_align > 0.78)
        ring_occ = np.bincount(self._r_idx.ravel(), weights=is_radial_edge.ravel().astype(np.float32), minlength=65) / np.maximum(
            1.0, self._r_counts
        )
        bad_radii = ring_occ > 0.32
        bad_exp = bad_radii.copy()
        bad_exp[1:] |= bad_radii[:-1]
        bad_exp[:-1] |= bad_radii[1:]
        ring_mask = bad_exp[self._r_idx] & (radial_align > 0.55)
        mgx[ring_mask] = 0.0
        mgy[ring_mask] = 0.0
        mag[ring_mask] = 0.0
        self.last_valid_mask = (valid & (~ring_mask) & (self.window > 0.5)).astype(np.float32)

        wall_energy = (mag[::2, ::2] * self.window[::2, ::2]) ** 2
        orientation = np.arctan2(mgy[::2, ::2], mgx[::2, ::2]) % np.pi
        bins = np.minimum((orientation * (WALL_BINS / np.pi)).astype(np.int32), WALL_BINS - 1)
        hist = np.bincount(bins.ravel(), weights=wall_energy.ravel(), minlength=WALL_BINS)
        total = float(hist.sum())
        if total > 1e-9:
            hist /= total
            self.last_wall_score = float((hist + np.roll(hist, WALL_BINS // 2)).max())
        else:
            self.last_wall_score = 0.0
        mag[mag < 2.2] = 0.0
        eff_win = self.window * self.last_valid_mask
        feature = mag * eff_win
        feature -= feature.sum() / max(1.0, float(eff_win.sum()))
        feature *= eff_win
        scale = float(feature.std())
        if scale > 1e-6:
            feature /= scale
            self.last_feature_std = 1.0
        else:
            self.last_feature_std = scale
        return feature.astype(np.float32, copy=False)

    def short_turn(self, feature: np.ndarray, t_s: float) -> Optional[float]:
        if self.last_valid is None or self.last_valid_mask is None or not 0 < t_s - self.last_valid[0] <= 0.12:
            return None
        ref_f, ref_f2, ref_m = self.last_valid[1]
        cur_f, cur_f2, cur_m = self._angular_profile(feature, self.last_valid_mask)
        n_ang = self._N_ANG
        num = np.fft.irfft((cur_f * ref_f.conj()).sum(axis=0), n=n_ang)
        ef = np.fft.irfft((cur_f2 * ref_m.conj()).sum(axis=0), n=n_ang)
        eg = np.fft.irfft((cur_m * ref_f2.conj()).sum(axis=0), n=n_ang)
        overlap = np.fft.irfft((cur_m * ref_m.conj()).sum(axis=0), n=n_ang)
        denom = np.sqrt(np.maximum(1e-6, ef * eg))
        scores = np.where(overlap >= 0.45 * overlap.max(), num / denom, -1.0)
        peak = int(scores.argmax())
        score = float(scores[peak])
        if score < 0.52 or score - np.roll(scores, -peak)[20:-20].max() < 0.18:
            return None
        left, right = float(scores[peak - 1]), float(scores[(peak + 1) % n_ang])
        denom_p = left + right - 2.0 * score
        frac = max(-0.5, min(0.5, 0.5 * (left - right) / denom_p)) if abs(denom_p) > 1e-8 else 0.0
        step = wrap_deg((peak + frac) * (360.0 / n_ang))
        return float(step) if abs(step) < 25.0 else None

    def seed(self, rgb: np.ndarray, cx: int = 136, cy: int = 184, radius: int = 118, already_cropped: bool = False) -> None:
        super().seed(rgb, cx, cy, radius, already_cropped)
        self.last_valid = None
        self.bridge_streak = 0

    def process(
        self, rgb: np.ndarray, t_s: float, cx: int = 136, cy: int = 184, radius: int = 118, already_cropped: bool = False
    ) -> CompassResult:
        feature = self.extract_feature(rgb, cx, cy, radius, already_cropped)
        if self.last_feature_std < 0.25:
            return self._reject(t_s, 0.0, "featureless")
        mm_cfg = self.mm_cfg
        structured = self.last_wall_score >= float(mm_cfg.get("wall_structure_min", 0.13))
        prev_struct = self.prev_structured
        self.prev_structured = structured
        if self.reference is None:
            self.last_valid = None
            self.bridge_streak = 0
            if not structured:
                return self._reject(t_s, 0.0, "unstructured")
            self._new_reference(feature)
            self.consecutive_rejects = 0
            self.gap_pending = False
            return CompassResult(t_s, 0.0, 0.0, 1.0, self.epoch_id, 0.0, 0.0, reason="keyframe")
        est = self._estimate(feature)
        iso = (
            prev_struct
            and est.ncc >= float(mm_cfg.get("isolated_ncc_min", 0.56))
            and est.psr >= float(mm_cfg.get("isolated_psr_min", 18.0))
        )
        corr = (
            est.ncc >= float(mm_cfg.get("ncc_min", 0.44))
            and est.psr >= float(mm_cfg.get("psr_min", 8.0))
            and est.spectral_z >= float(mm_cfg.get("spectral_z_min", 1.75))
            and (structured or iso)
        )
        delta = wrap_deg(est.yaw - self.previous_unwrapped)
        cut = float(mm_cfg.get("rotation_cut_deg", 45.0))
        bridge = None if corr and abs(delta) <= cut else self.short_turn(feature, t_s)
        if bridge is not None:
            delta = bridge
            corr = True
        if self.allow_rekey and self.consecutive_rejects >= 3 and structured:
            self.epoch_id += 1
            self.last_valid = None
            self.bridge_streak = 0
            self._new_reference(feature)
            self.consecutive_rejects = 0
            self.gap_pending = False
            return CompassResult(t_s, 0.0, 0.0, 1.0, self.epoch_id, 0.0, 0.0, reason="keyframe")
        if not corr:
            return self._reject(t_s, est.confidence, "low_correlation", est)
        if abs(delta) > cut:
            if self.allow_rekey:
                self.epoch_id += 1
                self.reference = None
                self.reference_polar_fft = None
                self.reference_base_yaw = 0.0
                self.previous_unwrapped = None
                self.consecutive_rejects = 0
                self.gap_pending = False
                self.bridge_streak = 0
            return CompassResult(
                t_s, None, None, est.confidence, self.epoch_id,
                reason="rotation_cut", psr=est.psr, ncc=est.ncc, spectral_z=est.spectral_z,
            )
        self.gap_pending = False
        self.last_valid = (t_s, self._angular_profile(feature, self.last_valid_mask))
        unwrapped = self.previous_unwrapped + delta
        self.consecutive_rejects = 0
        abs_yaw = self.reference_base_yaw + unwrapped
        self.bridge_streak = (self.bridge_streak + 1) if bridge is not None else 0
        clean_reanchor = (
            bridge is None
            and est.ncc >= float(mm_cfg.get("reanchor_ncc_min", 0.48))
            and est.psr >= float(mm_cfg.get("reanchor_psr_min", 12.0))
            and structured
            and (abs(unwrapped) >= 20.0 or math.hypot(est.dx, est.dy) >= 4.5)
        )
        forced_reanchor = bridge is not None and self.bridge_streak >= 3 and structured
        if clean_reanchor or forced_reanchor:
            self.reference = feature
            self.reference_polar_fft = est.current_polar_fft
            self.reference_base_yaw = abs_yaw
            self.previous_unwrapped = 0.0
            self.bridge_streak = 0
        else:
            self.previous_unwrapped = unwrapped
        return CompassResult(
            t_s, abs_yaw % 360.0, abs_yaw, est.confidence, self.epoch_id,
            est.dx, est.dy, est.psr, est.ncc, est.spectral_z, "tracked",
        )


def create_overlay_immune_tracker(cfg: Dict[str, Any], allow_rekey: bool = True) -> OverlayImmuneTracker:
    return OverlayImmuneTracker(cfg, allow_rekey=allow_rekey)


class AdaptiveBezelGate:
    """Evaluates Round-6 calibrated circular outer ring + neutral floor/wall bimodal signature at any (cx, cy, r)."""

    def __init__(self, cfg: Dict[str, Any]) -> None:
        self.cfg = cfg["minimap"]
        self.angles = np.arange(120, dtype=np.float32) * (np.pi / 60.0)
        self.cos_a = np.cos(self.angles)
        self.sin_a = np.sin(self.angles)

    def measure_at(self, rgb: np.ndarray, cx: float, cy: float, r_outer: float) -> Dict[str, float]:
        h, w = rgb.shape[:2]
        r_margin = max(2.5, r_outer * (3.0 / 126.0))
        if (
            cx - r_outer - r_margin < 0.5
            or cy - r_outer - r_margin < 0.5
            or cx + r_outer + r_margin >= w - 0.5
            or cy + r_outer + r_margin >= h - 0.5
        ):
            return {"ring_fraction": 0.0, "floor_fraction": 0.0, "smooth_floor_fraction": 0.0, "wall_fraction": 0.0, "score": 0.0}

        radii = np.array([r_outer - r_margin, r_outer, r_outer + r_margin], dtype=np.float32)
        px = np.rint(cx + radii[None, :] * self.cos_a[:, None]).astype(np.intp)
        py = np.rint(cy + radii[None, :] * self.sin_a[:, None]).astype(np.intp)
        samples = rgb[py, px].sum(axis=2, dtype=np.int16)
        inner, ring, outer = samples[:, 0], samples[:, 1], samples[:, 2]
        prom3 = np.abs(2 * ring - inner - outer)
        step3 = np.abs(outer - inner)
        ring_frac = float(np.count_nonzero((prom3 >= 12) & (step3 >= 3)) / len(self.angles))

        r_box = int(round(r_outer * (115.0 / 126.0)))
        x0 = max(0, int(round(cx)) - r_box)
        y0 = max(0, int(round(cy)) - r_box)
        x1 = min(w, int(round(cx)) + r_box)
        y1 = min(h, int(round(cy)) + r_box)
        if x1 - x0 < 24 or y1 - y0 < 24:
            return {"ring_fraction": ring_frac, "floor_fraction": 0.0, "smooth_floor_fraction": 0.0, "wall_fraction": 0.0, "score": 0.0}

        gx = np.linspace(x0, x1 - 1, 24).astype(np.intp)
        gy = np.linspace(y0, y1 - 1, 24).astype(np.intp)
        small = rgb[np.ix_(gy, gx)]
        luma3 = small.sum(axis=2, dtype=np.int16)
        yy, xx = np.mgrid[1:23, 1:23].astype(np.float32)
        mask = np.hypot(xx - 11.5, yy - 11.5) < 10.5
        pix = small[1:23, 1:23][mask]
        center = luma3[1:23, 1:23][mask]
        dx = luma3[1:23, 2:24][mask] - luma3[1:23, 0:22][mask]
        dy = luma3[2:24, 1:23][mask] - luma3[0:22, 1:23][mask]
        grad6 = np.maximum(np.abs(dx), np.abs(dy))
        chroma = pix.max(axis=1) - pix.min(axis=1)

        floor = (chroma < 14) & (center >= 216) & (center <= 495)
        smooth_floor = floor & (grad6 < 24)
        walls = (chroma < 20) & (center > 495) & (grad6 >= 12)
        inv_n = 1.0 / max(1, len(center))
        floor_frac = float(np.count_nonzero(floor) * inv_n)
        smooth_frac = float(np.count_nonzero(smooth_floor) * inv_n)
        wall_frac = float(np.count_nonzero(walls) * inv_n)
        score = ring_frac + 0.5 * min(floor_frac / 0.25, 1.0) + 0.35 * min(wall_frac / 0.04, 1.0)
        return {
            "ring_fraction": ring_frac,
            "floor_fraction": floor_frac,
            "smooth_floor_fraction": smooth_frac,
            "wall_fraction": wall_frac,
            "score": score,
        }

    def accepts(self, m: Dict[str, float]) -> bool:
        c = self.cfg
        return (
            m["ring_fraction"] >= c["ring_fraction_min"]
            and m["floor_fraction"] >= c["floor_fraction_min"]
            and m["smooth_floor_fraction"] >= c["smooth_floor_fraction_min"]
            and m["wall_fraction"] >= c["wall_fraction_min"]
        )


class ExposureGate:
    def __init__(self, cfg: Dict[str, Any]) -> None:
        m = cfg["minimap"]
        self.white_luma3 = int(round(m["white_luma_thresh"] * 3.0))
        self.white_frac_max = float(m["white_fraction_max"])
        self.mean_luma_min = float(m["mean_luma_min"])

    def measure(self, rgb: np.ndarray) -> Dict[str, float]:
        luma3 = rgb[::8, ::8].sum(axis=2, dtype=np.uint16)
        return {
            "white_fraction": float(np.count_nonzero(luma3 > self.white_luma3) / max(1, luma3.size)),
            "mean_luma": float(luma3.mean() / 3.0),
        }

    def accepts(self, m: Dict[str, float]) -> bool:
        return m["white_fraction"] <= self.white_frac_max and m["mean_luma"] >= self.mean_luma_min


@dataclass
class MinimapROI:
    cx: float
    cy: float
    r_outer: float
    r_inner: float
    ring_fraction: float
    score: float
    calibrated: bool


class MinimapAutoCalibrator:
    """
    Automatically locates a circular rotating HUD minimap in any resolution / aspect ratio
    (16:9, 16:10, custom HUD scales 0.85x-1.15x) using coarse-to-fine bezel pyramid search.
    Returns calibrated=False on non-minimap screens (menus, loading screens, desktop).
    """

    def __init__(self, cfg: Dict[str, Any]) -> None:
        self.cfg = cfg
        self.gate = AdaptiveBezelGate(cfg)
        self.exposure = ExposureGate(cfg)
        prior_cfg = cfg.get("minimap", {}).get("prior", {})
        self.ref_w = float(prior_cfg.get("ref_width", 1152.0))
        self.ref_h = float(prior_cfg.get("ref_height", 648.0))
        self.prior_cx = float(prior_cfg.get("cx", 136.0))
        self.prior_cy = float(prior_cfg.get("cy", 148.0))
        self.prior_r_outer = float(prior_cfg.get("r_outer", 126.0))
        self.r_inner_ratio = float(prior_cfg.get("r_inner_ratio", 118.0 / 126.0))

    def default_prior(self, frame_w: int, frame_h: int) -> Tuple[float, float, float]:
        scale = min(frame_w / self.ref_w, frame_h / self.ref_h)
        off_x = (frame_w - self.ref_w * scale) * 0.5
        off_y = (frame_h - self.ref_h * scale) * 0.5
        return (
            off_x + self.prior_cx * scale,
            off_y + self.prior_cy * scale,
            self.prior_r_outer * scale,
        )

    def calibrate(
        self,
        rgb: np.ndarray,
        prior: Optional[Tuple[float, float, float]] = None,
        search_radius_px: Optional[int] = None,
    ) -> MinimapROI:
        h, w = rgb.shape[:2]
        exp = self.exposure.measure(rgb)
        if not self.exposure.accepts(exp):
            return MinimapROI(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, False)

        if prior is None:
            px, py, pr = self.default_prior(w, h)
        else:
            px, py, pr = prior

        best_m = self.gate.measure_at(rgb, px, py, pr)
        best = (px, py, pr, best_m)
        if self.gate.accepts(best_m) and best_m["ring_fraction"] >= 0.72:
            best = self._refine(rgb, px, py, pr, step=2, span=4, r_span=3)
            cx, cy, r_out, m = best
            return MinimapROI(cx, cy, r_out, r_out * self.r_inner_ratio, m["ring_fraction"], m["score"], self.gate.accepts(m))

        scales = self.cfg["minimap"].get("scale_candidates", [0.85, 0.92, 1.0, 1.08, 1.15])
        s_rad = search_radius_px if search_radius_px is not None else max(24, int(round(pr * 0.35)))
        coarse_step = max(6, int(round(s_rad / 4.0)))
        for sc in scales:
            r_cand = pr * sc
            if r_cand < 48 or r_cand * 2.1 > min(w, h):
                continue
            for dy in range(-s_rad, s_rad + 1, coarse_step):
                cy = py + dy
                for dx in range(-s_rad, s_rad + 1, coarse_step):
                    cx = px + dx
                    m = self.gate.measure_at(rgb, cx, cy, r_cand)
                    if m["score"] > best[3]["score"]:
                        best = (cx, cy, r_cand, m)

        cx0, cy0, r0, _ = best
        cx, cy, r_out, m = self._refine(rgb, cx0, cy0, r0, step=2, span=max(6, coarse_step), r_span=max(4, int(round(r0 * 0.04))))
        ok = self.gate.accepts(m)
        return MinimapROI(cx, cy, r_out, r_out * self.r_inner_ratio, m["ring_fraction"], m["score"], ok)

    def _refine(self, rgb: np.ndarray, cx0: float, cy0: float, r0: float, step: int, span: int, r_span: int):
        best_m = self.gate.measure_at(rgb, cx0, cy0, r0)
        best = (cx0, cy0, r0, best_m)
        for dr in range(-r_span, r_span + 1, max(1, step)):
            rc = r0 + dr
            for dy in range(-span, span + 1, step):
                for dx in range(-span, span + 1, step):
                    m = self.gate.measure_at(rgb, cx0 + dx, cy0 + dy, rc)
                    if m["score"] > best[3]["score"]:
                        best = (cx0 + dx, cy0 + dy, rc, m)
        return best
