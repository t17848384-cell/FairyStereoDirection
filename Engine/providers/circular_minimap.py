"""Read-only circular rotating minimap YawProvider (optional visual heading plugin).

Uses cached GDI CreateDIBSection screen capture, exposure + bezel presence gates,
and overlay-immune log-polar FFT + 2D phase correlation to recover clockwise
listener yaw without reading target process memory or injecting hooks.
"""
from __future__ import annotations

import math
import time
from typing import Any, Dict, Optional, Tuple

from .base import YawProvider, YawSample

if __package__ and "." in __package__:
    from ..vision.capture_gdi import LiveGDICapture, enable_per_monitor_dpi_v2
    from ..vision.minimap_tracker import (
        AdaptiveBezelGate,
        ExposureGate,
        MinimapAutoCalibrator,
        MinimapROI,
        create_overlay_immune_tracker,
        tracker_yaw_to_clockwise_listener_yaw,
    )
else:
    from vision.capture_gdi import LiveGDICapture, enable_per_monitor_dpi_v2
    from vision.minimap_tracker import (
        AdaptiveBezelGate,
        ExposureGate,
        MinimapAutoCalibrator,
        MinimapROI,
        create_overlay_immune_tracker,
        tracker_yaw_to_clockwise_listener_yaw,
    )


class CircularMinimapYawProvider(YawProvider):
    """Recovers listener yaw and movement speed from a circular rotating HUD minimap."""

    name: str = "circular_minimap"
    requires_screen_capture: bool = True

    def __init__(self, cfg: Dict[str, Any]) -> None:
        self.cfg = cfg
        enable_per_monitor_dpi_v2()
        self.cap = LiveGDICapture()
        self.cal = MinimapAutoCalibrator(cfg)
        self.bezel = AdaptiveBezelGate(cfg)
        self.exposure = ExposureGate(cfg)
        self.tracker = create_overlay_immune_tracker(cfg, allow_rekey=True)

        mm = cfg.get("minimap", {})
        rt = cfg.get("runtime", {})
        self.recal_after_s = float(mm.get("recalibrate_after_lost_s", 1.5))
        self.wall_min = float(mm.get("wall_structure_min", 0.13))
        self.search_radius_px = int(mm.get("search_radius_px", 24))
        self.idle_backoff_after_s = float(rt.get("idle_backoff_after_s", 3.0))
        self.active_recal_s = float(rt.get("active_recal_interval_s", 0.35))
        self.idle_recal_s = float(rt.get("idle_recal_interval_s", 1.2))

        now = time.perf_counter()
        self.t_start = now
        self.last_lock_t = now
        self.last_recal_t = -1e9
        self.prev_cap_t = now
        self.locked_roi: Optional[MinimapROI] = None
        self.last_screen: Tuple[int, int] = (0, 0)
        self.px = self.py = self.pr = 0.0
        self.box_x = self.box_y = self.box_w = self.box_h = 0
        self.yaw_out = 0.0
        self.prev_dx = self.prev_dy = 0.0
        self.locks = 0
        self.recalibrations = 0

    def _refresh_screen_geometry(self) -> bool:
        sw, sh = self.cap.physical_screen_size()
        if (sw, sh) == self.last_screen:
            return False
        self.locked_roi = None
        self.last_screen = (sw, sh)
        self.px, self.py, self.pr = self.cal.default_prior(sw, sh)
        margin = self.pr * 1.45
        # Support circular minimaps located in any quadrant while keeping top-left
        # capture box identical to legacy (0, 0, px + 1.45*pr, py + 1.45*pr).
        self.box_x = max(0, int(math.floor(self.px - margin))) if self.px > margin else 0
        self.box_y = max(0, int(math.floor(self.py - margin))) if self.py > margin else 0
        right = min(sw, int(round(self.px + margin)))
        bottom = min(sh, int(round(self.py + margin)))
        self.box_w = max(1, right - self.box_x)
        self.box_h = max(1, bottom - self.box_y)
        self.tracker = create_overlay_immune_tracker(self.cfg, allow_rekey=True)
        return True

    def step(self, now_perf: float, utc_cap: int, frame_index: int) -> YawSample:
        reset_fusion = self._refresh_screen_geometry()
        idle_mode = self.locked_roi is None and (now_perf - self.last_lock_t) >= self.idle_backoff_after_s
        recal_interval = self.idle_recal_s if idle_mode else self.active_recal_s
        due_recal = self.locked_roi is None and (now_perf - self.last_recal_t) >= (recal_interval if frame_index > 0 else 0.0)

        img = self.cap.capture(self.box_x, self.box_y, self.box_w, self.box_h) if (self.locked_roi is not None or due_recal) else None
        now_after = time.perf_counter()
        is_locked = False
        speed_px_s = 0.0
        push_to_ring = False

        if self.locked_roi is not None and img is not None:
            exp_m = self.exposure.measure(img)
            bez_m = (
                self.bezel.measure_at(img, self.locked_roi.cx, self.locked_roi.cy, self.locked_roi.r_outer)
                if self.exposure.accepts(exp_m)
                else None
            )
            if bez_m is not None and self.bezel.accepts(bez_m):
                res = self.tracker.process(
                    img,
                    now_after - self.t_start,
                    cx=int(round(self.locked_roi.cx)),
                    cy=int(round(self.locked_roi.cy)),
                    radius=int(round(self.locked_roi.r_inner)),
                    already_cropped=False,
                )
                if res.unwrapped_yaw_deg is not None:
                    is_locked = True
                    dt_cap = max(0.01, now_after - self.prev_cap_t)
                    if res.dx is not None and res.dy is not None:
                        ddx = float(res.dx) - self.prev_dx
                        ddy = float(res.dy) - self.prev_dy
                        if math.hypot(ddx, ddy) < 12.0:
                            speed_px_s = math.hypot(ddx, ddy) / dt_cap
                        self.prev_dx, self.prev_dy = float(res.dx), float(res.dy)
                    self.prev_cap_t = now_after
                    self.last_lock_t = now_after
                    self.yaw_out = tracker_yaw_to_clockwise_listener_yaw(res.unwrapped_yaw_deg)
                    self.locks += 1
                    push_to_ring = True
            elif (now_after - self.last_lock_t) >= self.recal_after_s:
                self.locked_roi = None
                reset_fusion = True

        if due_recal and img is not None:
            self.last_recal_t = now_after
            self.recalibrations += 1
            local_prior = (self.px - self.box_x, self.py - self.box_y, self.pr)
            roi = self.cal.calibrate(img, prior=local_prior, search_radius_px=self.search_radius_px)
            if roi.calibrated:
                cand_tracker = create_overlay_immune_tracker(self.cfg, allow_rekey=True)
                cand_tracker.seed(
                    img,
                    cx=int(round(roi.cx)),
                    cy=int(round(roi.cy)),
                    radius=int(round(roi.r_inner)),
                    already_cropped=False,
                )
                if cand_tracker.last_feature_std >= 0.25 and cand_tracker.last_wall_score >= self.wall_min:
                    self.locked_roi = roi
                    self.last_lock_t = now_after
                    idle_mode = False
                    self.tracker = cand_tracker
                    self.yaw_out = 0.0
                    self.prev_dx = self.prev_dy = 0.0
                    self.prev_cap_t = now_after
                    reset_fusion = True
                    is_locked = True
                    push_to_ring = True
                    self.locks += 1

        return YawSample(
            locked=is_locked,
            yaw_cw_deg=self.yaw_out,
            epoch_id=int(self.tracker.epoch_id),
            speed_px_s=speed_px_s,
            idle_mode=idle_mode,
            reset_fusion=reset_fusion,
            push_to_ring=push_to_ring,
            provider_name=self.name,
        )

    def stats(self) -> Dict[str, Any]:
        return {
            "provider": self.name,
            "requires_screen_capture": True,
            "screen_physical": list(self.last_screen),
            "minimap_locks": self.locks,
            "recalibrations": self.recalibrations,
            "dib_rebuilds": self.cap.dib_rebuilds,
        }

    def close(self) -> None:
        self.cap.close()
