#!/usr/bin/env python3
"""
Fairy Core Engine v4.3.0 — Decoupled Spatial Audio & Pluggable YawProvider 360 Daemon.

Modules:
  - ipc_shm.py              Unified 8192-byte stereo-shm.bin seqlock protocol (Slots 0..4)
  - profile_loader.py       Scene profile discovery and config merger (Engine/profiles/)
  - providers/              Pluggable YawProvider backends (audio_only, circular_minimap)
  - vision/capture_gdi.py   Cached CreateDIBSection read-only GDI screen capture
  - vision/minimap_tracker.py Overlay-immune rotation tracker & auto-calibrator
  - fusion/kinematics.py    Zero-copy RingHeadingSyncBuffer & 180-azimuth spherical solver
  - fusion/circular_tracker.py 72-bin world-frame circular Bayesian tracker
  - fusion/multi_track.py   Per-TrackId arbitration (kinematics + binaural + repeated pulse)
  - binaural.py / pulse_bearing.py Pure acoustic estimators
  - offline_tools.py        Offline multi-band analyzer, selftest, and replay harness
"""
from __future__ import annotations

import argparse
from collections import deque
import json
from pathlib import Path
import sys
import time
from typing import Any, Deque, Dict, List, Optional

import numpy as np

sys.dont_write_bytecode = True

ENGINE_DIR = Path(__file__).resolve().parent
if not __package__ and str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

if __package__:
    from .fusion.kinematics import KinematicFrontBackSolver, RingHeadingSyncBuffer, SingleSourceBearing
    from .fusion.multi_track import MultiTrackFrontBackManager
    from .ipc_shm import ShmFrontBackPublisher
    from .profile_loader import DEFAULT_CONFIG_PATH, list_profiles, load_effective_config
    from .providers import create_yaw_provider
    from .vision.capture_gdi import LiveGDICapture, enable_per_monitor_dpi_v2
    from .vision.minimap_tracker import (
        AdaptiveBezelGate,
        ExposureGate,
        MinimapAutoCalibrator,
        MinimapROI,
        OverlayImmuneTracker,
        create_overlay_immune_tracker,
        tracker_yaw_to_clockwise_listener_yaw,
        wrap_deg,
    )
else:
    from fusion.kinematics import KinematicFrontBackSolver, RingHeadingSyncBuffer, SingleSourceBearing
    from fusion.multi_track import MultiTrackFrontBackManager
    from ipc_shm import ShmFrontBackPublisher
    from profile_loader import DEFAULT_CONFIG_PATH, list_profiles, load_effective_config
    from providers import create_yaw_provider
    from vision.capture_gdi import LiveGDICapture, enable_per_monitor_dpi_v2
    from vision.minimap_tracker import (
        AdaptiveBezelGate,
        ExposureGate,
        MinimapAutoCalibrator,
        MinimapROI,
        OverlayImmuneTracker,
        create_overlay_immune_tracker,
        tracker_yaw_to_clockwise_listener_yaw,
        wrap_deg,
    )


def load_config(path: Path = DEFAULT_CONFIG_PATH, profile: Optional[str] = None) -> Dict[str, Any]:
    return load_effective_config(config_path=path, profile_arg=profile)


class StopEvent:
    """Read-only handle to the launcher's per-process Windows stop signal."""
    def __init__(self, name=None):
        self.handle = None
        if not name:
            return
        import ctypes
        from ctypes import wintypes
        import re
        if not re.fullmatch(r"Local\\FairyStereoStop_[0-9a-f]{32}", name):
            raise ValueError("invalid stop event")
        self.api = ctypes.WinDLL("kernel32", use_last_error=True)
        self.api.OpenEventW.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR)
        self.api.OpenEventW.restype = wintypes.HANDLE
        self.api.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
        self.api.WaitForSingleObject.restype = wintypes.DWORD
        self.api.CloseHandle.argtypes = (wintypes.HANDLE,)
        self.handle = self.api.OpenEventW(0x00100000, False, name)
        if not self.handle:
            raise ctypes.WinError(ctypes.get_last_error())

    def wait(self, seconds=0.0):
        if not self.handle:
            if seconds > 0:
                time.sleep(seconds)
            return False
        status = self.api.WaitForSingleObject(self.handle, max(0, round(seconds * 1000)))
        if status not in (0, 258):
            raise OSError("stop wait failed")
        return status == 0

    def close(self):
        if self.handle:
            self.api.CloseHandle(self.handle)
            self.handle = None


def run_live(
    cfg: Dict[str, Any],
    duration_s: float,
    publish_shm: bool,
    follow_lease: bool = False,
    shm_path: Optional[Path] = None,
    stop=None,
) -> int:
    stop = stop or StopEvent()
    if stop.wait():
        return 0

    yp_type = str((cfg.get("yaw_provider") or {}).get("type", "circular_minimap")).strip().lower()
    needs_capture = yp_type not in ("audio_only", "stationary", "binaural_only", "none")
    # Fail closed before opening any capture surface when desktop capture is disabled
    # for a visual yaw provider. Pure-audio profiles never touch screen capture.
    if needs_capture and not cfg.get("runtime", {}).get("desktop_capture", False):
        print(json.dumps({"ok": False, "reason": "desktop_capture_disabled"}))
        return 2

    provider = create_yaw_provider(cfg)
    ring = RingHeadingSyncBuffer(max_gap_ms=float(cfg["kinematics"]["max_gap_ms"]))
    single = SingleSourceBearing(cfg)
    multi_fb = MultiTrackFrontBackManager(cfg)
    pub = ShmFrontBackPublisher(cfg, shm_path=shm_path) if (publish_shm or follow_lease) else None

    cap_delay_ms = float(cfg["kinematics"].get("capture_delay_ms", 45.0)) if provider.requires_screen_capture else 0.0
    audio_delay_ms = float(cfg["kinematics"].get("audio_delay_ms", 35.0))

    rt = cfg.get("runtime", {})
    active_interval_s = float(rt.get("active_loop_interval_s", 0.033))
    idle_interval_s = float(rt.get("idle_loop_interval_s", 0.25))

    t_start = time.perf_counter()
    t_end = t_start + duration_s
    frames = 0
    # Bounded ring buffer prevents unbounded memory growth on 24h sessions.
    latencies_ms: Deque[float] = deque(maxlen=1000)

    try:
        while time.perf_counter() < t_end and not stop.wait():
            loop_t0 = time.perf_counter()
            utc_now = int(time.time() * 1000)

            if follow_lease and pub is not None and pub.ready:
                lease = pub.read_slot0_lease()
                if lease is not None:
                    age = utc_now - int(lease["utc_ms"])
                    if (not lease["active"]) or (not lease["fb_enabled"]) or age > 6500:
                        break

            now_perf = time.perf_counter()
            utc_cap = int(time.time() * 1000)
            sample = provider.step(now_perf, utc_cap, frames)
            utc_after = int(time.time() * 1000)

            if sample.reset_fusion:
                ring.reset_epoch()
                single.reset()
                multi_fb.reset()

            if sample.locked and sample.push_to_ring:
                ring.push(
                    float(utc_after) - cap_delay_ms,
                    sample.yaw_cw_deg,
                    epoch_id=sample.epoch_id,
                    speed_px_s=sample.speed_px_s,
                )

            if pub is not None and pub.ready:
                s1 = pub.read_slot1_telemetry()
                s3 = pub.read_slot3_multitrack()
                if not sample.locked:
                    multi_fb.pause(
                        utc_after,
                        not s3 or bool(s3["self_fire"]) or sum(t.get("rms", 0.0) > 0 for t in s3["tracks"]) > 1,
                    )
                track_fbs: List[Dict[str, Any]] = []
                if sample.locked and s3 is not None and abs(utc_after - int(s3["utc_ms"])) < 350:
                    track_fbs = multi_fb.update_tracks(
                        float(utc_after),
                        s3["tracks"],
                        ring,
                        sample.yaw_cw_deg,
                        sample.locked,
                        bool(s3["self_fire"]),
                        float(s3["utc_ms"]),
                        s3.get("center_probe"),
                        ring_delay_ms=audio_delay_ms,
                    )

                paired = s1 and s3 and s1["utc_ms"] == s3["utc_ms"]
                fb_label, fb_conf, kin_score_out, rel = single.update(
                    utc_after,
                    s1 if paired else None,
                    ring,
                    sample.yaw_cw_deg,
                    sample.locked,
                    len(track_fbs),
                    ring_delay_ms=audio_delay_ms,
                )
                if publish_shm:
                    pub.publish(fb_label, sample.locked, fb_conf, sample.yaw_cw_deg, kin_score_out, rel, single.last_ms)
                    pub.publish_slot4_multifb(sample.locked, sample.yaw_cw_deg, track_fbs)

            frames += 1
            latencies_ms.append((time.perf_counter() - loop_t0) * 1000.0)
            target_interval = idle_interval_s if sample.idle_mode else active_interval_s
            sleep_rem = target_interval - (time.perf_counter() - loop_t0)
            if sleep_rem > 0.001:
                if stop.wait(sleep_rem):
                    break
    finally:
        if publish_shm and pub is not None and pub.ready:
            try:
                pub.publish("unknown", False, 0.0, 0.0, 0.0)
                pub.publish_slot4_multifb(False, 0.0, [])
            except Exception:
                pass
        provider.close()
        if pub is not None:
            pub.close()

    pstats = provider.stats()
    out_summary = {
        "ok": True,
        "active_profile": cfg.get("active_profile", "default"),
        "yaw_provider": pstats.get("provider", provider.name),
        "requires_screen_capture": bool(provider.requires_screen_capture),
        "screen_physical": pstats.get("screen_physical", [0, 0]),
        "frames": frames,
        "minimap_locks": pstats.get("minimap_locks", 0),
        "recalibrations": pstats.get("recalibrations", 0),
        "dib_rebuilds": pstats.get("dib_rebuilds", 0),
        "p50_frame_ms": round(float(np.percentile(latencies_ms, 50)), 2) if latencies_ms else 0.0,
        "p95_frame_ms": round(float(np.percentile(latencies_ms, 95)), 2) if latencies_ms else 0.0,
        "shm_published": bool(publish_shm and pub is not None),
    }
    print(json.dumps(out_summary, ensure_ascii=False, indent=2))
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description="Fairy Core Engine v4.3.0 — Spatial Audio Accessibility Engine")
    ap.add_argument("--config", type=Path, default=DEFAULT_CONFIG_PATH)
    ap.add_argument("--profile", type=str, default=None, help="Scene profile name (Engine/profiles/) or JSON path")
    ap.add_argument("--list-profiles", action="store_true", help="List available scene profiles and exit")
    ap.add_argument("--mode", choices=["selftest", "replay", "live"], default="selftest")
    ap.add_argument("--dataset", type=Path, default=None, help="Offline paired replay dataset directory")
    ap.add_argument("--shm-path", type=Path, default=None, help="Explicit stereo-shm.bin path from StereoCapture")
    ap.add_argument("--duration", type=float, default=1.5, help="Duration in seconds for live probe mode")
    ap.add_argument("--publish-shm", action="store_true", help="Publish Front/Back telemetry to stereo-shm.bin")
    ap.add_argument("--follow-lease", action="store_true", help="Exit automatically when Slot 0 stops or disables 360 mode")
    ap.add_argument("--stop-event", help="Named stop event from the launcher")
    args = ap.parse_args()
    if args.list_profiles:
        print(json.dumps({"profiles": list_profiles()}, ensure_ascii=False, indent=2))
        return 0
    cfg = load_config(args.config, profile=args.profile)
    if args.mode == "selftest":
        if __package__:
            from .offline_tools import run_selftest
        else:
            from offline_tools import run_selftest
        return run_selftest(cfg)
    if args.mode == "replay":
        if __package__:
            from .offline_tools import run_dataset_replay
        else:
            from offline_tools import run_dataset_replay
        return run_dataset_replay(cfg, args.dataset)
    stop = StopEvent(args.stop_event)
    try:
        return run_live(cfg, args.duration, args.publish_shm, args.follow_lease, shm_path=args.shm_path, stop=stop)
    finally:
        stop.close()


if __name__ == "__main__":
    raise SystemExit(main())
