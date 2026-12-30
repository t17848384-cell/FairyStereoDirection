"""Unified 8192-byte stereo-shm.bin seqlock protocol (matches Shared/StereoIpcProtocol.cs v5)."""
from __future__ import annotations

import glob
import mmap
import os
import struct
import time
from pathlib import Path
from typing import Any, Dict, List, Optional

import numpy as np

# Protocol constants (single Python source of truth; mirrors Shared/StereoIpcProtocol.cs)
PROTOCOL_VERSION = 5
SHM_FILENAME = "stereo-shm.bin"
SHM_SIZE = 8192
MAX_TRACKS = 4

LEASE_OFFSET = 0
MAGIC_LEASE = 0x46534C32  # "FSL2"

TELEMETRY_OFFSET = 256
MAGIC_TELEM = 0x46535432  # "FST2"

FB_OFFSET = 512
MAGIC_FB = 0x46534632     # "FSF2"

MULTI_TRACK_OFFSET = 768
MAGIC_MULTI = 0x46534D33  # "FSM3"

MULTI_FB_OFFSET = 1024
MAGIC_MULTI_FB = 0x46534234  # "FSB4"

SPATIAL_BANDS = 28
SPATIAL_OFFSET = 1280
SPATIAL_PAYLOAD = SPATIAL_BANDS * 4 * 4  # 448 bytes
SPATIAL_MAGIC = 0x46424131               # "FBA1"
CENTER_PROBE_MAGIC = 0x46435031          # "FCP1"

SPLIT_OFFSET = SPATIAL_OFFSET + SPATIAL_PAYLOAD  # 1728
SPLIT_MAGIC = 0x46425332                         # "FBS2"

RATE_OFFSET = SPLIT_OFFSET + 16 + 2 * SPATIAL_PAYLOAD  # 2640
RATE_MAGIC = 0x46535231                                # "FSR1"

MULTI_SPATIAL_OFFSET = 3072
MULTI_SPATIAL_MAGIC = 0x464D5334                       # "FMS4"
MULTI_SPATIAL_HDR_SIZE = 24
MULTI_SPATIAL_ENTRY_HDR_SIZE = 16
MULTI_SPATIAL_ENTRY_SIZE = MULTI_SPATIAL_ENTRY_HDR_SIZE + SPATIAL_PAYLOAD  # 464


class ShmFrontBackPublisher:
    """Seqlock IPC client/publisher for stereo-shm.bin Slots 0..4 and Spatial/Split/Rate extensions."""

    def __init__(self, cfg: Optional[Dict[str, Any]] = None, shm_path: Optional[Path] = None) -> None:
        self.cfg = cfg or {}
        self.size = SHM_SIZE
        self.offset = FB_OFFSET
        self.magic = MAGIC_FB
        self.multi_offset = MULTI_TRACK_OFFSET
        self.multi_magic = MAGIC_MULTI
        self.multifb_offset = MULTI_FB_OFFSET
        self.multifb_magic = MAGIC_MULTI_FB
        self.seq = 0
        self.multifb_seq = 0
        self.path = Path(shm_path) if shm_path is not None else self.discover_widget_shm()
        self._fp = None
        self._mm = None
        if self.path is not None:
            self._open(self.path)

    def discover_widget_shm(self) -> Optional[Path]:
        local_app = os.environ.get("LOCALAPPDATA", "")
        if not local_app:
            return None
        matches = glob.glob(os.path.join(local_app, "Packages", "Fairy.StereoDirection_*", "LocalState"))
        if not matches:
            return None
        # Prefer the LocalState directory with the most recently updated stereo-shm.bin / lease file.
        def _mtime(d: str) -> float:
            best = 0.0
            for name in (SHM_FILENAME, "stereo-lease.txt"):
                p = os.path.join(d, name)
                if os.path.exists(p):
                    best = max(best, os.path.getmtime(p))
            return best
        matches.sort(key=_mtime, reverse=True)
        return Path(matches[0]) / SHM_FILENAME

    def _open(self, path: Path) -> None:
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            mode = "r+b" if path.exists() else "w+b"
            self._fp = open(path, mode)
            self._fp.seek(0, os.SEEK_END)
            if self._fp.tell() < self.size:
                self._fp.truncate(self.size)
            self._mm = mmap.mmap(self._fp.fileno(), self.size, access=mmap.ACCESS_WRITE)
        except Exception:
            self.close()

    @property
    def ready(self) -> bool:
        return self._mm is not None

    def _commit(self, offset: int, magic: int, payload: bytes) -> int:
        # Continue the mapped sequence after a restart. A failed or short write
        # deliberately leaves an odd sequence until a whole payload succeeds.
        mm = self._mm
        mm.seek(offset)
        old_magic, old = struct.unpack("<ii", mm.read(8))
        if old_magic != magic or old < 0 or old >= 0x7ffffffc:
            old = 0
        odd = (old + 1) | 1
        mm.seek(offset + 4)
        if mm.write(struct.pack("<i", odd)) != 4:
            raise OSError("short sequence write")
        mm.seek(offset)
        if mm.write(struct.pack("<i", magic)) != 4:
            raise OSError("short magic write")
        mm.seek(offset + 8)
        if mm.write(payload) != len(payload):
            raise OSError("short payload write")
        mm.seek(offset + 4)
        if mm.write(struct.pack("<i", odd + 1)) != 4:
            raise OSError("short commit")
        return odd + 1

    def publish(
        self,
        fb_label: str,
        minimap_locked: bool,
        confidence: float,
        yaw_deg: float,
        kin_score: float,
        rel_deg: float = 0.0,
        audio_ms: int = 0,
    ) -> bool:
        if self._mm is None:
            return False
        code = 1 if fb_label == "front" else (2 if fb_label == "back" else 0)
        utc_ms = int(time.time() * 1000)
        payload = struct.pack(
            "<qiiddddq",
            utc_ms,
            code,
            int(minimap_locked),
            float(confidence),
            float(yaw_deg),
            float(kin_score),
            float(rel_deg),
            int(audio_ms),
        )
        self.seq = self._commit(FB_OFFSET, MAGIC_FB, payload)
        return True

    def read_slot0_lease(self) -> Optional[Dict[str, Any]]:
        if self._mm is None:
            return None
        for _ in range(4):
            self._mm.seek(LEASE_OFFSET)
            head = self._mm.read(8)
            if len(head) < 8:
                return None
            magic, s1 = struct.unpack("<ii", head)
            if magic != MAGIC_LEASE or (s1 & 1) != 0 or s1 <= 0:
                continue
            body = self._mm.read(48)
            if len(body) < 48:
                return None
            self._mm.seek(LEASE_OFFSET + 4)
            (s2,) = struct.unpack("<i", self._mm.read(4))
            if s1 == s2:
                utc_ms, active_flag = struct.unpack("<qi", body[:12])
                tok = body[12:44].decode("ascii", errors="ignore").strip("\x00 ")
                (fb_flag,) = struct.unpack("<i", body[44:48])
                return {
                    "utc_ms": utc_ms,
                    "active": active_flag != 0,
                    "token": tok,
                    "fb_enabled": fb_flag != 0,
                }
        return None

    def read_slot1_telemetry(self) -> Optional[Dict[str, Any]]:
        if self._mm is None:
            return None
        for _ in range(4):
            self._mm.seek(TELEMETRY_OFFSET)
            head = self._mm.read(8)
            if len(head) < 8:
                return None
            magic, s1 = struct.unpack("<ii", head)
            if magic != MAGIC_TELEM or (s1 & 1) != 0 or s1 <= 0:
                continue
            payload = self._mm.read(104)
            if len(payload) < 104:
                return None
            self._mm.seek(TELEMETRY_OFFSET + 4)
            (s2,) = struct.unpack("<i", self._mm.read(4))
            if s1 == s2:
                if struct.unpack_from("<i", payload, 100)[0] != PROTOCOL_VERSION:
                    return None
                utc_ms, state_code, flags, rms_l, rms_r, pan_dir, pan_core, core_peak, low_peak = struct.unpack(
                    "<qiidddddd", payload[:64]
                )
                return {
                    "utc_ms": utc_ms,
                    "state_code": state_code,
                    "flags": flags,
                    "self_fire": bool(flags & 1),
                    "hrtf_core_active": bool(flags & 2),
                    "rms_l": rms_l,
                    "rms_r": rms_r,
                    "pan_dir": pan_dir,
                    "pan_core": pan_core,
                    "core_peak": core_peak,
                    "low_peak": low_peak,
                }
        return None

    def read_slot3_multitrack(self) -> Optional[Dict[str, Any]]:
        if self._mm is None:
            return None
        for _ in range(4):
            self._mm.seek(MULTI_TRACK_OFFSET)
            head = self._mm.read(8)
            if len(head) < 8:
                return None
            magic, s1 = struct.unpack("<ii", head)
            if magic != MAGIC_MULTI or (s1 & 1) != 0 or s1 <= 0:
                continue
            meta = self._mm.read(48)
            if len(meta) < 48:
                return None
            utc_ms, count, self_fire = struct.unpack("<qii", meta[:16])
            tok = meta[16:48].decode("ascii", errors="ignore").strip("\x00 ")
            safe_count = max(0, min(MAX_TRACKS, int(count)))
            raw_tracks = self._mm.read(MAX_TRACKS * 48)
            if len(raw_tracks) < MAX_TRACKS * 48:
                return None
            owner, extension = struct.unpack("<ii", self._mm.read(8))
            bands = split = None
            analysis_rate = 48000
            multi_spectra: Dict[int, tuple] = {}
            probe = owner == 0 and extension == CENTER_PROBE_MAGIC
            if not self_fire and (probe or (owner > 0 and extension == SPATIAL_MAGIC)):
                self._mm.seek(SPATIAL_OFFSET)
                payload = self._mm.read(SPATIAL_PAYLOAD)
                if len(payload) == SPATIAL_PAYLOAD:
                    bands = np.frombuffer(payload, dtype="<f4").reshape(SPATIAL_BANDS, 4).copy()
                    if owner > 0 and self._mm.read(16) == struct.pack("<iiq", SPLIT_MAGIC, owner, utc_ms):
                        parts = self._mm.read(2 * SPATIAL_PAYLOAD)
                        if len(parts) == 2 * SPATIAL_PAYLOAD:
                            split = np.frombuffer(parts, dtype="<f4").reshape(2, SPATIAL_BANDS, 4).copy()
                    self._mm.seek(RATE_OFFSET)
                    stamp = self._mm.read(20)
                    if len(stamp) == 20:
                        tag, hz, clock, source = struct.unpack("<iiqi", stamp)
                        if (
                            tag == RATE_MAGIC
                            and source == owner
                            and clock == utc_ms
                            and hz in (44100, 48000, 88200, 96000)
                        ):
                            analysis_rate = hz
            if not self_fire and self.size >= MULTI_SPATIAL_OFFSET + MULTI_SPATIAL_HDR_SIZE:
                self._mm.seek(MULTI_SPATIAL_OFFSET)
                mhdr = self._mm.read(MULTI_SPATIAL_HDR_SIZE)
                if len(mhdr) == MULTI_SPATIAL_HDR_SIZE:
                    mmag, mcnt, mts, mhz, _ = struct.unpack("<iiqii", mhdr)
                    if mmag == MULTI_SPATIAL_MAGIC and mts == utc_ms and 1 <= mcnt <= MAX_TRACKS:
                        if mhz in (44100, 48000, 88200, 96000):
                            analysis_rate = mhz
                        for _ in range(mcnt):
                            ehdr = self._mm.read(MULTI_SPATIAL_ENTRY_HDR_SIZE)
                            epay = self._mm.read(SPATIAL_PAYLOAD)
                            if len(ehdr) == MULTI_SPATIAL_ENTRY_HDR_SIZE and len(epay) == SPATIAL_PAYLOAD:
                                mtid, mpurity, _, _ = struct.unpack("<ifii", ehdr)
                                if mtid > 0:
                                    multi_spectra[int(mtid)] = (
                                        np.frombuffer(epay, dtype="<f4").reshape(SPATIAL_BANDS, 4).copy(),
                                        float(mpurity),
                                    )
            self._mm.seek(MULTI_TRACK_OFFSET + 4)
            (s2,) = struct.unpack("<i", self._mm.read(4))
            if s1 == s2:
                tracks: List[Dict[str, Any]] = []
                for i in range(safe_count):
                    tid, cue_kind, u_lat, strength, rms, t0, t1, t2, t3 = struct.unpack_from(
                        "<iidddffff", raw_tracks, i * 48
                    )
                    tr_dict: Dict[str, Any] = {
                        "track_id": int(tid),
                        "cue_kind": int(cue_kind),
                        "u_lat": float(u_lat),
                        "strength": float(strength),
                        "rms": float(rms),
                        "t0": float(t0),
                        "t1": float(t1),
                        "t2": float(t2),
                        "t3": float(t3),
                        "purity": 1.0,
                    }
                    if owner > 0 and tid == owner and bands is not None:
                        tr_dict["bands"] = bands
                        tr_dict["analysis_rate"] = analysis_rate
                        tr_dict["purity"] = multi_spectra[int(tid)][1] if int(tid) in multi_spectra else 1.0
                        if split is not None and rms > 0:
                            tr_dict["split"] = split
                    elif int(tid) in multi_spectra and rms > 0:
                        mbands, mpurity = multi_spectra[int(tid)]
                        tr_dict["bands"] = mbands
                        tr_dict["analysis_rate"] = analysis_rate
                        tr_dict["purity"] = mpurity
                    tracks.append(tr_dict)
                center = None
                if probe and bands is not None and not any(t["rms"] > 0 for t in tracks):
                    center = bands if analysis_rate == 48000 else {"bands": bands, "analysis_rate": analysis_rate}
                return {
                    "utc_ms": int(utc_ms),
                    "count": safe_count,
                    "self_fire": bool(self_fire != 0),
                    "center_probe": center,
                    "token": tok,
                    "tracks": tracks,
                }
        return None

    def publish_slot4_multifb(self, minimap_locked: bool, yaw_deg: float, track_fbs: List[Dict[str, Any]]) -> bool:
        if self._mm is None:
            return False
        utc_ms = int(time.time() * 1000)
        safe_items = track_fbs[:MAX_TRACKS] if track_fbs else []
        count = len(safe_items)
        # Body (200 bytes -> offsets 8..207):
        #  0..23: utc_ms(q), count(i), locked(i), yaw_deg(d)
        #  24..151: 4 x 32B track records
        #  152..167: audio_ms(q), pulse_mask(i), multi_safe_mask(i)
        #  168..199: 4 x 8B spread_deg(d)
        body = bytearray(24 + MAX_TRACKS * 32 + 16 + MAX_TRACKS * 8)
        struct.pack_into("<qiid", body, 0, utc_ms, count, 1 if minimap_locked else 0, float(yaw_deg))
        for i, item in enumerate(safe_items):
            struct.pack_into(
                "<iiddd",
                body,
                24 + i * 32,
                int(item.get("track_id", 0)),
                int(item.get("fb_code", 0)),
                float(item.get("confidence", 0.0)),
                float(item.get("alpha_rel_deg", 0.0)),
                float(item.get("kin_score", 0.0)),
            )
            struct.pack_into("<d", body, 168 + i * 8, float(item.get("spread_deg", 0.0)))
        audio_ms = int(safe_items[0].get("audio_ms", 0)) if safe_items else 0
        pulse_mask = sum(1 << j for j, row in enumerate(safe_items) if row.get("pulse"))
        multi_safe_mask = sum(1 << j for j, row in enumerate(safe_items) if row.get("multi_safe"))
        struct.pack_into("<qii", body, 24 + MAX_TRACKS * 32, audio_ms, pulse_mask, multi_safe_mask)

        self.multifb_seq = self._commit(MULTI_FB_OFFSET, MAGIC_MULTI_FB, body)
        return True

    def write_slot3_for_test(self, utc_ms: int, token: str, self_fire: bool, tracks: List[Dict[str, Any]]) -> None:
        if self._mm is None:
            return
        tok_b = token.encode("ascii", errors="ignore")[:32].ljust(32, b"\x00")
        safe = tracks[:MAX_TRACKS]
        self._mm.seek(MULTI_TRACK_OFFSET)
        self._mm.write(struct.pack("<ii", MAGIC_MULTI, 1))
        buf = bytearray(48 + MAX_TRACKS * 48 + 8)
        struct.pack_into("<qii", buf, 0, utc_ms, len(safe), 1 if self_fire else 0)
        buf[16:48] = tok_b
        for i, tr in enumerate(safe):
            struct.pack_into(
                "<iidddffff",
                buf,
                48 + i * 48,
                int(tr["track_id"]),
                int(tr.get("cue_kind", 0)),
                float(tr["u_lat"]),
                float(tr.get("strength", 0.8)),
                float(tr.get("rms", 0.1)),
                float(tr.get("t0", 0.5)),
                float(tr.get("t1", -0.5)),
                float(tr.get("t2", 0.5)),
                float(tr.get("t3", -0.5)),
            )
        self._mm.write(buf)
        self._mm.seek(MULTI_TRACK_OFFSET + 4)
        self._mm.write(struct.pack("<i", 2))

    def read_slot4_for_test(self) -> Optional[Dict[str, Any]]:
        if self._mm is None:
            return None
        self._mm.seek(MULTI_FB_OFFSET)
        magic, seq, utc_ms, count, locked, yaw = struct.unpack("<iiqiid", self._mm.read(32))
        raw = self._mm.read(MAX_TRACKS * 32)
        audio_ms, mask, multi_safe_mask = struct.unpack("<qii", self._mm.read(16))
        spreads = struct.unpack("<4d", self._mm.read(32))
        items = []
        for i in range(max(0, min(MAX_TRACKS, count))):
            tid, fb_code, conf, alpha_rel, ks = struct.unpack_from("<iiddd", raw, i * 32)
            items.append(
                {
                    "track_id": tid,
                    "fb_code": fb_code,
                    "confidence": conf,
                    "alpha_rel_deg": alpha_rel,
                    "kin_score": ks,
                    "spread_deg": float(spreads[i]),
                    "multi_safe": bool(multi_safe_mask & (1 << i)),
                }
            )
        return {
            "magic": magic,
            "seq": seq,
            "utc_ms": utc_ms,
            "count": count,
            "locked": bool(locked),
            "yaw_deg": yaw,
            "tracks": items,
            "audio_ms": audio_ms,
            "pulse_mask": mask,
            "multi_safe_mask": multi_safe_mask,
        }

    def write_slot1_for_test(self, utc_ms: int, state_code: int, flags: int, pan_dir: float) -> None:
        if self._mm is None:
            return
        self._mm.seek(TELEMETRY_OFFSET)
        self._mm.write(struct.pack("<ii", MAGIC_TELEM, 1))
        self._mm.write(struct.pack("<qiidddddd", utc_ms, state_code, flags, 0.1, 0.3, pan_dir, pan_dir, 0.2, 0.05))
        self._mm.seek(TELEMETRY_OFFSET + 108)
        self._mm.write(struct.pack("<i", PROTOCOL_VERSION))
        self._mm.seek(TELEMETRY_OFFSET + 4)
        self._mm.write(struct.pack("<i", 2))

    def read_back_for_test(self) -> Optional[Dict[str, Any]]:
        if self._mm is None:
            return None
        self._mm.seek(FB_OFFSET)
        magic, seq, utc_ms, code, locked, conf, yaw, ks, rel, audio_ms = struct.unpack("<iiqiiddddq", self._mm.read(64))
        return {
            "magic": magic,
            "seq": seq,
            "utc_ms": utc_ms,
            "code": code,
            "locked": bool(locked),
            "confidence": conf,
            "yaw_deg": yaw,
            "kin_score": ks,
            "bearing": rel,
            "audio_ms": audio_ms,
        }

    def close(self) -> None:
        try:
            if self._mm is not None:
                self._mm.close()
        except Exception:
            pass
        try:
            if self._fp is not None:
                self._fp.close()
        except Exception:
            pass
        self._mm = None
        self._fp = None
