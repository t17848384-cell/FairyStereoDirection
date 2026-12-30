"""Offline multi-band audio analyzer, self-test suite, and paired dataset replay harness.

Separated from live_daemon / fairy_core_engine runtime so the live daemon does not
couple offline audio DSP or local benchmark paths.
"""
from __future__ import annotations

from dataclasses import dataclass
import json
import math
import os
from pathlib import Path
import sys
import tempfile
import time
from typing import Any, Dict, List, Optional, Tuple
import wave

import numpy as np
from PIL import Image

if __package__:
    from . import binaural
    from .fusion.kinematics import KinematicFrontBackSolver, RingHeadingSyncBuffer
    from .fusion.multi_track import MultiTrackFrontBackManager
    from .ipc_shm import MAGIC_FB, MAGIC_MULTI_FB, ShmFrontBackPublisher
    from .vision.capture_gdi import LiveGDICapture, enable_per_monitor_dpi_v2
    from .vision.minimap_tracker import (
        AdaptiveBezelGate,
        CompassResult,
        ExposureGate,
        MapRotationTracker,
        MinimapAutoCalibrator,
        create_overlay_immune_tracker,
        tracker_yaw_to_clockwise_listener_yaw,
    )
else:
    import binaural
    from fusion.kinematics import KinematicFrontBackSolver, RingHeadingSyncBuffer
    from fusion.multi_track import MultiTrackFrontBackManager
    from ipc_shm import MAGIC_FB, MAGIC_MULTI_FB, ShmFrontBackPublisher
    from vision.capture_gdi import LiveGDICapture, enable_per_monitor_dpi_v2
    from vision.minimap_tracker import (
        AdaptiveBezelGate,
        CompassResult,
        ExposureGate,
        MapRotationTracker,
        MinimapAutoCalibrator,
        create_overlay_immune_tracker,
        tracker_yaw_to_clockwise_listener_yaw,
    )


@dataclass
class AudioFrameFeatures:
    ts_ms: float
    rms_l: float
    rms_r: float
    pan_wide: float
    pan_hrtf_core: float
    pan_dir: float
    itd_ms: float
    u_lat: Optional[float]
    coherence: float
    timbre: Optional[np.ndarray]
    self_fire: bool
    hrtf_core_active: bool
    conflict_veto: bool


class MultiBandAudioAnalyzer:
    """Offline 48 kHz multi-band HRTF ILD + GCC-PHAT ITD + Bayesian self-fire analyzer."""

    def __init__(self, cfg: Dict[str, Any]) -> None:
        self.cfg = cfg["audio"]
        self.sr = int(self.cfg["sample_rate"])
        self._veto_until_ms = -1.0
        self._last_ts_ms = -1.0
        self._prev_rms = 0.0
        self._lat_edges = np.geomspace(300.0, 4800.0, 7)
        self._tim_edges = np.geomspace(150.0, 4200.0, 9)

    def reset(self) -> None:
        self._veto_until_ms = -1.0
        self._last_ts_ms = -1.0
        self._prev_rms = 0.0

    def analyze_frame(self, ts_ms: float, stereo_f32: np.ndarray) -> AudioFrameFeatures:
        if self._last_ts_ms >= 0.0 and ts_ms < self._last_ts_ms:
            self._veto_until_ms = -1.0
            self._prev_rms = 0.0
        self._last_ts_ms = ts_ms
        left = stereo_f32[:, 0].astype(np.float64, copy=False)
        right = stereo_f32[:, 1].astype(np.float64, copy=False)
        n = len(left)
        rms_l = float(np.sqrt(np.mean(left * left)))
        rms_r = float(np.sqrt(np.mean(right * right)))
        wide_peak = max(rms_l, rms_r)
        rms_tot = math.sqrt(0.5 * (rms_l * rms_l + rms_r * rms_r))
        pan_wide = (rms_r - rms_l) / max(1e-9, rms_r + rms_l)

        onset_fire = abs(pan_wide) <= 0.090 and rms_tot >= 0.0704 and rms_tot >= 1.65 * max(0.015, self._prev_rms)
        self._prev_rms = rms_tot
        if (abs(pan_wide) <= self.cfg["self_fire_pan_max"] and wide_peak >= self.cfg["self_fire_rms_min"]) or onset_fire:
            self._veto_until_ms = max(self._veto_until_ms, ts_ms + self.cfg["self_fire_tail_ms"])
        self_fire = ts_ms < self._veto_until_ms

        if wide_peak < self.cfg["quiet_rms_thresh"] or n < 64:
            return AudioFrameFeatures(ts_ms, rms_l, rms_r, pan_wide, 0.0, pan_wide, 0.0, None, 0.0, None, self_fire, False, False)

        win = np.hanning(n)
        fft_n = max(4096, 1 << int(math.ceil(math.log2(n))))
        fl = np.fft.rfft(left * win, n=fft_n)
        fr = np.fft.rfft(right * win, n=fft_n)
        freqs = np.fft.rfftfreq(fft_n, d=1.0 / self.sr)
        pl = fl.real ** 2 + fl.imag ** 2 + 1e-12
        pr = fr.real ** 2 + fr.imag ** 2 + 1e-12
        pm = 0.5 * (pl + pr)

        lo_lo, lo_hi = self.cfg["low_band_hz"]
        co_lo, co_hi = self.cfg["hrtf_core_band_hz"]
        hi_lo, hi_hi = self.cfg["high_band_hz"]

        m_lo = (freqs >= lo_lo) & (freqs <= lo_hi)
        m_co = (freqs >= co_lo) & (freqs <= co_hi)
        m_hi = (freqs >= hi_lo) & (freqs <= hi_hi)

        e_lo_l, e_lo_r = float(np.sqrt(np.sum(pl[m_lo]) / n)), float(np.sqrt(np.sum(pr[m_lo]) / n))
        e_co_l, e_co_r = float(np.sqrt(np.sum(pl[m_co]) / n)), float(np.sqrt(np.sum(pr[m_co]) / n))
        e_hi_l, e_hi_r = float(np.sqrt(np.sum(pl[m_hi]) / n)), float(np.sqrt(np.sum(pr[m_hi]) / n))

        pan_lo = (e_lo_r - e_lo_l) / max(1e-9, e_lo_r + e_lo_l)
        pan_core = (e_co_r - e_co_l) / max(1e-9, e_co_r + e_co_l)
        pan_hi = (e_hi_r - e_hi_l) / max(1e-9, e_hi_r + e_hi_l)

        core_peak = max(e_co_l, e_co_r)
        low_peak = max(e_lo_l, e_lo_r)
        hi_peak = max(e_hi_l, e_hi_r)
        core_share = core_peak / max(1e-9, wide_peak)
        core_active = core_peak >= 0.0012 and core_share >= 0.12

        centered_bass = low_peak > 1.35 * core_peak and abs(pan_lo) < 0.15 and abs(pan_core) > abs(pan_wide) + 0.06
        if core_active and centered_bass:
            core_hi = (0.80 * pan_core + 0.20 * pan_hi) if hi_peak >= 0.0008 else pan_core
            pan_dir = 0.88 * core_hi + 0.12 * pan_wide
        elif hi_peak >= 0.0008 and pan_hi * pan_wide >= 0.0:
            blend = 0.78 * pan_wide + 0.22 * pan_hi
            pan_dir = blend if abs(blend) >= abs(pan_wide) else pan_wide
        else:
            pan_dir = pan_wide

        band_pans = np.zeros(6, dtype=np.float64)
        band_w = np.zeros(6, dtype=np.float64)
        for bi in range(6):
            bm = (freqs >= self._lat_edges[bi]) & (freqs < self._lat_edges[bi + 1])
            el = math.sqrt(float(np.sum(pl[bm])))
            er = math.sqrt(float(np.sum(pr[bm])))
            band_pans[bi] = (er - el) / max(1e-9, er + el)
            band_w[bi] = el + er
        wn = band_w / max(1e-9, float(np.sum(band_w)))
        pan_mid = float(np.sum(wn * band_pans))
        pan_std = math.sqrt(float(np.sum(wn * (band_pans - pan_mid) ** 2)))

        m_itd = (freqs >= 250.0) & (freqs <= 1800.0)
        cross = fl * np.conj(fr)
        phat = np.zeros_like(cross)
        phat[m_itd] = cross[m_itd] / (np.abs(cross[m_itd]) + 1e-9) ** 0.70
        cc = np.fft.irfft(phat, n=fft_n)
        max_lag = max(1, int(round(0.00085 * self.sr)))
        lags = np.concatenate([cc[-max_lag:], cc[: max_lag + 1]])
        pk = int(np.argmax(lags))
        lag_samp = float(pk - max_lag)
        if 0 < pk < len(lags) - 1:
            y0, y1, y2 = float(lags[pk - 1]), float(lags[pk]), float(lags[pk + 1])
            dp = y0 - 2.0 * y1 + y2
            if abs(dp) > 1e-12:
                lag_samp += max(-0.5, min(0.5, 0.5 * (y0 - y2) / dp))
        itd_ms = (lag_samp / float(self.sr)) * 1000.0
        itd_norm = max(-1.0, min(1.0, itd_ms / 0.70))

        crl = np.zeros_like(cross)
        crl[m_itd] = cross[m_itd]
        ccl = np.fft.irfft(crl, n=fft_n) * fft_n
        cclw = np.concatenate([ccl[-max_lag:], ccl[: max_lag + 1]])
        ic = max(
            0.0,
            min(1.0, float(np.max(cclw)) / (2.0 * math.sqrt(float(np.sum(pl[m_itd]) * np.sum(pr[m_itd]))) + 1e-12)),
        )
        coherence = math.sqrt(ic) * max(0.15, min(1.0, 1.05 - 1.1 * pan_std))

        conflict = False
        if abs(itd_ms) > self.cfg["itd_conflict_ms"] and abs(pan_dir) > 0.08:
            if (itd_ms > 0 and pan_dir < -0.08) or (itd_ms < 0 and pan_dir > 0.08):
                conflict = True

        timbre = np.zeros(8, dtype=np.float64)
        for bi in range(8):
            tm = (freqs >= self._tim_edges[bi]) & (freqs < self._tim_edges[bi + 1])
            timbre[bi] = math.log(float(np.mean(pm[tm])) + 1e-12) if np.any(tm) else -27.0
        timbre -= float(np.mean(timbre))
        tn = float(np.linalg.norm(timbre))
        if tn > 1e-9:
            timbre /= tn

        u_lat = (
            None
            if (conflict or self_fire)
            else max(
                -1.0,
                min(1.0, self.cfg["ild_weight"] * max(-1.0, min(1.0, pan_dir * 1.35)) + self.cfg["itd_weight"] * itd_norm),
            )
        )
        return AudioFrameFeatures(ts_ms, rms_l, rms_r, pan_wide, pan_core, pan_dir, itd_ms, u_lat, coherence, timbre, self_fire, core_active, conflict)


def run_selftest(cfg: Dict[str, Any], *, capture_test: bool = False) -> int:
    t0 = time.perf_counter()
    dpi_ok = enable_per_monitor_dpi_v2()

    # 1. Multi-band audio test
    aa = MultiBandAudioAnalyzer(cfg)
    sr = cfg["audio"]["sample_rate"]
    t = np.arange(sr // 10) / float(sr)
    bass = 0.45 * np.sin(2 * np.pi * 120.0 * t)
    step = 0.14 * np.sin(2 * np.pi * 2300.0 * t)
    mix = np.stack([bass, bass + step], axis=1).astype(np.float32)
    af = aa.analyze_frame(1000.0, mix)
    assert af.pan_wide < 0.10 and af.hrtf_core_active and af.pan_dir > 0.45, f"Multi-band failed: {af}"

    # 2. GCC-PHAT ITD sign agreement test
    rng = np.random.default_rng(42)
    noise_sig = rng.standard_normal(sr // 10).astype(np.float32) * 0.2
    left_delayed = np.concatenate([np.zeros(15, dtype=np.float32), noise_sig[:-15]]) * 0.4
    right_early = noise_sig * 1.0
    af_itd = aa.analyze_frame(1500.0, np.stack([left_delayed, right_early], axis=1))
    assert af_itd.pan_dir > 0.35 and af_itd.itd_ms > 0.25 and not af_itd.conflict_veto and af_itd.u_lat is not None, (
        f"ITD sign test failed: {af_itd}"
    )

    # 3. Self-fire suppression test with 350 ms tail hold
    burst = np.stack([0.32 * np.sin(2 * np.pi * 800 * t), 0.31 * np.sin(2 * np.pi * 800 * t)], axis=1).astype(np.float32)
    f1 = aa.analyze_frame(2000.0, burst)
    f2 = aa.analyze_frame(2200.0, np.stack([0.01 * step, step], axis=1).astype(np.float32))
    f3 = aa.analyze_frame(2400.0, np.stack([0.01 * step, step], axis=1).astype(np.float32))
    assert f1.self_fire and f2.self_fire and (not f3.self_fire), "Self-fire tail failed"

    # 4. End-to-end Minimap CCW visual rotation -> clockwise yaw -> spherical Front & Back
    yy, xx = np.mgrid[:128, :128]
    base_map = np.zeros((128, 128, 3), dtype=np.uint8)
    base_map[((xx - 40) ** 2 + (yy - 71) ** 2) < 20] = 180
    base_map[35:42, 20:105] = 210
    base_map[83:105, 77:84] = 155

    tr_front = MapRotationTracker()
    tr_front.seed(base_map)
    ks_front = KinematicFrontBackSolver(cfg)
    lbl_front = "unknown"
    for idx, turn_right_deg in enumerate([0.0, 4.0, 8.0, 12.0]):
        rot_img = np.asarray(Image.fromarray(base_map).rotate(turn_right_deg, resample=Image.Resampling.BILINEAR), dtype=np.uint8)
        res = tr_front.process(rot_img, idx * 0.08) if idx > 0 else CompassResult(0.0, 0.0, 0.0, 1.0, 0)
        yaw_cw = tracker_yaw_to_clockwise_listener_yaw(res.unwrapped_yaw_deg)
        u_front = 0.72 * math.sin(math.radians(35.0 - turn_right_deg))
        lbl_front, _, _ = ks_front.push_and_solve(3000.0 + idx * 80.0, yaw_cw, u_front, epoch_id=0)
    assert lbl_front == "front", f"End-to-end front test failed: got {lbl_front}"
    held_lbl, _, _ = ks_front.get_held(3000.0 + 600.0)
    assert held_lbl == "front", "Decision hold failed"

    tr_back = MapRotationTracker()
    tr_back.seed(base_map)
    ks_back = KinematicFrontBackSolver(cfg)
    lbl_back = "unknown"
    for idx, turn_right_deg in enumerate([0.0, 4.0, 8.0, 12.0]):
        rot_img = np.asarray(Image.fromarray(base_map).rotate(turn_right_deg, resample=Image.Resampling.BILINEAR), dtype=np.uint8)
        res = tr_back.process(rot_img, idx * 0.08) if idx > 0 else CompassResult(0.0, 0.0, 0.0, 1.0, 0)
        yaw_cw = tracker_yaw_to_clockwise_listener_yaw(res.unwrapped_yaw_deg)
        u_back = 0.72 * math.sin(math.radians(145.0 - turn_right_deg))
        lbl_back, _, _ = ks_back.push_and_solve(4000.0 + idx * 80.0, yaw_cw, u_back, epoch_id=0)
    assert lbl_back == "back", f"End-to-end back test failed: got {lbl_back}"

    # 5. SHM Slots 1/2/3/4 round-trip test
    tmp_shm = Path(tempfile.gettempdir()) / f"fairy_core_selftest_{os.getpid()}.bin"
    pub = ShmFrontBackPublisher(cfg, shm_path=tmp_shm)
    assert pub.ready
    try:
        now_ms = int(time.time() * 1000)
        pub.write_slot1_for_test(now_ms, 1, 2, 0.54)
        s1 = pub.read_slot1_telemetry()
        assert s1 is not None and s1["state_code"] == 1 and s1["hrtf_core_active"] and abs(s1["pan_dir"] - 0.54) < 1e-6
        pub.publish("front", True, 0.91, 12.0, 1.85, -4.5, now_ms)
        rb = pub.read_back_for_test()
        assert rb is not None and rb["magic"] == MAGIC_FB and rb["code"] == 1 and rb["locked"]
        assert rb["bearing"] == -4.5 and rb["audio_ms"] == now_ms

        # 5b. Multi-Track simultaneous Front-Left + Back-Right separation + 145-deg flip + Slot 3/4
        ring_mt = RingHeadingSyncBuffer(max_gap_ms=250.0)
        mgr = MultiTrackFrontBackManager(cfg)
        mt_res: List[Dict[str, Any]] = []
        tr_list: List[Dict[str, Any]] = []
        for idx, turn_cw in enumerate([0.0, 4.0, 8.0, 12.0]):
            t_m = 5000.0 + idx * 80.0
            ring_mt.push(t_m, turn_cw, epoch_id=0)
            tr_list = [
                {"track_id": 101, "cue_kind": 0, "u_lat": 0.72 * math.sin(math.radians(-35.0 - turn_cw)), "strength": 0.85, "rms": 0.12, "t0": 0.6, "t1": -0.4, "t2": 0.5, "t3": -0.5},
                {"track_id": 102, "cue_kind": 0, "u_lat": 0.72 * math.sin(math.radians(145.0 - turn_cw)), "strength": 0.80, "rms": 0.11, "t0": -0.5, "t1": 0.6, "t2": -0.4, "t3": 0.5},
            ]
            mt_res = mgr.update_tracks(t_m, tr_list, ring_mt, turn_cw, True, False, t_m)
        by_tid = {x["track_id"]: x for x in mt_res}
        assert by_tid[101]["fb_label"] == "front" and by_tid[102]["fb_label"] == "back", f"Multi-track FB separation failed: {mt_res}"

        solver102 = mgr.solvers[102]["solver"]
        def state102():
            return (
                mgr.solvers[102]["last_audio_ms"],
                solver102.hold_until_ms,
                sum(len(c["frames"]) for c in solver102.clusters),
            )
        before = state102()
        mgr.update_tracks(5250, tr_list[::-1], ring_mt, 12, True, True, 5240)
        mgr.update_tracks(5255, tr_list, ring_mt, 12, True, False, 5200)
        for dt in (40, 80, 120, 160):
            tail = dict(tr_list[1], rms=0.0)
            assert not mgr.update_tracks(5240 + dt, [tail], ring_mt, 145, True, False, 5240 + dt)
        assert state102() == before

        ring_mt.push(5440, 130, epoch_id=0)
        shot = dict(tr_list[0], track_id=103, u_lat=0.02)
        flank = dict(tr_list[1], u_lat=0.19)
        during = mgr.update_tracks(5440, [shot, flank], ring_mt, 130, True, True, 5440)
        assert [x["track_id"] for x in during] == [102] and 103 not in mgr.solvers
        assert mgr.solvers[102]["last_audio_ms"] == 5440 and during[0]["fb_code"] == 1
        mt_flipped = solver102.get_held_with_angle(5460, 145.0)
        assert mt_flipped[0] == "front" and abs(mt_flipped[3]) < 15.0, mt_flipped
        assert solver102.get_held_with_angle(solver102.hold_until_ms + 1, 145)[0] == "unknown"

        pub.write_slot3_for_test(now_ms, "selftesttok", False, [
            {"track_id": 101, "cue_kind": 0, "u_lat": -0.62, "strength": 0.85, "rms": 0.12},
            {"track_id": 102, "cue_kind": 1, "u_lat": 0.58, "strength": 0.72, "rms": 0.09},
        ])
        s3 = pub.read_slot3_multitrack()
        assert s3 is not None and s3["count"] == 2 and s3["tracks"][0]["track_id"] == 101 and s3["tracks"][1]["cue_kind"] == 1
        pub.publish_slot4_multifb(True, 12.0, mt_res)
        s4 = pub.read_slot4_for_test()
        assert s4 is not None and s4["magic"] == MAGIC_MULTI_FB and s4["count"] == 2 and s4["tracks"][0]["fb_code"] == 1 and s4["tracks"][1]["fb_code"] == 2
        assert s4["tracks"][0]["spread_deg"] > 0.0 and s4["tracks"][1]["spread_deg"] > 0.0
        # Verify WorldCircularTracker maintains continuity across TrackId hops during a turn
        hop_mgr = MultiTrackFrontBackManager(cfg)
        hop_ring = RingHeadingSyncBuffer()
        hop_res = []
        for idx, turn_cw in enumerate([0.0, 3.0, 6.0, 9.0, 12.0, 15.0]):
            t_h = 8000.0 + idx * 70.0
            hop_ring.push(t_h, turn_cw, epoch_id=0, speed_px_s=4.0)
            tr_hop = [{
                "track_id": 200 + idx, "cue_kind": 0,
                "u_lat": 0.78 * math.sin(math.radians(140.0 - turn_cw)),
                "strength": 0.82, "rms": 0.11, "t0": 0.5, "t1": 0.5, "t2": 0.5, "t3": 0.5, "purity": 1.0,
            }]
            hop_res = hop_mgr.update_tracks(t_h, tr_hop, hop_ring, turn_cw, True, False, t_h)
        assert hop_res and hop_res[0]["fb_label"] == "back" and hop_res[0]["multi_safe"], f"TrackId-hop continuity failed: {hop_res}"
    finally:
        pub.close()
        try:
            tmp_shm.unlink(missing_ok=True)
        except OSError:
            pass

    # 6. Binaural channel-bias compensation check (1 dB right bias cancelled by channel_bias_db=1.0)
    raw_bands = np.ones((28, 4), dtype=float)
    raw_bands[:, 1] = 10.0 ** (1.0 / 10.0)  # right +1 dB power
    raw_bands[:, 2] = np.sqrt(raw_bands[:, 0] * raw_bands[:, 1])
    raw_bands[:, 3] = 0.0
    f_unbiased = binaural.features(raw_bands, 1, channel_bias_db=0.0)
    f_comp = binaural.features(raw_bands, 1, channel_bias_db=1.0)
    assert abs(f_unbiased[:, 0].mean()) > 0.05 and abs(f_comp[:, 0].mean()) < 1e-9, "Bias compensation failed"

    # 7. Auto-calibrator blank frame rejection
    cal = MinimapAutoCalibrator(cfg)
    noise = np.full((360, 360, 3), 40, dtype=np.uint8)
    roi_neg = cal.calibrate(noise, prior=(136.0, 140.0, 126.0), search_radius_px=20)
    assert not roi_neg.calibrated, "Blank frame should not calibrate"

    # 8. LiveGDICapture cached CreateDIBSection reuse check (Windows only)
    dib_rebuilds = None
    if capture_test and sys.platform == "win32":
        with LiveGDICapture() as cap:
            for _ in range(5):
                frame = cap.capture(0, 0, 160, 160)
                assert frame.shape == (160, 160, 3) and frame.dtype == np.uint8
            dib_rebuilds = cap.dib_rebuilds
            assert dib_rebuilds == 1, f"Expected single cached DIB build, got {dib_rebuilds}"

    if __package__:
        from .profile_loader import list_profiles, load_effective_config
        from .providers import create_yaw_provider
    else:
        from profile_loader import list_profiles, load_effective_config
        from providers import create_yaw_provider

    avail_profiles = list_profiles()
    assert "audio_only_generic" in avail_profiles and "visual_compass_overlay" in avail_profiles
    cfg_audio = load_effective_config(profile_arg="audio_only_generic")
    p_audio = create_yaw_provider(cfg_audio)
    assert not p_audio.requires_screen_capture
    s_audio = p_audio.step(0.0, 1000, 0)
    assert s_audio.locked and s_audio.yaw_cw_deg == 0.0 and s_audio.epoch_id == 1
    p_audio.close()

    elapsed_ms = (time.perf_counter() - t0) * 1000.0
    print(json.dumps({
        "ok": True,
        "dpi_per_monitor_v2": dpi_ok,
        "dib_rebuilds_for_5_frames": dib_rebuilds,
        "profiles_available": avail_profiles,
        "audio_only_provider_ok": True,
        "multiband_explosion_plus_step": {
            "pan_wide": round(af.pan_wide, 4),
            "pan_hrtf_core": round(af.pan_hrtf_core, 4),
            "pan_dir": round(af.pan_dir, 4),
            "hrtf_core_active": af.hrtf_core_active,
        },
        "itd_sign_right_source": {
            "pan_dir": round(af_itd.pan_dir, 4),
            "itd_ms": round(af_itd.itd_ms, 4),
            "conflict_veto": af_itd.conflict_veto,
        },
        "e2e_minimap_plus_kinematics": {
            "front_source_12deg_turn": lbl_front,
            "back_source_12deg_turn": lbl_back,
        },
        "multi_track_simultaneous_fb": {
            "track_101_front_left": by_tid[101]["fb_label"],
            "track_102_back_right": by_tid[102]["fb_label"],
            "track_102_after_145deg_turn": mt_flipped[0],
            "silent_tail_ignored": True,
            "self_fire_flank_retained": True,
            "shm_slot4_count": s4["count"],
        },
        "elapsed_ms": round(elapsed_ms, 2),
    }, ensure_ascii=False, indent=2))
    return 0


def run_dataset_replay(cfg: Dict[str, Any], dataset_dir: Optional[Path]) -> int:
    if dataset_dir is None or not dataset_dir.exists():
        print(json.dumps({"ok": False, "error": "Pass an existing --dataset directory for offline replay"}, ensure_ascii=False))
        return 2
    cal = MinimapAutoCalibrator(cfg)
    aa = MultiBandAudioAnalyzer(cfg)
    results: Dict[str, Any] = {}
    clips: List[Tuple[str, bool, float]] = []
    for cdir in sorted(p for p in dataset_dir.iterdir() if p.is_dir()):
        if not (cdir / "minimap_280x280_rgb24.raw").exists():
            continue
        meta: Dict[str, Any] = {}
        meta_p = cdir / "meta.json"
        if meta_p.exists():
            try:
                meta = json.loads(meta_p.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                meta = {}
        is_pos = bool(meta.get("expected_minimap", not cdir.name.lower().startswith("neg_")))
        fps_val = float(meta.get("fps", 30.0))
        clips.append((cdir.name, is_pos, fps_val))

    for name, is_pos, fps in clips:
        cdir = dataset_dir / name
        raw_p = cdir / "minimap_280x280_rgb24.raw"
        wav_p = cdir / "audio_48k.wav"
        frame_bytes = 280 * 280 * 3
        total_frames = raw_p.stat().st_size // frame_bytes
        sample_indices = np.linspace(0, max(0, total_frames - 1), min(12, total_frames), dtype=int)
        cal_hits = 0
        shift_recover_err_px: List[float] = []
        with open(raw_p, "rb") as f:
            for idx in sample_indices:
                f.seek(int(idx) * frame_bytes)
                img = np.frombuffer(f.read(frame_bytes), dtype=np.uint8).reshape(280, 280, 3)
                canvas = np.full((360, 360, 3), 18, dtype=np.uint8)
                canvas[14:294, 18:298] = img
                true_cx, true_cy = 136.0 + 18.0, 140.0 + 14.0
                roi = cal.calibrate(canvas, prior=(136.0, 140.0, 126.0), search_radius_px=30)
                if roi.calibrated:
                    cal_hits += 1
                    shift_recover_err_px.append(math.hypot(roi.cx - true_cx, roi.cy - true_cy))

        ring = RingHeadingSyncBuffer(max_gap_ms=float(cfg["kinematics"]["max_gap_ms"]))
        bezel = AdaptiveBezelGate(cfg)
        exp_g = ExposureGate(cfg)
        tr = create_overlay_immune_tracker(cfg, allow_rekey=True) if is_pos else None
        mm = np.memmap(raw_p, dtype=np.uint8, mode="r", shape=(total_frames, 280, 280, 3)) if tr is not None else None
        next_v_idx = 0

        aa.reset()
        solver = KinematicFrontBackSolver(cfg)
        core_active_frames = 0
        self_fire_frames = 0
        audio_total = 0
        fb_events: List[Tuple[float, str]] = []
        if wav_p.exists():
            with wave.open(str(wav_p), "rb") as w:
                sr = w.getframerate()
                win = int(0.100 * sr)
                hop = int(0.050 * sr)
                arr = np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16).astype(np.float32) / 32768.0
                if w.getnchannels() == 2:
                    arr = arr.reshape(-1, 2)
                    prev_lbl = "unknown"
                    for i in range(0, len(arr) - win, hop):
                        t_end_ms = ((i + win) / sr) * 1000.0
                        t_mid_ms = ((i + 0.5 * win) / sr) * 1000.0
                        if tr is not None and mm is not None:
                            while next_v_idx < total_frames and (next_v_idx / fps) * 1000.0 <= t_end_ms + 35.0:
                                fr = np.asarray(mm[next_v_idx])
                                vt_s = next_v_idx / fps
                                if exp_g.accepts(exp_g.measure(fr)) and bezel.accepts(bezel.measure_at(fr, 136.0, 140.0, 126.0)):
                                    res = tr.process(fr, vt_s, cx=136, cy=140, radius=118)
                                    if res.unwrapped_yaw_deg is not None:
                                        ring.push(vt_s * 1000.0, tracker_yaw_to_clockwise_listener_yaw(res.unwrapped_yaw_deg), epoch_id=int(res.epoch_id))
                                next_v_idx += 1
                        af = aa.analyze_frame(t_mid_ms, arr[i : i + win])
                        audio_total += 1
                        if af.hrtf_core_active:
                            core_active_frames += 1
                        if af.self_fire:
                            self_fire_frames += 1
                            continue
                        if is_pos and af.u_lat is not None and max(af.rms_l, af.rms_r) >= 0.0038:
                            q = ring.query(t_mid_ms)
                            if q is not None:
                                lbl, _, _ = solver.push_and_solve(
                                    t_mid_ms, q[0], af.u_lat, q[1],
                                    weight=max(af.rms_l, af.rms_r), coherence=af.coherence, timbre=af.timbre,
                                )
                                if lbl in ("front", "back") and lbl != prev_lbl:
                                    fb_events.append((round(t_mid_ms / 1000.0, 2), lbl))
                                prev_lbl = lbl

        results[name] = {
            "expected_minimap": is_pos,
            "auto_cal_samples": len(sample_indices),
            "auto_cal_locks": cal_hits,
            "median_shift_recovery_err_px": round(float(np.median(shift_recover_err_px)), 2) if shift_recover_err_px else None,
            "audio_50ms_frames": audio_total,
            "hrtf_core_active_frames": core_active_frames,
            "self_fire_suppressed_frames": self_fire_frames,
            "fb_decisions": fb_events,
        }

    print(json.dumps({"ok": True, "dataset_replay": results}, ensure_ascii=False, indent=2))
    return 0
