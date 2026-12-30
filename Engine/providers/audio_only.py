"""Pure-audio stationary YawProvider (zero screen capture, application-agnostic).

Enables 360-degree binaural localization (28-band spectral/phase CASA Glimpse
and Bayesian circular tracking) across arbitrary desktop apps, media players,
or spatial audio streams without GDI screen capture or visual HUD assumptions.
"""
from __future__ import annotations

from typing import Any, Dict

from .base import YawProvider, YawSample


class AudioOnlyYawProvider(YawProvider):
    """Supplies a constant 0-degree reference frame so pure binaural 360 runs anywhere."""

    name: str = "audio_only"
    requires_screen_capture: bool = False

    def __init__(self, cfg: Dict[str, Any]) -> None:
        self.cfg = cfg
        self.frames = 0

    def step(self, now_perf: float, utc_cap: int, frame_index: int) -> YawSample:
        self.frames += 1
        return YawSample(
            locked=True,
            yaw_cw_deg=0.0,
            epoch_id=1,
            speed_px_s=0.0,
            idle_mode=False,
            reset_fusion=False,
            push_to_ring=True,
            provider_name=self.name,
        )

    def stats(self) -> Dict[str, Any]:
        return {
            "provider": self.name,
            "requires_screen_capture": False,
            "screen_physical": [0, 0],
            "minimap_locks": self.frames,
            "recalibrations": 0,
            "dib_rebuilds": 0,
        }
