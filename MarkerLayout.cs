using System;

namespace FairyStereoWidget {
  internal static class MarkerLayout {
    // Stable left/right order depends only on the active IDs, never loudness.
    // Zero denotes an already resolved front/back track.
    internal static double Offset(int[] ids, int[] sides, int count, int index) {
      if (sides[index] == 0) return 0;
      int balance = 0;
      for (int i = 0; i < count; i++) {
        if (sides[i] == sides[index]) balance += ids[index].CompareTo(ids[i]);
      }
      return 9.0 * balance;
    }

    internal static bool ValidBearing(int code, double bearing) {
      double angle = Math.Abs(bearing);
      return code == 1 ? angle <= 90.0 : code == 2 && angle >= 90.0 && angle <= 180.0;
    }

    // Heading is clockwise from twelve. XAML uses the positive X axis.
    internal static double Angle(int code, double bearing, double lateral, double spread) {
      if (ValidBearing(code, bearing)) return bearing < -90.0 ? bearing + 270.0 : bearing - 90.0;
      return (lateral < 0.0 ? 180.0 : 0.0) + spread;
    }

    internal static bool Current(long soundMs, long resultMs, double lateral, int code, double bearing) {
      return resultMs > 0 && soundMs >= resultMs && soundMs - resultMs <= 100 &&
        ValidBearing(code, bearing) && lateral * bearing >= 0;
    }

    internal static double Follow(double previous, double target, int oldCode, int code, bool fresh) {
      // Acquire a newly resolved bearing on the very first frame. Only
      // smooth within a stable decision, never sweep across the wrong side.
      double delta = ((target - previous) % 360.0 + 540.0) % 360.0 - 180.0;
      if (fresh || oldCode != code || Math.Abs(delta) >= 60.0) return target;
      return ((previous + delta * 0.65) % 360.0 + 540.0) % 360.0 - 180.0;
    }

    // A side-only result describes a sector, never a precise 90-degree azimuth.
    internal static bool SideSector(bool enabled, int code) {
      return enabled && code == 0;
    }

    internal static string Direction(int code, double bearing, double lateral, bool enabled) {
      string side = lateral < 0 ? "左" : "右";
      if (!enabled) return side + "侧";
      if (!ValidBearing(code, bearing)) return "偏" + side + " · 前后待定";
      double a = Math.Abs(bearing);
      if (a <= 8) return "正前方";
      if (a >= 172) return "正后方";
      if (Math.Abs(a - 90) <= 5) return "正" + side;
      return side + (code == 1 ? "前方" : "后方");
    }

    // A small lateral peak on an otherwise centered mix can be a
    // reflection. Require a short run in the same direction, using audio
    // timestamps so repaints never count as additional evidence.
    internal sealed class WeakSide {
      int owner, sign;
      long first, last;

      internal void Clear() { owner = sign = 0; first = last = 0; }

      internal bool Pending(bool eligible, int id, long ms, double u,
                            double pan, double left, double right) {
        if (!eligible || id <= 0 || ms <= 0 || !(Math.Abs(u) < .58) ||
            !(Math.Abs(pan) <= .13) || !(left + right > 0) ||
            Math.Abs(right - left) > .10 * (left + right)) {
          Clear();
          return false;
        }
        int side = u < 0 ? -1 : 1;
        if (owner != id || side != sign || ms < last || ms - last > 55) {
          sign = side;
          owner = id;
          first = ms;
        }
        last = ms;
        return ms - first < 55;
      }
    }

    // Only the original audio packet may seed the short display bridge.
    // Repainting the same packet must not increase its lifetime.
    internal sealed class BearingBridge {
      long anchorMs, lastMs;
      int owner, held;
      double angle, anchorYaw, pan;

      internal void Clear() { owner = held = 0; anchorMs = lastMs = 0; }

      internal bool Update(int id, long soundMs, long resultMs, double u, double yaw,
                           ref int code, ref double bearing) {
        if (id <= 0 || soundMs < lastMs || resultMs <= 0 || resultMs > soundMs ||
            double.IsInfinity(yaw) || double.IsNaN(yaw) || !(Math.Abs(u) <= 1)) {
          Clear();
          return false;
        }
        lastMs = soundMs;
        if (code != 0) {
          if (!Current(soundMs, resultMs, u, code, bearing)) { Clear(); return false; }
          if (id != owner || resultMs > anchorMs) {
            owner = id; held = code; anchorMs = resultMs;
            angle = bearing; anchorYaw = yaw; pan = u;
          }
          return false;
        }
        double turn = yaw - anchorYaw;
        double predicted = angle - turn;
        if (id != owner || resultMs <= anchorMs || soundMs - anchorMs > 75 ||
            Math.Abs(turn) > 7 || Math.Abs(u - pan) > .16 || u * pan <= 0 ||
            u * predicted <= 0 || Math.Abs(Math.Abs(predicted) - 90) < 12 ||
            !ValidBearing(held, predicted)) {
          Clear();
          return false;
        }
        code = held;
        bearing = predicted;
        return true;
      }
    }

    internal static double SpanFromSpread(double spreadDeg, double strength, double uLat, bool multi) {
      double span;
      if (spreadDeg > 0.5) {
        span = Math.Max(9.0, Math.Min(28.0, spreadDeg * 0.72));
      } else {
        span = Math.Max(10.0, Math.Min(24.0, 10.0 + 12.0 * strength + 5.0 * Math.Abs(uLat)));
      }
      return multi ? Math.Min(span, 20.0) : span;
    }

    internal static double Afterglow(long elapsedMs, int cueKind = 0) {
      double life = cueKind == 0 ? 240.0 : (cueKind == 2 ? 220.0 : 150.0);
      double t = Math.Min(1.0, Math.Max(0.0, elapsedMs / life));
      return 1.0 - t * t * (3.0 - 2.0 * t);
    }
  }
}
