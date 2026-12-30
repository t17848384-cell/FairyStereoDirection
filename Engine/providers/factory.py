"""Factory for instantiating configured YawProvider plugins."""
from __future__ import annotations

from typing import Any, Dict, Tuple

from .audio_only import AudioOnlyYawProvider
from .base import YawProvider
from .circular_minimap import CircularMinimapYawProvider

_ALIASES = {
    "audio_only": "audio_only",
    "stationary": "audio_only",
    "binaural_only": "audio_only",
    "none": "audio_only",
    "circular_minimap": "circular_minimap",
    "minimap": "circular_minimap",
    "visual_minimap": "circular_minimap",
}


def list_yaw_providers() -> Tuple[str, ...]:
    return ("audio_only", "circular_minimap")


def create_yaw_provider(cfg: Dict[str, Any]) -> YawProvider:
    yp = cfg.get("yaw_provider") or {}
    raw_type = str(yp.get("type", "circular_minimap")).strip().lower()
    canonical = _ALIASES.get(raw_type)
    if canonical == "audio_only":
        return AudioOnlyYawProvider(cfg)
    if canonical == "circular_minimap":
        return CircularMinimapYawProvider(cfg)
    raise ValueError(
        f"Unsupported yaw_provider.type={raw_type!r}. Supported: {', '.join(list_yaw_providers())}"
    )
