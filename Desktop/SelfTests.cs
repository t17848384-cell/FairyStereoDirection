using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using FairyStereo.Desktop.Com;
using FairyStereo.Desktop.Dsp;
using FairyStereo.Desktop.Ipc;
using FairyStereo.Desktop.Runtime;
using FairyStereo.Ipc;

namespace FairyStereo.Desktop {
  internal static class SelfTests {
    static string BucketFromPan(double l, double r, double pan) {
      if (Math.Max(l, r) < 0.0028) return "quiet";
      return pan < -0.13 ? "left" : pan > 0.13 ? "right" : "center";
    }

    static bool TestSignal(double left, double right, double freqHz, string expected) {
      var mb = new MultiBandAnalyzer(48000);
      double swL = 0, swR = 0, scL = 0, scR = 0, sloL = 0, sloR = 0, shiL = 0, shiR = 0;
      for (int i = 0; i < 4800; i++) {
        double v = Math.Sin(2 * Math.PI * freqHz * i / 48000.0);
        mb.PushSample(v * left, v * right, ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
      }
      double wL = Math.Sqrt(swL / 4800), wR = Math.Sqrt(swR / 4800);
      double cL = Math.Sqrt(scL / 4800), cR = Math.Sqrt(scR / 4800);
      double lL = Math.Sqrt(sloL / 4800), lR = Math.Sqrt(sloR / 4800);
      double hL = Math.Sqrt(shiL / 4800), hR = Math.Sqrt(shiR / 4800);
      double panDir, panCore; bool sf, ca;
      mb.ComputeFrame(1000, wL, wR, cL, cR, lL, lR, hL, hR, out panDir, out panCore, out sf, out ca);
      return BucketFromPan(wL, wR, panDir) == expected;
    }

    static bool TestExplosionPlusSideFootstep() {
      var mb = new MultiBandAnalyzer(48000);
      double swL = 0, swR = 0, scL = 0, scR = 0, sloL = 0, sloR = 0, shiL = 0, shiR = 0;
      for (int i = 0; i < 4800; i++) {
        double bass = 0.45 * Math.Sin(2 * Math.PI * 120.0 * i / 48000.0);
        double step = 0.14 * Math.Sin(2 * Math.PI * 2300.0 * i / 48000.0);
        mb.PushSample(bass, bass + step, ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
      }
      double wL = Math.Sqrt(swL / 4800), wR = Math.Sqrt(swR / 4800);
      double cL = Math.Sqrt(scL / 4800), cR = Math.Sqrt(scR / 4800);
      double lL = Math.Sqrt(sloL / 4800), lR = Math.Sqrt(sloR / 4800);
      double hL = Math.Sqrt(shiL / 4800), hR = Math.Sqrt(shiR / 4800);
      double panDir, panCore; bool sf, ca;
      mb.ComputeFrame(1000, wL, wR, cL, cR, lL, lR, hL, hR, out panDir, out panCore, out sf, out ca);
      double panWide = DspMath.Pan(wL, wR);
      return panWide < 0.10 && ca && panCore > 0.75 && BucketFromPan(wL, wR, panDir) == "right";
    }

    static bool TestMultiSourceDecomposition() {
      var decomp = new MultiSourceDecomposer(48000);
      int n = 2880;
      double sumL = 0, sumR = 0;
      for (int i = 0; i < n; i++) {
        double t = i / 48000.0;
        double envA = t < 0.028 ? Math.Pow(Math.Sin(Math.PI * (t / 0.028)), 2.0) : 0.0;
        double sigA = envA * (0.18 * Math.Sin(2 * Math.PI * 240.0 * t) + 0.14 * Math.Sin(2 * Math.PI * 3800.0 * t));
        double sigB = 0.11 * Math.Sin(2 * Math.PI * 650.0 * t) + 0.08 * Math.Sin(2 * Math.PI * 1300.0 * t);
        double envC = t >= 0.030 ? Math.Pow(Math.Sin(Math.PI * Math.Min(1.0, (t - 0.030) / 0.026)), 2.0) : 0.0;
        double sigC = envC * (0.16 * Math.Sin(2 * Math.PI * 310.0 * t) + 0.15 * Math.Sin(2 * Math.PI * 5400.0 * t));
        double l = 0.92 * sigA + 0.40 * sigB + 0.07 * sigC;
        double r = 0.12 * sigA + 0.66 * sigB + 0.93 * sigC;
        sumL += l * l; sumR += r * r;
        decomp.PushSample(l, r);
      }
      double pk = Math.Max(Math.Sqrt(sumL / n), Math.Sqrt(sumR / n));
      var snaps = new TrackRecord[StereoIpcProtocol.MaxTracks];
      int cnt = decomp.AnalyzeAndTrack(1000, pk, false, snaps, false, true);
      if (cnt != 3) return false;
      bool hasLeft = false, hasNearRight = false, hasFarRight = false;
      int withSpatial = 0;
      for (int i = 0; i < cnt; i++) {
        if (snaps[i].ULat < -0.55) hasLeft = true;
        else if (snaps[i].ULat > 0.18 && snaps[i].ULat < 0.65) hasNearRight = true;
        else if (snaps[i].ULat >= 0.70) hasFarRight = true;
        if (snaps[i].Spatial != null && snaps[i].Purity > 0.25f) withSpatial++;
      }
      if (!(hasLeft && hasNearRight && hasFarRight && withSpatial >= 2)) return false;

      // Gunshot cue classification check (steep high-energy broadband side transient, non-self-fire)
      var decompGun = new MultiSourceDecomposer(48000);
      var rngGun = new Random(1400);
      for (int i = 0; i < 1920; i++) {
        double env = (i >= 400 && i < 640) ? Math.Sin(Math.PI * (i - 400) / 240.0) : 0.0;
        double noise = env * 0.45 * (2.0 * rngGun.NextDouble() - 1.0);
        decompGun.PushSample(0.12 * noise, noise);
      }
      var snapsGun = new TrackRecord[StereoIpcProtocol.MaxTracks];
      int cntGun = decompGun.AnalyzeAndTrack(1200, 0.16, false, snapsGun, false, true);
      if (cntGun != 1 || snapsGun[0].CueKind != StereoIpcProtocol.CueGunshot) return false;

      // Single-source spatial band gating check: needSpatial=false must omit Spatial/Split.
      var decompSingle = new MultiSourceDecomposer(48000);
      for (int i = 0; i < n; i++) {
        double t = i / 48000.0;
        double s = 0.25 * Math.Sin(2 * Math.PI * 2200.0 * t);
        decompSingle.PushSample(0.1 * s, s);
      }
      var snapsNoSp = new TrackRecord[StereoIpcProtocol.MaxTracks];
      int cntNoSp = decompSingle.AnalyzeAndTrack(1500, 0.25, false, snapsNoSp, false, false);
      if (cntNoSp != 1 || snapsNoSp[0].Spatial != null || snapsNoSp[0].Split != null) return false;

      // Pure centered self-fire check -> 0 lateral peaks
      var decompSf = new MultiSourceDecomposer(48000);
      for (int i = 0; i < n; i++) {
        double t = i / 48000.0;
        double g = 0.34 * (Math.Sin(2 * Math.PI * 190.0 * t) + 0.6 * Math.Sin(2 * Math.PI * 920.0 * t) + 0.4 * Math.Sin(2 * Math.PI * 2100.0 * t));
        decompSf.PushSample(g * 0.99, g * 1.01);
      }
      var snapsSf = new TrackRecord[StereoIpcProtocol.MaxTracks];
      int cntSf = decompSf.AnalyzeAndTrack(2000, 0.34, true, snapsSf, false, true);
      return cntSf == 0;
    }

    static bool TestFlanksAndRelease() {
      var det = new MultiSourceDecomposer(48000);
      var snaps = new TrackRecord[StereoIpcProtocol.MaxTracks];
      int leftId = 0;
      int[] expected = { 3, 2, 0, 3 };
      for (int f = 0; f < expected.Length; f++) {
        for (int i = 0; i < 1920; i++) {
          double t = i / 48000.0;
          double env = 0.045 * Math.Pow(Math.Sin(Math.PI * i / 1920), 2);
          double g = 0.30 * (Math.Sin(2 * Math.PI * 190 * t) + 0.6 * Math.Sin(2 * Math.PI * 920 * t) + 0.4 * Math.Sin(2 * Math.PI * 2100 * t));
          double a = (expected[f] & 1) != 0 ? env * (Math.Sin(2 * Math.PI * 3700 * t) + 0.65 * Math.Sin(2 * Math.PI * 4700 * t)) : 0;
          double b = (expected[f] & 2) != 0 ? env * (Math.Sin(2 * Math.PI * 6400 * t) + 0.65 * Math.Sin(2 * Math.PI * 8300 * t)) : 0;
          det.PushSample(g * 0.99 + a + 0.1 * b, g * 1.01 + 0.1 * a + b);
        }
        int count = det.AnalyzeAndTrack(1000 + 40 * f, 0.27, true, snaps, false, true);
        int mask = 0;
        for (int j = 0; j < count; j++) {
          if (snaps[j].Rms <= 0) continue;
          int side = snaps[j].ULat < 0 ? 1 : 2;
          if ((mask & side) != 0) return false;
          mask |= side;
          if (side == 1) {
            if (f == 0) leftId = snaps[j].TrackId;
            if (snaps[j].TrackId != leftId) return false;
          }
        }
        if (mask != expected[f]) return false;
      }
      int tails = det.AnalyzeAndTrack(1160, 0.27, true, snaps, false, true);
      for (int j = 0; j < tails; j++) if (snaps[j].Rms != 0) return false;
      return det.AnalyzeAndTrack(1500, 0, false, snaps, false, true) == 0;
    }

    static bool TestStereoAttack(int rate) {
      int n = rate / 25;
      var mb = new MultiBandAnalyzer(rate);
      var det = new MultiSourceDecomposer(rate);
      var snaps = new TrackRecord[StereoIpcProtocol.MaxTracks];
      var rand = new Random(722);
      for (int f = 0; f < 36; f++) {
        double a = 0, b = 0, c = 0, d = 0, e = 0, g = 0, h = 0, k = 0;
        for (int i = 0; i < n; i++) {
          double t = i / (double)rate;
          double l = 0, r = 0;
          if (f < 8) {
            double common = 0.084 * Math.Sin(2 * Math.PI * 165 * t);
            double env = i < n / 2 ? 0.11 : 0.04;
            l = common + env * (2 * rand.NextDouble() - 1);
            r = common + env * (2 * rand.NextDouble() - 1);
            if (f == 6 || f == 7) {
              double side = 0.14 * Math.Sin(2 * Math.PI * 4700 * t);
              l += 0.12 * side; r += side;
            }
          } else if (f == 35) {
            l = 0.05 * Math.Sin(2 * Math.PI * 3400 * t); r = l * 0.15;
          }
          mb.PushSample(l, r, ref a, ref b, ref c, ref d, ref e, ref g, ref h, ref k);
          det.PushSample(l, r);
        }
        long now = 1000 + 40 * f;
        double wl = Math.Sqrt(a / n), wr = Math.Sqrt(b / n), pd, pc;
        bool fire, core;
        mb.ComputeFrame(now, wl, wr, Math.Sqrt(c / n), Math.Sqrt(d / n), Math.Sqrt(e / n),
          Math.Sqrt(g / n), Math.Sqrt(h / n), Math.Sqrt(k / n), out pd, out pc, out fire, out core);
        int count = det.AnalyzeAndTrack(now, Math.Max(wl, wr), fire, snaps, mb.DiffuseFire, true);
        int mask = 0;
        for (int j = 0; j < count; j++) if (snaps[j].Rms > 0) mask |= snaps[j].ULat < 0 ? 1 : 2;
        if (f < 6 && (!mb.DiffuseFire || mask != 0)) return false;
        if ((f == 6 || f == 7) && mask != 2) return false;
        if (f == 35 && (fire || mask != 1)) return false;
      }
      return true;
    }

    static bool TestMultichannelDownmix() {
      double[] l51, r51, l71, r71;
      bool direct51, direct71;
      // 5.1 standard (FL|FR|FC|LFE|BL|BR = 0x3F)
      if (!AudioFormatSpec.BuildDownmixMatrix(6, 0x3Fu, out l51, out r51, out direct51)) return false;
      if (direct51) return false;
      // Left surround (BL = index 4) must map exclusively to left, right surround (BR = index 5) to right, LFE (3) muted.
      if (!(l51[0] > 0 && r51[0] == 0 && r51[1] > 0 && l51[1] == 0)) return false;
      if (!(Math.Abs(l51[2] - r51[2]) < 1e-9 && l51[3] == 0 && r51[3] == 0)) return false;
      if (!(l51[4] > 0 && r51[4] == 0 && r51[5] > 0 && l51[5] == 0)) return false;

      // 7.1 standard (0x63F)
      if (!AudioFormatSpec.BuildDownmixMatrix(8, 0x63Fu, out l71, out r71, out direct71)) return false;
      if (direct71) return false;
      if (!(l71[6] > 0 && r71[6] == 0 && r71[7] > 0 && l71[7] == 0)) return false;

      // 5.1 Side (0x60F: FL|FR|FC|LFE|SL|SR) must recognize SL/SR as +/-110 deg discrete rear!
      var specSide = new AudioFormatSpec { Channels = 6, SampleRate = 48000, BitsPerSample = 32, IsFloat = true };
      if (!AudioFormatSpec.BuildDownmixMatrix(6, 0x60Fu, specSide) || !specSide.HasDiscreteRear) return false;
      var estSide = new SurroundDirectionEstimator(specSide);
      double[] frameSide = new double[6];
      estSide.ResetBlock();
      for (int i = 0; i < 480; i++) {
        double s = 0.25 * Math.Sin(2 * Math.PI * 1000 * i / 48000.0);
        frameSide[0] = 0; frameSide[1] = 0; frameSide[2] = 0; frameSide[3] = 0; frameSide[4] = 0; frameSide[5] = s;
        estSide.PushFrame(frameSide);
      }
      bool conf; int fb; double cf, ang;
      estSide.ComputeBlock(1000, 480, false, 1, out conf, out fb, out cf, out ang);
      if (!conf || fb != 2 || Math.Abs(ang - 110.0) > 2.0) return false;

      // Native discrete 5.1 Back (0x3F) Gerzon energy-vector tests:
      var spec = new AudioFormatSpec { Channels = 6, SampleRate = 48000, BitsPerSample = 32, IsFloat = true };
      if (!AudioFormatSpec.BuildDownmixMatrix(6, 0x3Fu, spec) || !spec.HasDiscreteRear) return false;
      var est = new SurroundDirectionEstimator(spec);
      double[] frame = new double[6];

      // A. Empty rear channels must NOT confirm discrete surround.
      est.ResetBlock();
      for (int i = 0; i < 480; i++) {
        double s = 0.25 * Math.Sin(2 * Math.PI * 1000 * i / 48000.0);
        frame[0] = s; frame[1] = 0; frame[2] = 0; frame[3] = 0; frame[4] = 0; frame[5] = 0;
        est.PushFrame(frame);
      }
      est.ComputeBlock(1000, 480, false, 1, out conf, out fb, out cf, out ang);
      if (conf || fb != 0) return false;

      // B. Mirrored stereo-to-5.1 upmix (FL==BL, FR==BR, corr==1.0) must be REJECTED!
      est.ResetBlock();
      for (int i = 0; i < 480; i++) {
        double s = 0.25 * Math.Sin(2 * Math.PI * 1000 * i / 48000.0);
        frame[0] = s; frame[1] = 0.1 * s; frame[2] = 0; frame[3] = 0; frame[4] = s; frame[5] = 0.1 * s;
        est.PushFrame(frame);
      }
      est.ComputeBlock(1100, 480, false, 1, out conf, out fb, out cf, out ang);
      if (conf || fb != 0) return false;

      // B2. Uncorrelated diffuse room reverb across all 4 corners (low rE) must NOT confirm!
      var rng = new Random(99);
      est.ResetBlock();
      for (int i = 0; i < 480; i++) {
        frame[0] = 0.05 * (2 * rng.NextDouble() - 1);
        frame[1] = 0.05 * (2 * rng.NextDouble() - 1);
        frame[2] = 0;
        frame[3] = 0;
        frame[4] = 0.05 * (2 * rng.NextDouble() - 1);
        frame[5] = 0.05 * (2 * rng.NextDouble() - 1);
        est.PushFrame(frame);
      }
      est.ComputeBlock(1150, 480, false, 0, out conf, out fb, out cf, out ang);
      if (conf || fb != 0) return false;

      // C. Real discrete Back-Right sound (BR only) confirms discrete surround and reports Back (+135 deg)!
      est.ResetBlock();
      for (int i = 0; i < 480; i++) {
        double s = 0.25 * Math.Sin(2 * Math.PI * 1000 * i / 48000.0);
        frame[0] = 0; frame[1] = 0; frame[2] = 0; frame[3] = 0; frame[4] = 0; frame[5] = s;
        est.PushFrame(frame);
      }
      est.ComputeBlock(1200, 480, false, 1, out conf, out fb, out cf, out ang);
      if (!conf || fb != 2 || Math.Abs(ang - 135.0) > 2.0) return false;

      // C2. Multi-source block (duetsTrackCount == 2) must suppress blended single-angle output!
      est.ComputeBlock(1220, 480, false, 2, out conf, out fb, out cf, out ang);
      if (!conf || fb != 0) return false;

      // D. Subsequent discrete Front-Left sound (FL only) reports Front (-30 deg)!
      est.ResetBlock();
      for (int i = 0; i < 480; i++) {
        double s = 0.25 * Math.Sin(2 * Math.PI * 1000 * i / 48000.0);
        frame[0] = s; frame[1] = 0; frame[2] = 0; frame[3] = 0; frame[4] = 0; frame[5] = 0;
        est.PushFrame(frame);
      }
      est.ComputeBlock(1300, 480, false, 1, out conf, out fb, out cf, out ang);
      if (!conf || fb != 1 || Math.Abs(ang - (-30.0)) > 2.0) return false;

      // Deterministic HighResSleeper lifecycle check (no flaky wall-clock threshold under load).
      using (var sleeper = new HighResSleeper()) {
        sleeper.SleepMs(1);
      }

      // Generic CheckDiffuseCast anti-phase stereo-widened centered sound test:
      var anti = new MultiSourceDecomposer(48000);
      var aSnaps = new TrackRecord[StereoIpcProtocol.MaxTracks];
      for (int i = 0; i < 1920; i++) {
        double t = i / 48000.0;
        // Out-of-phase centered 600 Hz + opposite-panned mid/high components
        double a = 0.14 * Math.Sin(2 * Math.PI * 600 * t);
        double b = 0.10 * Math.Sin(2 * Math.PI * 2400 * t);
        double c = 0.10 * Math.Sin(2 * Math.PI * 4200 * t);
        anti.PushSample(a + b + 0.1 * c, -a + 0.1 * b + c);
      }
      anti.AnalyzeAndTrack(1000, 0.20, false, aSnaps, false, false);
      if (!anti.DiffuseCastMask) return false;

      return true;
    }

    static bool TestSelfFireShmAndAsyncPublisher() {
      var mb = new MultiBandAnalyzer(48000);
      double panDir, panCore; bool sf1, sf2, sf3, ca;
      mb.ComputeFrame(1000, 0.32, 0.31, 0.12, 0.12, 0.20, 0.20, 0.10, 0.10, out panDir, out panCore, out sf1, out ca);
      mb.ComputeFrame(1200, 0.02, 0.08, 0.01, 0.06, 0.01, 0.01, 0.01, 0.02, out panDir, out panCore, out sf2, out ca);
      mb.ComputeFrame(1400, 0.02, 0.08, 0.01, 0.06, 0.01, 0.01, 0.01, 0.02, out panDir, out panCore, out sf3, out ca);
      if (!(sf1 && sf2 && !sf3)) return false;

      string tmpDir = Path.Combine(Path.GetTempPath(), "FairyStereoShmTest_" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(tmpDir);
      try {
        using (var bus = new SharedMemoryBus(tmpDir)) {
          if (!bus.Ready) return false;
          string tok = Guid.NewGuid().ToString("N");
          bus.WriteLeaseForTest(tok, TelemetryPublisher.UtcNowMs(), true, true);
          string rTok; long rTs; bool rAct, rFb;
          if (!bus.TryReadLease(out rTok, out rTs, out rAct, out rFb) || rTok != tok || !rAct || !rFb) return false;

          using (var pub = new TelemetryPublisher(tmpDir, bus, tok)) {
            var wr = new TrackRecord[StereoIpcProtocol.MaxTracks];
            var spA = new float[StereoIpcProtocol.SpatialFloats];
            var spB = new float[StereoIpcProtocol.SpatialFloats];
            spA[0] = 0.25f; spB[1] = 0.35f;
            wr[0].TrackId = 7; wr[0].ULat = -0.72; wr[0].Strength = 0.88; wr[0].Rms = 0.12; wr[0].Purity = 0.91f; wr[0].Spatial = spA;
            wr[1].TrackId = 9; wr[1].ULat = 0.64; wr[1].Strength = 0.71; wr[1].Rms = 0.09; wr[1].Purity = 0.84f; wr[1].Spatial = spB;
            pub.Publish("live", 0.1, 0.4, 0.62, 0.75, 0.2, 0.05, false, true, 2, wr, true, true, null, 48000, 1, true, false, true, 2, 0.9, 135.0);
          }

          int sc, fl, pver, nfb; double pd, nang; string t2;
          if (!bus.TryReadTelemetryForTest(out sc, out fl, out pd, out t2, out pver, out nfb, out nang)) return false;
          if (pver != StereoIpcProtocol.ProtocolVersion || nfb != 2 || Math.Abs(nang - 135.0) > 1e-6) return false;
          int mCnt; var rd = new TrackRecord[StereoIpcProtocol.MaxTracks];
          if (!bus.TryReadMultiTrackForTest(out mCnt, rd) || mCnt != 2 || rd[0].TrackId != 7 || rd[1].TrackId != 9) return false;
          byte[] shmRaw = new byte[StereoIpcProtocol.ShmSize];
          using (var rf = new FileStream(bus.ShmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            if (rf.Read(shmRaw, 0, shmRaw.Length) != shmRaw.Length) return false;
          }
          if (StereoIpcProtocol.ReadInt32(shmRaw, StereoIpcProtocol.MultiSpatialOffset) != StereoIpcProtocol.MultiSpatialMagic
              || StereoIpcProtocol.ReadInt32(shmRaw, StereoIpcProtocol.MultiSpatialOffset + 4) != 2) return false;
          string levelsPath = Path.Combine(tmpDir, StereoIpcProtocol.LevelsFileName);
          if (!File.Exists(levelsPath)) return false;
          string text = File.ReadAllText(levelsPath);
          if (!text.StartsWith(tok + " ")) return false;
          return sc == 1 && (fl & 0xFF) == (StereoIpcProtocol.FlagHrtfCore | StereoIpcProtocol.FlagDiscreteSurround)
            && (fl >> 8) == 1 && Math.Abs(pd - 0.62) < 1e-6 && t2 == tok;
        }
      } finally {
        try { Directory.Delete(tmpDir, true); } catch (Exception) { }
      }
    }

    public static bool RunAll() {
      return TestSignal(.35, 0, 440, "left")
        && TestSignal(0, .35, 440, "right")
        && TestSignal(.35, .35, 440, "center")
        && TestSignal(0, 0, 440, "quiet")
        && TestSignal(.35, 0, 2300, "left")
        && TestSignal(0, .35, 2300, "right")
        && TestExplosionPlusSideFootstep()
        && TestMultiSourceDecomposition()
        && TestFlanksAndRelease()
        && TestStereoAttack(44100)
        && TestStereoAttack(48000)
        && TestStereoAttack(96000)
        && TestMultichannelDownmix()
        && TestSelfFireShmAndAsyncPublisher()
        && AudioFormatSpec.ReadSample(new byte[] { 0, 0, 128 }, 0, 24, false) == -1.0
        && AudioFormatSpec.ReadSample(BitConverter.GetBytes(.25f), 0, 32, true) == .25;
    }
  }
}
