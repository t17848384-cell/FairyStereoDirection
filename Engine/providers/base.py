"""Base interfaces for pluggable listener-heading (yaw) providers.

Decouples the spatial audio & Bayesian fusion core from any specific visual
interface or application. A provider supplies clockwise listener yaw samples
(or a fixed zero-yaw reference for pure-audio stationary 360 localization).
"""
from __future__ import annotations

from abc import ABC, abstractmethod
from dataclasses import dataclass
from typing import Any, Dict


@dataclass(frozen=True)
class YawSample:
    """Single heading observation emitted by a YawProvider."""

    locked: bool
    yaw_cw_deg: float
    epoch_id: int
    speed_px_s: float = 0.0
    idle_mode: bool = False
    reset_fusion: bool = False
    push_to_ring: bool = True
    provider_name: str = "base"


class YawProvider(ABC):
    """Abstract interface for listener-heading estimation backends."""

    name: str = "base"
    requires_screen_capture: bool = False

    @abstractmethod
    def step(self, now_perf: float, utc_cap: int, frame_index: int) -> YawSample:
        """Acquire one heading observation at the current loop tick."""

    @abstractmethod
    def stats(self) -> Dict[str, Any]:
        """Return diagnostic counters for session telemetry."""

    def close(self) -> None:
        """Release any OS resources (e.g., GDI surfaces)."""
