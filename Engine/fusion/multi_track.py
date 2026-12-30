"""Per-TrackId front/back arbitration combining kinematics, binaural matching, and repeated pulse bearing."""
from __future__ import annotations

import math
from typing import Any, Dict, List

import numpy as np

if __package__ and "." in __package__:
    from .. import binaural
    from .. import pulse_bearing
    from ..fusion.circular_tracker import WorldCircularTracker
    from ..fusion.kinematics import KinematicFrontBackSolver, RingHeadingSyncBuffer
    from ..vision.minimap_tracker import wrap_deg
else:
    import binaural
    import pulse_bearing
    from fusion.circular_tracker import WorldCircularTracker
    from fusion.kinematics import KinematicFrontBackSolver, RingHeadingSyncBuffer
    from vision.minimap_tracker import wrap_deg


class MultiTrackFrontBackManager:
    """Per-TrackId + world-frame circular Bayesian 360° solver for STFT DUET multi-source tracks."""

    def __init__(self, cfg: Dict[str, Any]) -> None:
        self.cfg = cfg
        self.solvers: Dict[int, Dict[str, Any]] = {}
        # Slot 3 bands are computed from gain-corrected PCM in SessionRunner.
        # Direct callers of binaural.features may still calibrate raw bands.
        self.profile = binaural.load_profile(
            cfg["audio"].get("binaural_profile", False),
            channel_bias_db=0.0,
            profile_path=cfg["audio"].get("binaural_profile_path"),
        )
        self.matches = binaural.ConsecutiveMatches() if self.profile else None
        self.broadband = binaural.BroadbandCheck() if self.profile else None
        self.filtered = binaural.FilteredCheck() if self.profile else None
        k = cfg["kinematics"]
        min_turn = k["yaw_span_deg_aggressive" if k["mode"] == "aggressive" else "yaw_span_deg_conservative"]
        self.pulse = pulse_bearing.RepeatedPulse(min_turn) if cfg["audio"].get("repeated_pulse", False) else None
        self.circular = WorldCircularTracker(cfg)

    def reset(self) -> None:
        self.solvers.clear()
        self.circular.reset()
        if self.matches:
            self.matches = binaural.ConsecutiveMatches()
            self.broadband.reset()
            self.filtered.reset()
        if self.pulse:
            self.pulse.clear()

    def pause(self, ts_ms: float, contaminated: bool = False) -> None:
        self.solvers.clear()
        if contaminated:
            self.circular.reset()
        if self.matches:
            self.matches = binaural.ConsecutiveMatches()
            self.broadband.reset()
            self.filtered.reset()
        if self.pulse:
            self.pulse.pause(ts_ms, contaminated)

    def update_tracks(
        self,
        ts_ms: float,
        tracks: List[Dict[str, Any]],
        ring: RingHeadingSyncBuffer,
        yaw_now_cw: float,
        is_locked: bool,
        self_fire: bool,
        query_ts_ms: float,
        center_probe=None,
        ring_delay_ms: float = 0.0,
    ) -> List[Dict[str, Any]]:
        if not is_locked:
            self.pause(ts_ms, self_fire or sum(t.get("rms", 0.0) > 0 for t in tracks) > 1)
            return []

        stale = [tid for tid, rec in self.solvers.items() if (ts_ms - rec["last_seen_ms"]) > 1800.0]
        for tid in stale:
            del self.solvers[tid]

        acoustic = pulse = broadband = filtered = None
        allowed = not self_fire and -50 <= ts_ms - query_ts_ms <= 120
        ring_t = float(query_ts_ms) - ring_delay_ms
        q_audio = None if self_fire else ring.query(ring_t)
        dom_binaural = binaural.select_dominant_single(tracks, min_rms=0.0026, dom_ratio=1.45)
        binaural_owner_tid = int(dom_binaural[0]["track_id"]) if len(dom_binaural) == 1 else -1
        raw_live = [t for t in tracks if int(t.get("track_id", 0)) > 0 and float(t.get("rms", 0.0)) > 0.0]
        dom_pulse = binaural.select_dominant_single(raw_live, min_rms=0.0001, dom_ratio=1.40) if len(raw_live) == 2 else raw_live
        pulse_owner_tid = int(dom_pulse[0]["track_id"]) if len(dom_pulse) == 1 else (int(self.pulse.owner) if (self.pulse and self.pulse.owner) else -1)
        if self.matches:
            acoustic = self.matches.update(self.profile, tracks, query_ts_ms, ring.epoch_id, allowed)
            broadband = self.broadband.update(self.profile, tracks, query_ts_ms, ring.epoch_id, allowed)
            if (
                acoustic is None
                or (
                    broadband is not None
                    and abs(broadband[0]) < 40
                    and 40 <= abs(acoustic[0]) <= 45
                    and acoustic[0] * broadband[0] > 0
                )
            ):
                acoustic = broadband
            filtered = self.filtered.update(self.profile, tracks, query_ts_ms, ring.epoch_id, allowed)

        player_speed = ring.query_speed(ring_t) if hasattr(ring, "query_speed") else 0.0
        if self.pulse:
            p_yaw, p_ep = q_audio if q_audio is not None else (yaw_now_cw, ring.epoch_id)
            pulse = self.pulse.update(
                tracks, query_ts_ms, p_yaw, p_ep,
                allowed and (q_audio is not None or ring_delay_ms == 0.0),
                center_probe,
                player_speed_px_s=player_speed,
            )

        anchors: Dict[int, tuple] = {}
        per_track_direct: Dict[int, Dict[str, Any]] = {}

        out: List[Dict[str, Any]] = []
        for tr in tracks[:4]:
            tid = int(tr["track_id"])
            if tid <= 0 or not (float(tr.get("rms", 0.0)) >= 0.0026):
                continue
            if self_fire and abs(float(tr["u_lat"])) < 0.17:
                continue
            rec = self.solvers.get(tid)
            if rec is None:
                rec = {"solver": KinematicFrontBackSolver(self.cfg), "last_seen_ms": ts_ms, "last_audio_ms": -1.0}
                self.solvers[tid] = rec
            rec["last_seen_ms"] = ts_ms
            solver: KinematicFrontBackSolver = rec["solver"]

            if query_ts_ms > rec["last_audio_ms"]:
                rec["last_audio_ms"] = query_ts_ms
                if q_audio is not None:
                    q_yaw, q_ep = q_audio
                    t_vec = np.array(
                        [
                            float(tr.get("t0", 0.0)),
                            float(tr.get("t1", 0.0)),
                            float(tr.get("t2", 0.0)),
                            float(tr.get("t3", 0.0)),
                        ],
                        dtype=np.float64,
                    )
                    tn = float(np.linalg.norm(t_vec))
                    timbre = (t_vec / tn) if tn > 1e-6 else None
                    coh_proxy = 0.78 if int(tr.get("cue_kind", 0)) != 1 else 0.72
                    u_val = max(-1.0, min(1.0, float(tr["u_lat"])))
                    solver.push_and_solve(
                        float(query_ts_ms),
                        q_yaw,
                        u_val,
                        q_ep,
                        weight=max(0.01, float(tr.get("rms", 0.05))),
                        coherence=coh_proxy,
                        timbre=timbre,
                        player_speed_px_s=player_speed,
                        is_multi=(len(raw_live) >= 2),
                    )

            lbl, conf, ks, alpha_rel = solver.get_held_with_angle(float(ts_ms), current_yaw_cw=yaw_now_cw)
            anchor_kind = "kinematics" if lbl != "unknown" else ""
            tr_pulse = False
            conflicted = False
            tr_pulse_val = pulse if (pulse is not None and (pulse_owner_tid < 0 or tid == pulse_owner_tid)) else None
            tr_broadband = broadband if (broadband is not None and (binaural_owner_tid < 0 or tid == binaural_owner_tid)) else None
            tr_acoustic = acoustic if (acoustic is not None and (binaural_owner_tid < 0 or tid == binaural_owner_tid)) else None
            tr_filtered = filtered if (filtered is not None and (binaural_owner_tid < 0 or tid == binaural_owner_tid)) else None

            if tr_pulse_val is not None:
                alpha_rel, conf = tr_pulse_val
                pulse_label = "front" if abs(alpha_rel) < 90 else "back"
                if lbl not in ("unknown", pulse_label):
                    lbl, conf, ks, alpha_rel = "unknown", 0.0, 0.0, 0.0
                    conflicted = True
                else:
                    lbl, ks = pulse_label, conf
                    tr_pulse = True
                    anchor_kind = "pulse"
            elif lbl != "unknown" and self.pulse and allowed and (pulse_owner_tid < 0 or tid == pulse_owner_tid):
                refined = self.pulse.refine(tr, query_ts_ms, alpha_rel)
                if refined is not None:
                    alpha_rel = refined
                    tr_pulse = True
                    anchor_kind = "pulse"

            if (
                not tr_pulse
                and not conflicted
                and lbl == "front"
                and tr_broadband is not None
                and abs(tr_broadband[0]) <= 45
                and abs(alpha_rel) <= 45
                and alpha_rel * tr_broadband[0] > 0
                and abs(tr_broadband[0] - alpha_rel) > 8
            ):
                alpha_rel, conf = tr_broadband
                ks = 0.0
                anchor_kind = "broadband"

            if not tr_pulse and not conflicted and tr_acoustic is not None and (
                lbl == "unknown"
                or (
                    int(tr.get("cue_kind", 0)) != 1
                    and float(ts_ms) - solver.held_set_ms > 120.0
                    and abs(float(wrap_deg(tr_acoustic[0] - alpha_rel))) > 15.0
                )
            ):
                if lbl != "unknown" and ((abs(tr_acoustic[0]) < 90.0) != (abs(alpha_rel) < 90.0)):
                    solver.hold_until_ms = -1e12
                alpha_rel, conf = tr_acoustic
                lbl = "front" if abs(alpha_rel) < 90 else "back"
                ks = 0.0
                anchor_kind = "binaural"
            elif not tr_pulse and not conflicted and lbl == "unknown" and tr_filtered is not None:
                alpha_rel, conf = tr_filtered
                lbl, ks = "front", 0.0
                anchor_kind = "filtered"

            # Near-rear pinna shallow check (146..174 deg) feeds anchor into circular tracker
            if not tr_pulse and not conflicted and lbl == "unknown" and allowed and self.profile is not None and tr.get("bands") is not None:
                if float(tr.get("purity", 1.0)) >= 0.55:
                    rear_ang = self.profile.rear_shallow(tr["bands"], float(tr["u_lat"]))
                    if rear_ang is not None:
                        anchors[tid] = (rear_ang, 0.56, "rear_shallow")

            if lbl != "unknown":
                lateral = math.sin(math.radians(alpha_rel))
                observed = float(tr["u_lat"])
                if observed * lateral < -1e-6 or (not tr_pulse and abs(observed) > 1.10 * abs(lateral) + 0.18):
                    lbl, conf, ks, alpha_rel = "unknown", 0.0, 0.0, 0.0
                    conflicted = True
                else:
                    anchors[tid] = (alpha_rel, conf, anchor_kind or "binaural")

            per_track_direct[tid] = {
                "tr": tr,
                "lbl": lbl,
                "conf": conf,
                "ks": ks,
                "alpha_rel": alpha_rel,
                "pulse": tr_pulse,
                "anchor_kind": anchor_kind,
                "conflicted": conflicted,
            }

        # Run world-frame circular Bayesian tracker across all live tracks (handles TrackId hops,
        # multi-source DUET masked spectra, wall occlusion, near-rear, and moving sources).
        bay_results: Dict[int, Dict[str, Any]] = {}
        if allowed and q_audio is not None:
            q_yaw_bay, q_ep_bay = q_audio
            bay_tracks = [per_track_direct[tid]["tr"] for tid in per_track_direct if not per_track_direct[tid]["conflicted"]]
            bay_results = self.circular.update(
                float(query_ts_ms),
                bay_tracks,
                q_yaw_bay,
                q_ep_bay,
                self.profile,
                anchors,
                player_speed_px_s=player_speed,
            )

        for tid, d in per_track_direct.items():
            tr = d["tr"]
            lbl = d["lbl"]
            conf = d["conf"]
            ks = d["ks"]
            alpha_rel = d["alpha_rel"]
            tr_pulse = d["pulse"]
            spread_deg = 7.0 if tr_pulse else (10.0 if lbl != "unknown" else 0.0)
            multi_safe = False

            bay = None if d["conflicted"] else bay_results.get(tid)
            if lbl == "unknown" and bay is not None:
                lbl = bay["fb_label"]
                conf = bay["confidence"]
                alpha_rel = bay["alpha_rel_deg"]
                spread_deg = bay["spread_deg"]
                ks = max(ks, 0.55 * conf)
                multi_safe = True
            elif lbl != "unknown" and bay is not None:
                # Direct anchor confirmed; use tighter uncertainty & mark multi-safe when consistent
                if bay["fb_label"] == lbl:
                    spread_deg = min(spread_deg, bay["spread_deg"])
                    multi_safe = True

            code = 1 if lbl == "front" else (2 if lbl == "back" else 0)
            out.append(
                {
                    "track_id": tid,
                    "fb_label": lbl,
                    "fb_code": code,
                    "confidence": float(conf),
                    "kin_score": float(ks),
                    "alpha_rel_deg": float(alpha_rel),
                    "audio_ms": int(query_ts_ms),
                    "pulse": tr_pulse and code != 0,
                    "multi_safe": multi_safe or (d["anchor_kind"] == "kinematics" and code != 0),
                    "spread_deg": float(spread_deg) if code != 0 else 0.0,
                    "strength": float(tr.get("strength", 0.0)),
                }
            )
        return out
