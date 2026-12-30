#!/usr/bin/env python3
"""Optional downloader for the public UC Davis CIPIC HRTF database (12 subjects).

CIPIC HRTF Database: Copyright (c) 2001 The Regents of the University of California.
All Rights Reserved. Raw HRIR files are downloaded locally into benchmark/.cache/cipic/
(gitignored) and are never redistributed inside this repository.
"""
from __future__ import annotations

import argparse
from pathlib import Path
import urllib.request

TRAIN_SUBJECTS = ("003", "008", "009", "010", "011", "012")
TEST_SUBJECTS = ("015", "017", "018", "019", "020", "021")
ALL_SUBJECTS = TRAIN_SUBJECTS + TEST_SUBJECTS

DEFAULT_CACHE_DIR = Path(__file__).resolve().parent / ".cache" / "cipic"
CIPIC_MIRROR_BASE = (
    "https://raw.githubusercontent.com/amini-allight/cipic-hrtf-database/master/standard_hrir_database"
)


def fetch_cipic(out_dir: Path = DEFAULT_CACHE_DIR, subjects=ALL_SUBJECTS) -> Path:
    out_dir.mkdir(parents=True, exist_ok=True)
    for sid in subjects:
        dest = out_dir / f"subject_{sid}_hrir_final.mat"
        if dest.exists() and dest.stat().st_size > 1_000_000:
            print(f"  [cached] {dest.name} ({dest.stat().st_size:,} B)")
            continue
        url = f"{CIPIC_MIRROR_BASE}/subject_{sid}/hrir_final.mat"
        print(f"  [fetch ] subject_{sid} ...")
        req = urllib.request.Request(url, headers={"User-Agent": "FairyStereoBenchmark/1.0"})
        with urllib.request.urlopen(req, timeout=30) as resp:
            data = resp.read()
        dest.write_bytes(data)
        print(f"  [saved ] {dest.name} ({len(data):,} B)")
    return out_dir


def main() -> int:
    ap = argparse.ArgumentParser(description="Fetch public CIPIC HRIR subjects into benchmark/.cache/cipic/")
    ap.add_argument("--out-dir", type=Path, default=DEFAULT_CACHE_DIR)
    args = ap.parse_args()
    fetch_cipic(args.out_dir)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
