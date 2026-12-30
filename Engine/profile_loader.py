"""Scene profile discovery and deep-merge configuration loader."""
from __future__ import annotations

import copy
import json
import os
from pathlib import Path
from typing import Any, Dict, List, Optional

ENGINE_DIR = Path(__file__).resolve().parent
DEFAULT_CONFIG_PATH = ENGINE_DIR / "config.json"
PROFILES_DIR = ENGINE_DIR / "profiles"


def deep_merge(base: Dict[str, Any], override: Dict[str, Any]) -> Dict[str, Any]:
    """Return a deep copy of base recursively updated with override."""
    out = copy.deepcopy(base)
    for k, v in override.items():
        if isinstance(v, dict) and isinstance(out.get(k), dict):
            out[k] = deep_merge(out[k], v)
        else:
            out[k] = copy.deepcopy(v)
    return out


def list_profiles(profiles_dir: Path = PROFILES_DIR) -> List[str]:
    if not profiles_dir.exists():
        return []
    return sorted(p.stem for p in profiles_dir.glob("*.json") if p.is_file())


def resolve_profile_path(profile_spec: str, profiles_dir: Path = PROFILES_DIR) -> Path:
    cand = Path(profile_spec)
    if cand.is_file():
        return cand
    if cand.suffix.lower() != ".json":
        named = profiles_dir / f"{profile_spec}.json"
        if named.is_file():
            return named
    else:
        named = profiles_dir / cand.name
        if named.is_file():
            return named
    raise FileNotFoundError(
        f"Profile {profile_spec!r} not found. Available: {', '.join(list_profiles(profiles_dir)) or '(none)'}"
    )


def load_effective_config(
    config_path: Path = DEFAULT_CONFIG_PATH,
    profile_arg: Optional[str] = None,
    profiles_dir: Optional[Path] = None,
) -> Dict[str, Any]:
    """Load base config.json and merge the selected scene profile (CLI > env > config)."""
    with open(config_path, "r", encoding="utf-8") as f:
        base = json.load(f)

    pdir = profiles_dir if profiles_dir is not None else (config_path.resolve().parent / "profiles")
    explicit = profile_arg or os.environ.get("FAIRY_STEREO_PROFILE")
    selected = explicit or base.get("active_profile")
    if not selected:
        return base

    try:
        prof_path = resolve_profile_path(str(selected), profiles_dir=pdir)
    except FileNotFoundError:
        if explicit:
            raise
        return base

    with open(prof_path, "r", encoding="utf-8") as f:
        overlay = json.load(f)
    merged = deep_merge(base, overlay)
    merged["active_profile"] = overlay.get("profile_id", prof_path.stem)
    merged["active_profile_path"] = str(prof_path)
    return merged
