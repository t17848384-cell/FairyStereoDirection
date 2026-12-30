using System;

namespace FairyStereo.Desktop.Dsp {
  internal sealed class MultiBandAnalyzer {
    readonly Biquad loL, loR, coreL, coreR, hiL, hiR;
    long selfFireUntilMs = -1;
    double cross, energyL, energyR, burstPeak, prevCore, prevHigh;
    int burstFrames;
    // Keep the attack clock independent of irregular WASAPI publish intervals.
    readonly int hopSamples;
    int hopCount;
    double hopPower, priorPower, hopBass, priorBass;
    double bassDifference, prevDifference;
    int bassSamples, maskedBlocks;
    long maskedUntil = -1, lastMask = -10000, lastFrame = -10000;
    bool accent, bassAccent;
    long diffuseUntil = -1, lastBurst = -10000, lastAccent = -10000, lastRise = -10000;

    public bool DiffuseFire { get; private set; }

    public MultiBandAnalyzer(int sampleRate) {
      hopSamples = Math.Max(1, sampleRate / 160);
      loL = new Biquad(sampleRate, 160.0, 0.8);
      loR = new Biquad(sampleRate, 160.0, 0.8);
      coreL = new Biquad(sampleRate, 2300.0, 1.4);
      coreR = new Biquad(sampleRate, 2300.0, 1.4);
      hiL = new Biquad(sampleRate, 5200.0, 1.1);
      hiR = new Biquad(sampleRate, 5200.0, 1.1);
    }

    public void PushSample(double l, double r,
      ref double swL, ref double swR,
      ref double scL, ref double scR,
      ref double sloL, ref double sloR,
      ref double shiL, ref double shiR) {
      swL += l * l; swR += r * r;
      cross += l * r; energyL += l * l; energyR += r * r;
      double absMax = Math.Max(Math.Abs(l), Math.Abs(r));
      if (absMax > burstPeak) burstPeak = absMax;

      double cl = coreL.Process(l), cr = coreR.Process(r);
      scL += cl * cl; scR += cr * cr;
      double ll = loL.Process(l), lr = loR.Process(r);
      sloL += ll * ll; sloR += lr * lr;
      double hl = hiL.Process(l), hr = hiR.Process(r);
      shiL += hl * hl; shiR += hr * hr;

      hopPower += hl * hl + hr * hr;
      hopBass += ll * ll + lr * lr;
      double ld = ll - lr;
      bassDifference += ld * ld;
      bassSamples++;

      if (++hopCount >= hopSamples) {
        if (hopPower > 2.2 * priorPower && hopPower > hopSamples * 0.00005) accent = true;
        if (hopBass > 2.5 * priorBass && hopBass > hopSamples * 0.001) bassAccent = true;
        priorBass = hopBass; hopBass = 0;
        priorPower = hopPower; hopPower = 0; hopCount = 0;
      }
    }

    public void ComputeFrame(long nowMs, double wL, double wR, double cL, double cR, double lL, double lR, double hL, double hR,
      out double panDir, out double panCore, out bool selfFire, out bool coreActive) {
      double widePeak = Math.Max(wL, wR);
      double corePeak = Math.Max(cL, cR);
      double lowPeak = Math.Max(lL, lR);
      double hiPeak = Math.Max(hL, hR);
      double panWide = DspMath.Pan(wL, wR);
      panCore = DspMath.Pan(cL, cR);
      double panLow = DspMath.Pan(lL, lR);
      double panHi = DspMath.Pan(hL, hR);

      if (Math.Abs(panWide) <= 0.103 && widePeak >= 0.18) {
        selfFireUntilMs = Math.Max(selfFireUntilMs, nowMs + 350);
      }

      // Stereo weapon effects need not be mono. Look for a balanced, loud,
      // broadband attack with substantial decorrelated energy in both ears.
      double corr = cross / (Math.Sqrt(energyL * energyR) + 1e-12);
      bool recent = nowMs - lastBurst <= (burstFrames >= 5 ? 350 : 140) && nowMs - lastAccent <= 480;
      bool sharp = accent && burstPeak > 4.0 * widePeak && Math.Abs(panWide) < 0.08;
      bool rise = hiPeak > Math.Max(0.003, prevHigh * 2.25) &&
                  corePeak > Math.Max(0.003, prevCore * (sharp ? 1.45 : 1.85));
      if (rise && Math.Abs(panWide) < 0.16 && Math.Abs(panHi) < 0.20) lastRise = nowMs;
      bool opening = nowMs - lastRise <= 60;
      double hiLimit = recent ? 0.14 : ((opening && Math.Abs(panWide) < 0.08) ? 0.17 : 0.10);
      bool burst = (opening || recent) && Math.Abs(panHi) < hiLimit &&
        Math.Abs(panWide) < (recent ? 0.19 : 0.14) && corr < 0.87 && corr > 0.08 &&
        widePeak >= 0.014 && burstPeak >= 0.078 && lowPeak >= 0.45 * widePeak &&
        hiPeak >= 0.095 * widePeak && corePeak >= 0.115 * widePeak;

      double diff = Math.Sqrt(bassDifference / Math.Max(1, bassSamples));
      bassDifference = 0; bassSamples = 0;
      if (nowMs <= lastFrame || nowMs - lastFrame > 100) {
        maskedBlocks = 0; lastMask = -10000; maskedUntil = -1;
      }
      lastFrame = nowMs;
      if (nowMs - lastMask <= 220 && diff > Math.Max(0.008, 3.5 * prevDifference) &&
          lowPeak > 0.015 && burstPeak > 0.09) maskedUntil = nowMs + 170;
      maskedBlocks = hiPeak > 0.007 && (hiPeak > 0.36 * widePeak || Math.Abs(panHi) > 0.30) &&
        diff < 0.006 && hiPeak > 4.0 * diff
        ? Math.Min(8, maskedBlocks + 1) : 0;
      if (maskedBlocks >= 2) lastMask = nowMs;
      prevDifference = diff;
      bool masked = nowMs < maskedUntil && diff > 0.007 &&
        Math.Abs(panWide) < 0.24 && Math.Abs(panLow) < 0.25 && corr > 0.06 && corr < 0.9 &&
        lowPeak >= 0.32 * widePeak && burstPeak >= 0.085 && corePeak >= 0.10 * widePeak;
      burst |= masked;

      bool follow = burstFrames >= 3 && nowMs - lastBurst <= (burstFrames >= 5 ? 480 : 240) && bassAccent &&
        lowPeak > 0.035 && lowPeak > 0.39 * widePeak && Math.Abs(panLow) < 0.18 &&
        Math.Abs(panWide) < 0.20 && corr > 0.12 && corr < 0.86 && burstPeak >= 0.16;
      burst |= follow;
      if (burst && (opening || accent || follow || masked)) lastAccent = nowMs;
      accent = bassAccent = false;
      prevHigh = hiPeak; prevCore = corePeak;
      cross = energyL = energyR = burstPeak = 0;

      if (burst) {
        burstFrames = (recent || follow) ? burstFrames + 1 : 1;
        long tail = burstFrames >= 5 ? 900 : burstFrames >= 2 ? 280 : 150;
        diffuseUntil = Math.Max(diffuseUntil, nowMs + tail);
        lastBurst = nowMs;
      }

      bool unilateral = Math.Abs(panWide) > 0.36 && Math.Abs(panHi) > 0.26 && panHi * panWide > 0;
      DiffuseFire = nowMs < diffuseUntil && !unilateral;
      selfFire = nowMs < selfFireUntilMs || DiffuseFire;

      double coreShare = corePeak / Math.Max(1e-9, widePeak);
      double hiShare = hiPeak / Math.Max(1e-9, widePeak);
      coreActive = corePeak >= 0.0012 && coreShare >= 0.12;
      bool centeredBassMask = lowPeak > 1.35 * corePeak && Math.Abs(panLow) < 0.15 && Math.Abs(panCore) > Math.Abs(panWide) + 0.06;
      if (coreActive && centeredBassMask) {
        double coreHiPan = (hiPeak >= 0.0008 && hiShare >= 0.05) ? (0.80 * panCore + 0.20 * panHi) : panCore;
        panDir = 0.88 * coreHiPan + 0.12 * panWide;
      } else if (hiPeak >= 0.0008 && panHi * panWide >= 0.0) {
        double blend = 0.78 * panWide + 0.22 * panHi;
        panDir = Math.Abs(blend) >= Math.Abs(panWide) ? blend : panWide;
      } else {
        panDir = panWide;
      }
    }
  }
}
