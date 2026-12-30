"""Direction for a repeating, fixed, amplitude-panned harmonic cue.

Only the stereo spectrum, its timestamp and the listener yaw are used. The
two inverse pan branches are indistinguishable without an actual turn.
"""
import math
from collections import deque
import numpy as np

if __package__:
    from .binaural import select_dominant_single, validate_bands
else:
    from binaural import select_dominant_single, validate_bands


def wrap(angle):
    return (angle + 180.0) % 360.0 - 180.0


def measure(bands, tail=False, rate=48000):
    """Return (harmonic attack, signed pan angle) or no usable observation."""
    b = validate_bands(bands)
    if b is None:
        return None
    power = b[:, 0] + b[:, 1]
    total = float(power.sum())
    if total <= 1e-9:
        return None
    # Fixed 375 Hz buckets. Require both the 4 kHz and 8 kHz components,
    # including leakage into the neighboring bucket, to reject isolated tones.
    lo, hi, rim = power[10], power[20], power[21]
    attack = (lo > .06 * total and hi > .08 * total and .20 * hi < rim < hi
              and .40 * hi < lo < 1.95 * hi and lo + hi + rim > .31 * total)
    # The 8 kHz line lies beside a band edge. For a 512-point Hann
    # window its expected upper/lower leakage ratio is ~0.13 at 44.1
    # and ~1.66 at 96 kHz, versus ~0.60 at 48 and ~0.83 at 88.2.
    shifted = rate in (44100, 96000)
    if shifted:
        lower, upper = (.03, .32) if rate == 44100 else (1.05, 2.45)
        attack = (lo > .06*total and hi > .08*total and lower*hi < rim < upper*hi
                  and .32*(hi+rim) < lo < 1.35*(hi+rim) and lo+hi+rim > .31*total
                  and power[19]+power[22] < .12*(hi+rim))
    if not attack and power[0] < (.37 if tail else .55) * total:
        return None
    def read(k):
        l, r, re, im = b[k]
        left, right = math.sqrt(l), math.sqrt(r)
        pan = (right - left) / max(1e-12, right + left)
        # Outside saturation the channels should be in phase. At the rail
        # the weak channel is mostly noise and cannot verify a new angle.
        # A strongly panned bass tail has a noise-dominated far ear.
        # This exception can only verify an existing, same-ID anchor.
        rail = .72 if tail and not attack and power[0] > .50 * total else .89
        if abs(pan) < rail and (re < .82 * left * right or abs(im) > .32 * left * right):
            return None
        return math.degrees(math.atan(pan))
    u = read(20 if attack else 0)
    if u is None:
        return None
    if attack:
        v = read(10)
        if v is None or abs(u - v) > 3.0:
            return None
        if shifted:
            edge = read(21)
            if edge is None or abs(edge-u) > 3.0:
                return None
            u = (hi*u+rim*edge)/(hi+rim)
        u = (u + v) * .5
    return attack, u


def supported_bass(bands, u):
    """Require a second, separately measured low band on a new track."""
    # measure() already validated the array and the dominant low band.
    b = np.asarray(bands, dtype=float)
    power = b[:, 0] + b[:, 1]
    total = power.sum()
    if power[:3].sum() < .935*total or power[1] < .025*total or power[2] < .003*total:
        return False
    l, r, real, imag = b[1]
    a, c = math.sqrt(l), math.sqrt(r)
    other = math.degrees(math.atan((c-a)/(c+a)))
    if other*u <= 0:
        return False
    if abs(u) >= 38 and abs(other) >= 26:
        return True
    return (abs(other-u) < 4.5 and real > .65*a*c and abs(imag) < .40*a*c)


def corroborated(track, u, attack):
    """Check two disjoint sets of analysis windows against the whole packet."""
    parts = track.get('split')
    if parts is None or np.shape(parts) != (2, 28, 4):
        return False
    a, b = (measure(part, True, track.get('analysis_rate', 48000)) for part in parts)
    if a is None or b is None or b[0] != attack:
        return False
    if a[0] and not attack:
        return False
    pans = [a[1], b[1], u]
    if any(value*u <= 0 for value in pans) or max(pans)-min(pans) > 3.:
        return False
    energy = np.sum(np.asarray(parts)[:,:,:2], axis=(1,2))
    return min(energy) >= .04*max(energy)


def low_cluster(track, u, from_center):
    """A stable dominant low band can be clearer than the next octave."""
    b = np.asarray(track['bands'])
    p = b[:,:2].sum(axis=1)
    if p[0] < .6*p.sum() or p[1] < .02*p.sum():
        return False
    left, right = np.sqrt(b[1,:2])
    neighbor = math.degrees(math.atan((right-left)/(right+left)))
    if neighbor*u <= 0:
        return False
    if from_center and abs(u) < 15 and abs(neighbor-u) < 4:
        return (p[:3].sum() > .83*p.sum() and b[1,2] > .60*left*right
                and b[0,2] > .94*math.sqrt(b[0,0]*b[0,1]))
    return (p[:3].sum() > .94*p.sum() and
            (abs(neighbor-u) < 8 or (abs(u) > 39 and abs(neighbor) >= 15)))


def fading_pan(track):
    """Confirm a recent owner's tail when other frequencies mask the bass."""
    b = validate_bands(track.get('bands'))
    if b is None:
        return None
    power = b[:,:2].sum(axis=1)
    total = power.sum()
    bands = [0,10,20,21]
    if (total <= 1.e-9 or power[0] < .06*total or power[bands].min() < .0005*total
            or power[bands[1:]].sum() < .008*total):
        return None
    left, right = np.sqrt(b[bands,:2]).T
    pan = np.degrees(np.arctan2(right-left,right+left))
    # Compare the decaying harmonics against the low-band side. The
    # weak ear is noise near a rail. Elsewhere require in-phase support.
    high = pan[1:]
    if np.any(pan*track['u_lat'] <= 0) or np.ptp(high) > 4.5:
        return None
    u = float(np.median(high))
    if abs(u) >= 39 and abs(track['u_lat']) >= .85 and abs(pan[0]) >= 30:
        return u
    cross = left[1:]*right[1:]
    if (abs(u-pan[0]) < 4 and (cross > 0).all() and
            np.all(b[bands[1:],2] > .70*cross) and
            np.all(abs(b[bands[1:],3]) < .25*cross)):
        return u
    return None


def occluded_bass_tail(track):
    """Confirm an already-locked owner's reverberant/occluded low-band tail."""
    b = validate_bands(track.get('bands'))
    if b is None:
        return None
    power = b[:, 0] + b[:, 1]
    total = float(power.sum())
    if total <= 1e-9:
        return None
    low_dom = power[0] >= .55 * total or (power[0] >= .45 * total and (power[0] + power[1]) >= .65 * total)
    if not low_dom:
        return None
    l, r, re, im = b[0]
    left, right = math.sqrt(l), math.sqrt(r)
    pan = (right - left) / max(1e-12, right + left)
    if pan * track['u_lat'] <= 0:
        return None
    # Under wall occlusion or room reverb, a saturated flank bass tail loses
    # far-ear coherence while broadband u_lat stays pinned on the same side.
    if abs(track['u_lat']) >= .85 and abs(pan) >= .52:
        return math.degrees(math.atan(pan))
    if abs(pan) >= .35 and re >= .50 * left * right and abs(im) <= .35 * left * right:
        return math.degrees(math.atan(pan))
    return None


def consistent_low_tail(track, expected):
    """Confirm an existing world bearing, never infer one from bass alone.

    Energy in a short decay may shift into the adjacent bass band. Require
    both disjoint windows, the same side, and agreement with the expected pan.
    """
    parts = track.get("split")
    if (parts is None or np.shape(parts) != (2, 28, 4)
            or abs(expected) < 12 or expected * track["u_lat"] <= 0):
        return False
    if abs(expected) >= 40 and abs(track["u_lat"]) < .90:
        return False
    b = np.asarray(parts, dtype=float)
    if not np.isfinite(b).all() or (b[:, :, :2] < 0).any():
        return False
    power = b[:, :, :2].sum(axis=2)
    total = power.sum(axis=1)
    if total.min() <= .05 * total.max():
        return False
    if ((power[:, :3].sum(axis=1) < .94 * total).any()
            or (power[:, :2].min(axis=1) < .045 * total).any()):
        return False
    l, r = np.sqrt(b[:, :2, :2]).transpose(2, 0, 1)
    pan = np.degrees(np.arctan2(r-l, r+l))
    if (pan * expected <= 0).any() or np.ptp(pan) > 6:
        return False
    if abs(expected) >= 40 and np.min(np.abs(pan)) >= 36:
        return True
    # With both ears audible, require real cross-energy in every half.
    return bool(np.max(np.abs(pan - expected)) < 5 and (b[:, :2, 2] > .68 * l * r).all())


class RepeatedPulse:
    """Only a corroborated harmonic attack can acquire or renew a bearing."""
    def __init__(self, min_turn):
        self.min_turn = max(8., min_turn)
        self.clear()

    def clear(self):
        self.epoch = None
        self.last_ts = self.attack_ms = self.anchor_ms = self.clip_ok_ms = -1e12
        self.clip_disp_px = 0.0
        self.owner = self.world = self.cached = self.pending = None
        self.history = deque(maxlen=12)
        self.paused = False
        self.last_yaw = None
        self.lock_ts = -1e12
        self.interruption = self.crossing = self.bass_pair = None
        self.last_linear = self.last_tid = None
        self.short_seed = self.short_fix = None
        self.first_split = False

    def pause(self, ts, contaminated):
        # Suspend rather than extrapolate through a short visual outage.
        # Require a fresh double attack in the same heading epoch to resume.
        if contaminated or self.world is None or not 0 <= ts - self.lock_ts <= 280:
            self.clear()
            return
        self.paused = True
        self.pending = self.cached = None
        self.bass_pair = None
        self.short_seed = self.short_fix = None
        self.first_split = False

    def _short_turn(self, ts, tid, yaw, u, verified):
        """Local direction only; never feeds the long-lived bearing."""
        previous = self.short_seed
        self.short_seed = self.short_fix = None
        if not verified or self.min_turn > 8 or self.world is not None or abs(u) >= 42:
            return
        self.short_seed = ts, yaw, u
        if previous is None:
            return
        t0, y0, u0 = previous
        dt, dy = ts-t0, wrap(yaw-y0)
        if (not 250 <= dt <= 1150 or not 5.5 <= abs(dy) < self.min_turn
                or abs(dy) > min(24.0, .048*dt) or u*u0 <= 0):
            return
        # Each burst has two packets plus intra-packet confirmation.
        # Only permit a short estimate if exactly one pan branch follows
        # the measured turn, with a tighter residual than a full lock.
        df, dr = dy + u-u0, dy - u+u0
        if min(abs(df), abs(dr)) > 1.6 or max(abs(df), abs(dr)) < 10.5:
            return
        world = wrap(yaw+u-.5*df if abs(df)<abs(dr) else yaw+180-u-.5*dr)
        self.short_fix = ts, tid, world

    def _local(self, track, ts, yaw, u):
        if not self.short_fix or self.paused:
            return None
        t0, owner, world = self.short_fix
        if (not 0 <= ts-t0 <= 500 or track['track_id'] != owner
                or self.owner != owner):
            self.short_fix = None
            return None
        angle = wrap(world-yaw)
        pan = math.copysign(min(45., abs(angle), 180-abs(angle)), angle)
        if angle*u <= 0 or abs(pan-u) > 3.5 or abs(abs(angle)-90) < 34:
            return None
        self.cached = (angle, .55)
        return self.cached

    def _clipped(self, ts, yaw, u):
        # After relock a pair of unsaturated pings may cover less than the
        # minimum turn. Use a third clipped ping only to reject the mirror.
        if self.world is not None or len(self.history) < 2:
            return
        t0, y0, f0, r0 = self.history[-2]
        t1, y1, f1, r1 = self.history[-1]
        span = abs(wrap(yaw - y0))
        if (not self.min_turn <= span <= min(62.0, .048 * (ts - t0))
                or not 150 <= t1 - t0 <= 1250 or not 150 <= ts - t1 <= 1250
                or abs(wrap(y1 - y0)) < 4):
            return
        candidates = []
        for a, b in ((f0, f1), (r0, r1)):
            if abs(wrap(b - a)) > 4:
                continue
            world = wrap(a + .5 * wrap(b - a))
            rel = wrap(world - yaw)
            if rel * u > 0 and 44 <= abs(rel) <= 136:
                candidates.append(world)
        if len(candidates) == 1:
            self.world, self.anchor_ms = candidates[0], t1
            self.clip_disp_px = 0.0
            self.history.clear()

    def _observe(self, ts, yaw, u):
        gap, crossing = self.interruption, self.crossing
        self.interruption = self.crossing = None
        # Equal-power pan is approximately tan(relative angle) near either
        # midline. In saturation both ears together give only a side.
        if abs(u) >= 43:
            if self.world is not None:
                rel = wrap(self.world - yaw)
                if rel * u > 0 and 40.0 <= abs(rel) <= 140.0:
                    self.clip_ok_ms = ts
                elif rel * u <= 0 or abs(rel) < 34.0 or abs(rel) > 146.0:
                    self.world = None
                    self.history.clear()
            self._clipped(ts, yaw, u)
            return
        front, rear = wrap(yaw + u), wrap(yaw + 180 - u)
        if gap is not None:
            # A single mixed block invalidated the active solution. Only
            # two fresh packets of an attack on the old ID may verify it.
            t, previous_id, previous_world, previous_yaw = gap
            if (0 < ts-t <= 260 and self.pending[1] == previous_id and
                    abs(wrap(yaw-previous_yaw)) <= 7 and abs(u) < 42):
                compatible = [v for v in (front,rear) if abs(wrap(v-previous_world)) <= 4.5]
                if len(compatible) == 1:
                    self.world, self.anchor_ms = compatible[0], ts
                    self.clip_disp_px = 0.0
        if crossing is not None:
            # Only a measurement survives the midline gap. Re-run the
            # two-branch turn check from scratch, never publish a hold.
            t0, y0, u0 = crossing
            if ts-t0 <= 2700 and u0*u < 0 and abs(u) <= 22:
                self.history.append((t0, y0, wrap(y0+u0), wrap(y0+180-u0)))
            elif ts-t0 <= 2700 and u0*u >= 0 and abs(u) <= 11 and self.pending[1] == 0:
                # A quiet center probe can still lie on the old side. Keep
                # the original sample until the actual zero crossing. No
                # renewal and no output, even for repeated center probes.
                self.crossing = crossing
        self.last_linear = ts, yaw, u
        if self.world is not None:
            err = min((wrap(front - self.world), wrap(rear - self.world)), key=abs)
            # After a long clipped interval, correct accumulated map drift
            # with the first paired, unsaturated measurement.
            returning = ts - self.anchor_ms > 3000
            if abs(err) <= (9.0 if returning else 6.0):
                self.world = wrap(self.world + (.9 if returning else .45) * err)
                self.anchor_ms = ts
                self.clip_disp_px = 0.0
                return
            self.world = None
            self.history.clear()
        for t0, y0, f0, r0 in reversed(self.history):
            if ts - t0 > 2800 or ts - t0 < 150:
                continue
            # Keep rapid camera flicks on the ordinary short-window solver, while permitting
            # normal 20..45 deg/s smooth 360 turns without exceeding a 62 deg branch span.
            if not self.min_turn <= abs(wrap(yaw - y0)) <= min(62.0, .048 * (ts - t0)):
                continue
            df, dr = wrap(front - f0), wrap(rear - r0)
            if min(abs(df), abs(dr)) > 4.5 or abs(abs(df) - abs(dr)) < 10:
                continue
            self.world = wrap(front - .5 * df if abs(df) < abs(dr) else rear - .5 * dr)
            self.anchor_ms = ts
            self.clip_disp_px = 0.0
            self.history.clear()
            return
        self.history.append((ts, yaw, front, rear))

    def refine(self, track, ts, angle):
        # The turn solver has already selected the hemisphere. On a
        # recognised, unclipped pulse the measured pan gives a better
        # within-hemisphere angle than the general-purpose peak tracker.
        if self.paused or ts != self.last_ts or track['track_id'] != self.last_tid:
            return None
        recent = 0 <= ts-self.attack_ms <= 1000
        current = recent and self.owner == track['track_id']
        obs = measure(track.get('bands'), rate=track.get('analysis_rate', 48000))
        if not obs:
            return None
        attack, u = obs
        if abs(u) > 39 or u*angle <= 0 or u*track['u_lat'] <= 0:
            return None
        direct = u if abs(angle) < 90 else wrap(180 - u)
        delta = wrap(direct-angle)
        if not current:
            # An isolated track may have a valid kinematic hemisphere,
            # but its clipped broadband peak can bias the angle. Use
            # only this track's present samples, never a previous owner's
            # world position. A bass tail also needs a recent pulse.
            if (not (attack or recent) or not 6 <= abs(u) <= 36 or
                    not 6 <= abs(delta) <= 25 or abs(abs(angle)-90) < 25):
                return None
            if not corroborated(track, u, attack):
                extra = fading_pan(track)
                if extra is None or abs(extra-u) > 3.:
                    return None
        elif abs(delta) > 22:
            return None
        return wrap(angle + (.92 if attack else .8)*delta)

    def _center(self, ts, yaw, bands):
        # ID zero represents no lateral track. The probe is input to the
        # turn test only. It cannot emit a marker, but when a verified world
        # bearing crosses 0/180 deg, a paired harmonic center probe matching
        # that world bearing re-anchors it across the midline seamlessly.
        self.cached = self.bass_pair = None
        if ts <= self.last_ts:
            return
        self.last_ts, self.last_tid = ts, 0
        self.short_fix = None
        prev, self.pending = self.pending, None
        crossing_owner = (
            self.world is not None
            and not self.paused
            and self.owner not in (None, 0)
            and min(abs(wrap(self.world - yaw)), abs(wrap(self.world - yaw - 180.0))) <= 14.0
        )
        acquiring_cross = (
            self.world is None
            and not self.paused
            and self.owner not in (None, 0)
            and len(self.history) > 0
            and ts - self.attack_ms <= 1300
        )
        if (self.paused or self.interruption or bands is None
                or (self.owner not in (None, 0) and not crossing_owner and not acquiring_cross)):
            return
        if isinstance(bands, dict):
            obs = measure(bands.get('bands'), rate=bands.get('analysis_rate', 48000))
        else:
            obs = measure(bands)
        if not obs or not obs[0] or abs(obs[1]) > 11:
            return
        u = obs[1]
        if crossing_owner:
            front, rear = wrap(yaw + u), wrap(yaw + 180.0 - u)
            if min(abs(wrap(front - self.world)), abs(wrap(rear - self.world))) > 7.0:
                return
        self.pending = ts, 0, u
        if not prev or prev[1] != 0 or ts-prev[0] > 100 or abs(prev[2]-u) > 3:
            return
        if ts-self.attack_ms > 145:
            self._observe(ts, yaw, u)
        self.attack_ms, self.owner = ts, 0

    def update(self, tracks, ts, yaw, epoch, allowed, center_probe=None, player_speed_px_s=0.0):
        raw_live = [t for t in tracks if t['track_id'] > 0 and t.get('rms', 0.) > 0.]
        live = select_dominant_single(raw_live, min_rms=0.0001, dom_ratio=1.40) if len(raw_live) == 2 else raw_live
        if len(raw_live) == 2 and not live:
            live = raw_live  # fall through to multi-track handler
        if not allowed:
            self.clear()
            return None
        if ts < self.last_ts:
            return None
        if self.world is not None and self.lock_ts > 0 and ts > self.lock_ts:
            dt_s = min(0.25, max(0.0, (ts - self.lock_ts) / 1000.0))
            self.clip_disp_px += max(0.0, float(player_speed_px_s)) * dt_s
        # Extended clipped-flank hold (>8.2s) is only valid while the listener remains nearly
        # stationary; player translation changes true bearing relative to a fixed Spike.
        clipped_stationary = (
            ts - self.clip_ok_ms <= 2600
            and ts - self.anchor_ms <= 22000
            and self.clip_disp_px <= 22.0
        )
        moved_too_far = self.world is not None and ts - self.anchor_ms > 1200 and self.clip_disp_px > 45.0
        world_expired = (
            self.world is not None
            and (moved_too_far or (ts - self.anchor_ms > 8200 and not clipped_stationary))
        )
        if len(live) > 1:
            # If we already hold a verified stationary world bearing in the same epoch, suspend output
            # during transient multi-source background frames without wiping the stationary world lock.
            if self.epoch == epoch and self.world is not None and not self.paused and not world_expired:
                self.pending = self.cached = self.bass_pair = None
                self.short_seed = self.short_fix = None
                if not self.paused and ts > self.lock_ts:
                    self.last_yaw, self.lock_ts = yaw, ts
                return None
            self.clear()
            self.epoch = epoch
            return None
        if self.epoch != epoch or (self.owner is not None and ts - self.attack_ms > 1300) or world_expired:
            crossing = None
            if (epoch == self.epoch and not self.paused and self.world is not None and
                    self.last_linear and 0 < ts-self.last_linear[0] <= 2700 and
                    abs(self.last_linear[2]) <= 22 and
                    min(abs(wrap(yaw-self.world)), abs(wrap(yaw-self.world-180))) < 13):
                crossing = self.last_linear
            self.clear()
            self.epoch, self.crossing = epoch, crossing
        if self.paused and (ts - self.lock_ts > 380 or self.last_yaw is None
                            or abs(wrap(yaw - self.last_yaw)) > 7):
            self.clear()
            self.epoch = epoch
        if not self.paused and ts > self.lock_ts:
            self.last_yaw, self.lock_ts = yaw, ts
        if not live:
            self._center(ts, yaw, center_probe)
            return None
        if live[0]['rms'] < .0026:
            self.pending = self.cached = self.bass_pair = None
            return None
        track = live[0]
        tid = track['track_id']
        if ts <= self.last_ts:
            return self.cached if ts == self.last_ts and tid == self.last_tid else None
        self.last_ts, self.last_tid, self.cached = ts, tid, None
        tail = (not self.paused and self.world is not None
                and ts - self.attack_ms <= 1000)
        previous_bass, self.bass_pair = self.bass_pair, None
        local = (self.short_fix is not None and not self.paused and
                 self.owner == tid and ts-self.short_fix[0] <= 500)
        observation = measure(track.get('bands'), tail or local, track.get('analysis_rate', 48000))
        if (observation is None and (tail or local) and self.owner == tid
                and ts-self.attack_ms <= 400):
            fading = fading_pan(track)
            if fading is not None:
                observation = False, fading
        if (observation is None and tail and self.owner == tid
                and ts-self.attack_ms <= 650):
            occluded = occluded_bass_tail(track)
            if occluded is not None:
                observation = False, occluded
        if (tail and self.owner not in (None, 0) and tid != self.owner
                and (observation is None or not observation[0]) and ts-self.attack_ms <= 850):
            angle = wrap(self.world - yaw)
            expected = math.copysign(min(45., abs(angle), 180 - abs(angle)), angle)
            if abs(abs(angle) - 90) >= 2.0 and consistent_low_tail(track, expected):
                self.pending = None
                self.cached = (angle, .50)
                return self.cached
        if observation is None:
            self.pending = None
            return None
        attack, u = observation
        if u * track['u_lat'] <= 0:
            self.pending = None
            return None
        if attack:
            prev = self.pending
            self.pending = (ts, tid, u)
            paired = (prev and prev[1] == tid and ts - prev[0] <= 100 and abs(u-prev[2]) <= 4)
            if not paired:
                self.first_split = corroborated(track, u, True)
                if self.world is None and self.first_split:
                    return self._local(track, ts, yaw, u)
                if not tail:
                    return None
                if tid != self.owner and not self.first_split:
                    # Allow first attack onset packet on a fresh track ID to provisionally project
                    # ONLY when the harmonic attack matches the existing world lock tightly (<=3 deg).
                    angle_p = wrap(self.world - yaw)
                    pred_p = math.copysign(min(45., abs(angle_p), 180 - abs(angle_p)), angle_p)
                    if not (track['rms'] >= 0.006 and angle_p * u > 0 and abs(pred_p - u) <= 3.0):
                        return None
                # A first packet may verify the current solution only.
                # Do not extend its lifetime or seed a new angle.
                return self._project(track, yaw, u, True, provisional=True)
            # One vote per burst. Multiple packets of the same beep must
            # never stand in for separate pings on different headings.
            if ts - self.attack_ms > 145:
                self._observe(ts, yaw, u)
                self._short_turn(ts, tid, yaw, u, self.first_split and abs(u-prev[2]) <= 1.5)
            self.attack_ms, self.owner = ts, tid
            self.paused = False
            self.last_yaw, self.lock_ts = yaw, ts
        else:
            self.pending = None
            if not tail:
                if self.world is None:
                    return self._local(track, ts, yaw, u)
                return None
            if tid != self.owner:
                # Two consistent observations across multiple low bands can
                # verify a recent angle but cannot acquire it, transfer the
                # track ID, update the world estimate, or reset either clock.
                strong = supported_bass(track['bands'], u)
                if strong:
                    self.bass_pair = ts, tid, u
                paired = (strong and previous_bass and previous_bass[1] == tid and
                          ts-previous_bass[0] <= 85 and abs(u-previous_bass[2]) <= 4)
                if not paired and not ((strong or low_cluster(track, u, self.owner == 0)) and
                                       corroborated(track, u, False)):
                    return None
        if self.world is None:
            return self._local(track, ts, yaw, u)
        return self._project(track, yaw, u, attack)

    def _project(self, track, yaw, u, attack, provisional=False):
        if self.world is None:
            return None
        angle = wrap(self.world - yaw)
        if angle * u <= 0 or abs(abs(angle) - 90) < 2.0:
            return None
        predicted = math.copysign(min(45., abs(angle), 180 - abs(angle)), angle)
        tolerance = 7.5 if not attack and abs(predicted) >= 42 and abs(track['u_lat']) >= .85 else 5.
        if (not attack and self.owner == track['track_id']
                and abs(predicted) >= 43 and abs(track['u_lat']) >= .92):
            tolerance = 14.0
        if abs(predicted - u) > (4.0 if provisional else 6.0 if attack else tolerance):
            if attack and not provisional:
                self.world = None
                self.history.clear()
            return None
        if abs(u) < 42 and (attack or abs(u) < 35) and (abs(angle) < 45 or abs(angle) > 135):
            direct = u if abs(angle) < 90 else wrap(180 - u)
            angle = wrap(angle + .65 * wrap(direct - angle))
        self.cached = (angle, .64 if provisional else .78 if attack else .61)
        return self.cached
