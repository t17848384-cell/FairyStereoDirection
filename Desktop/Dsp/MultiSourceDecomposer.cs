using System;
using System.Collections.Generic;
using FairyStereo.Ipc;

namespace FairyStereo.Desktop.Dsp {
  // STFT DUET + HRTF-Normalized Common-Fate Multi-Source Decomposer & Persistent 4-Target Tracker.
  // Flat 1D array layout + squared-coherence / energy short-circuiting for low-CPU real-time execution.
  internal sealed class MultiSourceDecomposer {
    public bool DiffuseCastMask { get; private set; }
    public float[] CenterProbe { get; private set; }
    public int AnalysisRate { get { return sr; } }

    const int NBins = 41;
    const int MaxSub = 12;
    const int ReferenceSamples = Fft512.N + 9 * 256;
    const int TrackLifetimeMs = 320;
    const double CenterLimit = 0.17;

    readonly int sr;
    readonly int binLo, nFreq;
    readonly int ringLen;
    readonly float[] ringL;
    readonly float[] ringR;
    int ringPos = 0;
    int newSamples = 0;
    readonly double[] latOnly = new double[NBins];

    readonly double[] hann = new double[Fft512.N];
    readonly double[] alphaF = new double[Fft512.N / 2 + 1];
    readonly double[] weightF = new double[Fft512.N / 2 + 1];
    readonly double[] gridU = new double[NBins];
    readonly double[] gaussK = new double[9];
    readonly double[] fftRe = new double[Fft512.N];
    readonly double[] fftIm = new double[Fft512.N];

    // Flattened 1D buffers (indexed as m * nFreq + fi or m * NBins + bi) avoid .NET 2D bounds overhead.
    readonly double[] subEL;
    readonly double[] subER;
    readonly double[] subCrRe;
    readonly double[] subCrIm;
    readonly float[] spatial = new float[StereoIpcProtocol.SpatialFloats];
    readonly float[] split = new float[StereoIpcProtocol.SplitFloats];
    readonly float[][] multiSpatial = new float[StereoIpcProtocol.MaxTracks][];
    readonly float[][] multiSplit = new float[StereoIpcProtocol.MaxTracks][];
    readonly int[] liveIdxBuf = new int[StereoIpcProtocol.MaxTracks];
    readonly double[] liveCleanSum = new double[StereoIpcProtocol.MaxTracks];
    readonly double[] liveTotalSum = new double[StereoIpcProtocol.MaxTracks];
    readonly double[] subUTf;
    readonly double[] subEnergy;
    readonly bool[] subActive;
    readonly double[] histSub = new double[MaxSub * NBins];
    readonly double[] histRaw = new double[NBins];
    readonly double[] histEval = new double[NBins];
    readonly double[] qMean = new double[4];
    bool lastMaskCenter;
    double lastMaxPeakU;
    double lastOppMinPeakH;

    sealed class PeakCand : IComparable<PeakCand> {
      public double U;
      public double H;
      public double RidgePower;
      public int RidgeBin, ContinuationId;
      public double Crest;
      public int PeakSub;
      public double PhaseMid;
      public readonly double[] BandQ = new double[4];
      public readonly double[] Env = new double[MaxSub];
      public int CompareTo(PeakCand other) { return other.H.CompareTo(H); }
    }

    readonly PeakCand[] peakBuffer;
    readonly List<PeakCand> candidates = new List<PeakCand>(StereoIpcProtocol.MaxTracks);
    readonly List<PeakCand> merged = new List<PeakCand>(StereoIpcProtocol.MaxTracks);
    readonly double[] rawEnv = new double[MaxSub];
    readonly double[] bandEnergy = new double[4];
    int peakCount;

    PeakCand NextPeak(double u, double height, double power, int bin, int continuation) {
      int index = peakCount++;
      PeakCand peak = peakBuffer[index];
      if (peak == null) peak = peakBuffer[index] = new PeakCand();
      peak.U = u;
      peak.H = height;
      peak.RidgePower = power;
      peak.RidgeBin = bin;
      peak.ContinuationId = continuation;
      return peak;
    }

    sealed class LiveTrack {
      public bool Active;
      public int Id;
      public int CueKind;
      public double U;
      public double Strength;
      public double Rms;
      public float T0, T1, T2, T3;
      public long LastSeenMs;
      public int RidgeBin;
      public long LastStrongMs;
    }

    readonly LiveTrack[] tracks = new LiveTrack[StereoIpcProtocol.MaxTracks];

    struct Observation {
      public TrackRecord Signal;
      public int RidgeBin, RequiredTrackId;
    }

    const int NewTrack = -1, RejectedContinuation = -2;
    readonly Observation[] observations = new Observation[StereoIpcProtocol.MaxTracks];
    readonly bool[] trackMatched = new bool[StereoIpcProtocol.MaxTracks];
    readonly int[] trial = new int[StereoIpcProtocol.MaxTracks], assignment = new int[StereoIpcProtocol.MaxTracks];
    double bestTotal;
    int nextTrackId = 1;

    readonly HalfRateDecimator half;

    readonly double[] airL = new double[MaxSub], airR = new double[MaxSub];
    readonly int airLo, airHi, airSplit;
    int splitLeft, splitRight;
    double priorTreble, trebleBias, priorResidual;
    double previousBand, previousAir, previousBias, meanBias;
    long biasStartMs, lastProtectedMs = -1000;
    long priorTrebleMs = -1000;
    double priorUpper;
    long priorUpperMs = -1000;

    public MultiSourceDecomposer(int sampleRate) {
      int analysisRate = Math.Max(16000, sampleRate);
      if (analysisRate == 176400 || analysisRate == 192000) {
        half = new HalfRateDecimator();
        analysisRate /= 2;
      }

      sr = analysisRate;
      ringLen = Math.Max(ReferenceSamples, Math.Min(sr, 96000) * 58 / 1000);
      ringL = new float[ringLen];
      ringR = new float[ringLen];
      for (int i = 0; i < StereoIpcProtocol.MaxTracks; i++) {
        tracks[i] = new LiveTrack();
        multiSpatial[i] = new float[StereoIpcProtocol.SpatialFloats];
        multiSplit[i] = new float[StereoIpcProtocol.SplitFloats];
      }
      for (int i = 0; i < Fft512.N; i++) hann[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (Fft512.N - 1));
      for (int b = 0; b < NBins; b++) gridU[b] = -1.0 + 2.0 * b / (NBins - 1);

      double kSum = 0;
      for (int i = -4; i <= 4; i++) {
        double v = Math.Exp(-0.5 * (i / 1.45) * (i / 1.45));
        gaussK[i + 4] = v; kSum += v;
      }
      for (int i = 0; i < 9; i++) gaussK[i] /= kSum;

      double binHz = (double)sr / Fft512.N;
      airLo = (int)Math.Ceiling(12000.0 / binHz);
      airSplit = (int)Math.Ceiling(14000.0 / binHz);
      airHi = Math.Min(Fft512.N / 2 - 1, (int)Math.Floor(16000.0 / binHz));
      binLo = Math.Max(1, (int)Math.Ceiling(125.0 / binHz));
      int binHi = Math.Min(Fft512.N / 2 - 1, (int)Math.Floor(11000.0 / binHz));
      nFreq = binHi - binLo + 1;
      peakBuffer = new PeakCand[NBins + nFreq];
      int totalCells = MaxSub * nFreq;
      subEL = new double[totalCells];
      subER = new double[totalCells];
      subCrRe = new double[totalCells];
      subCrIm = new double[totalCells];
      subUTf = new double[totalCells];
      subEnergy = new double[totalCells];
      subActive = new bool[totalCells];

      for (int k = 0; k <= Fft512.N / 2; k++) {
        double fk = k * binHz;
        if (fk < 120.0 || fk > 11000.0) { alphaF[k] = 1.0; weightF[k] = 0.0; }
        else if (fk < 420.0) { alphaF[k] = 0.78; weightF[k] = 1.00; }
        else if (fk < 2600.0) { alphaF[k] = 0.72; weightF[k] = 0.55; }
        else if (fk < 5500.0) { alphaF[k] = 1.05; weightF[k] = 1.15; }
        else { alphaF[k] = 1.35; weightF[k] = 1.25; }
      }
    }

    public void PushSample(double l, double r) {
      if (half != null && !half.Push(ref l, ref r)) return;
      ringL[ringPos] = (float)l;
      ringR[ringPos] = (float)r;
      ringPos++;
      if (ringPos >= ringLen) ringPos = 0;
      if (newSamples < ringLen) newSamples++;
    }

    void Assign(int i, int n, int used, double total) {
      if (total >= bestTotal) return;
      if (i == n) {
        bestTotal = total;
        Array.Copy(trial, assignment, n);
        return;
      }
      TrackRecord obs = observations[i].Signal;
      for (int k = 0; k < StereoIpcProtocol.MaxTracks; k++) {
        LiveTrack tr = tracks[k];
        if (!tr.Active || (used & (1 << k)) != 0 || tr.U * obs.ULat <= 0) continue;
        double du = Math.Abs(obs.ULat - tr.U);
        if (du > 0.38) continue;
        double sim = obs.T0 * tr.T0 + obs.T1 * tr.T1 + obs.T2 * tr.T2 + obs.T3 * tr.T3;
        trial[i] = k;
        Assign(i + 1, n, used | (1 << k), total + du + 0.12 * (1.0 - DspMath.Clamp(sim, -1, 1)));
      }
      trial[i] = NewTrack;
      Assign(i + 1, n, used, total + 0.47);
    }

    void Convolve9(double[] src, double[] dst) {
      for (int b = 0; b < NBins; b++) {
        double s = 0;
        for (int k = -4; k <= 4; k++) {
          int idx = b + k;
          if (idx >= 0 && idx < NBins) s += src[idx] * gaussK[k + 4];
        }
        dst[b] = s;
      }
    }

    double TrebleEvidence(int nSub, long nowMs) {
      int lCount = 0, rCount = 0;
      double sL = 0, sR = 0, hL = 0, hR = 0;
      double midSum = 0, highSum = 0, diffSum = 0;
      int first = Math.Max(0, (int)Math.Ceiling(7500.0 * Fft512.N / sr) - binLo);
      int last = Math.Min(nFreq - 1, (int)Math.Floor(10250.0 * Fft512.N / sr) - binLo);
      if (nSub < 2 || first >= last || airHi - airLo < 5) return 0;
      for (int m = 0; m < nSub; m++) {
        int row = m * nFreq;
        double l = 0, r = 0, cross = 0;
        for (int fi = first; fi <= last; fi++) {
          int idx = row + fi;
          l += subEL[idx]; r += subER[idx]; cross += subCrRe[idx];
        }
        diffSum += 1.0 - 2.0 * cross / (l + r + 1e-12);
        double lower = DspMath.Pan(Math.Sqrt(l), Math.Sqrt(r));
        double higher = DspMath.Pan(Math.Sqrt(airL[m]), Math.Sqrt(airR[m]));
        midSum += lower; highSum += higher;
        if (lower > 0.07 && higher > 0.07) rCount++;
        if (lower < -0.07 && higher < -0.07) lCount++;
        sL += l; sR += r; hL += airL[m]; hR += airR[m];
      }
      double p = DspMath.Pan(Math.Sqrt(sL), Math.Sqrt(sR));
      double q = DspMath.Pan(Math.Sqrt(hL), Math.Sqrt(hR));
      int count = p > 0 ? rCount : lCount;
      if (Math.Min(sL + sR, hL + hR) < 0.022 * nSub) return 0;
      double midAvg = midSum / nSub, highAvg = highSum / nSub;
      double contrast = 0.45 * midAvg + 0.55 * highAvg;
      bool linked = nowMs > priorTrebleMs && nowMs - priorTrebleMs < 85;
      if (!linked) { trebleBias = meanBias = 0; biasStartMs = nowMs; }
      double a = 0.5 * (midAvg + previousBand) - previousBias;
      double b = 0.5 * (highAvg + previousAir) - previousBias;
      double current = 0.70 * midAvg + 0.30 * highAvg;
      bool calibrated = nowMs - biasStartMs >= 160;
      bool consistent = calibrated && a * b > 0 && Math.Abs(a) > 0.08 &&
        Math.Abs(b) > 0.035 && Math.Abs(0.70 * a + 0.30 * b) > 0.10 &&
        a * midAvg > 0 && a * previousBand > 0 && a * highAvg > 0 &&
        Math.Abs(current) > 0.075 && Math.Abs(current - previousBias) > 0.09 &&
        diffSum > 0.38 * nSub;
      previousBias = meanBias;
      previousBand = midAvg; previousAir = highAvg;
      if (Math.Abs(current - meanBias) < 0.10)
        meanBias = DspMath.Clamp(meanBias + (calibrated ? 0.14 : 0.40) * (current - meanBias), -0.06, 0.06);
      double residual = contrast - trebleBias;
      if (Math.Abs(residual) < 0.105)
        trebleBias = DspMath.Clamp(trebleBias + 0.30 * residual, -0.08, 0.08);
      bool stable = linked && priorResidual * residual > 0 &&
        Math.Abs(priorResidual) > 0.095 && Math.Abs(residual) > 0.105 &&
        Math.Abs(residual + priorResidual) > 0.26;
      priorResidual = residual;
      bool continued = linked && priorTreble * contrast > 0 && Math.Abs(priorTreble) > 0.118;
      priorTreble = contrast; priorTrebleMs = nowMs;
      if (consistent) return current;
      if (nSub >= 9 && Math.Abs(highAvg) > 0.17 && highAvg * q > 0 &&
          (highAvg > 0 ? splitRight : splitLeft) * 3 >= nSub &&
          (midAvg * highAvg >= 0 || Math.Abs(midAvg) < 0.05)) return highAvg;
      if (midAvg * highAvg > 0 && residual * contrast > 0 && Math.Abs(contrast) > 0.10 &&
         (stable || Math.Abs(residual) >= 0.17)) return contrast;
      if (midAvg * highAvg > 0 && Math.Abs(midAvg) > 0.025 &&
         (Math.Abs(highAvg) > 0.225 || (continued && Math.Abs(contrast) > 0.128))) return contrast;
      if (p * q <= 0) return 0;
      bool twin = count * 2 >= nSub && Math.Abs(p) >= 0.11 && Math.Abs(q) >= 0.18 && Math.Abs(p + q) >= 0.38;
      bool dominant = Math.Abs(q) >= 0.32 && Math.Abs(p) >= 0.035 && count * 3 >= nSub;
      if (!twin && !dominant) return 0;
      return (p + q) * 0.5;
    }

    double UpperBalance(int nSub, long nowMs) {
      int minFi = Math.Max(0, (int)Math.Ceiling(3400.0 * Fft512.N / sr) - binLo);
      int right = 0, left = 0;
      double sumL = 0, sumR = 0, topL = 0, topR = 0;
      int splitIdx = (int)Math.Ceiling(7300.0 * Fft512.N / sr) - binLo;
      for (int m = 0; m < nSub; m++) {
        int row = m * nFreq;
        double l = 0, r = 0;
        for (int fi = minFi; fi < nFreq; fi++) {
          int idx = row + fi;
          double el = subEL[idx], er = subER[idx];
          l += el; r += er;
          if (fi >= splitIdx) { topL += el; topR += er; }
        }
        double p = DspMath.Pan(Math.Sqrt(l), Math.Sqrt(r));
        if (p > 0.12) right++;
        if (p < -0.12) left++;
        sumL += l; sumR += r;
      }
      double pan = DspMath.Pan(Math.Sqrt(sumL), Math.Sqrt(sumR));
      int votes = pan > 0 ? right : left;
      double upper = DspMath.Pan(Math.Sqrt(topL), Math.Sqrt(topR));
      double mid = DspMath.Pan(Math.Sqrt(Math.Max(0, sumL - topL)), Math.Sqrt(Math.Max(0, sumR - topR)));
      bool persistent = nowMs > priorUpperMs && nowMs - priorUpperMs < 85 &&
        priorUpper * pan > 0 && Math.Abs(priorUpper) > 0.09;
      priorUpper = pan;
      priorUpperMs = nowMs;
      bool aligned = upper * mid > 0 && Math.Abs(upper) > 0.14 && Math.Abs(mid) > 0.065;
      bool strong = votes * 2 >= nSub && Math.Abs(pan) >= (persistent ? 0.15 : 0.20) &&
        (Math.Max(Math.Abs(mid), Math.Abs(upper)) >= 0.23 || Math.Abs(mid - upper) > 0.10);
      bool supported = aligned && votes * 3 >= nSub &&
        (persistent ? (Math.Abs(pan) >= 0.085 && Math.Abs(upper) > 0.19) : (Math.Abs(upper) > 0.23 && Math.Abs(pan) > 0.12));
      return strong || supported ? pan : 0.0;
    }

    bool IndependentFlank(double u, int nSub, double upper) {
      if (u * upper > 0 && Math.Abs(u) >= 0.19) return true;
      if (Math.Abs(u) < 0.32 || nSub < 2) return false;
      int needed = Math.Min(nSub, Math.Abs(u) < 0.45 ? Math.Max(4, (nSub + 1) / 2) : 3);
      for (int fi = 1; fi < nFreq - 1; fi++) {
        int run = 0;
        double phaseX = 0, phaseY = 0;
        for (int m = 0; m < nSub; m++) {
          int idx = m * nFreq + fi;
          double p = subUTf[idx];
          if (!subActive[idx] || Math.Abs(p - u) > 0.17 || p * u <= 0 ||
             subEnergy[idx] < subEnergy[idx - 1] || subEnergy[idx] < subEnergy[idx + 1]) {
            run = 0; continue;
          }
          double l = subEL[idx - 1] + subEL[idx] + subEL[idx + 1];
          double r = subER[idx - 1] + subER[idx] + subER[idx + 1];
          double re = subCrRe[idx - 1] + subCrRe[idx] + subCrRe[idx + 1];
          double im = subCrIm[idx - 1] + subCrIm[idx] + subCrIm[idx + 1];
          double magSq = re * re + im * im;
          if (magSq < 0.8836 * l * r) { run = 0; continue; }
          if (run == 0) { phaseX = 0; phaseY = 0; }
          double invMag = 1.0 / (Math.Sqrt(magSq) + 1e-12);
          phaseX += re * invMag; phaseY += im * invMag;
          run++;
          if (run >= needed && phaseX * phaseX + phaseY * phaseY >= 0.9216 * run * run) return true;
        }
      }
      return false;
    }

    void ResolveRidges(int nSub, double totalPower, long nowMs) {
      if (nSub < 3) return;
      int first = Math.Max(4, (int)Math.Ceiling(1600.0 * Fft512.N / sr) - binLo);
      for (int fi = first; fi < nFreq - 4; fi++) {
        double l = 0, r = 0, nl = 0, nr = 0, crossR = 0, crossI = 0;
        int votes = 0;
        for (int m = 0; m < nSub; m++) {
          int idx = m * nFreq + fi;
          double center = subEnergy[idx];
          if (center < subEnergy[idx - 1] || center < subEnergy[idx + 1]) continue;
          double floorL = subEL[idx - 4] + subEL[idx + 4] + subEL[idx - 3] + subEL[idx + 3];
          double floorR = subER[idx - 4] + subER[idx + 4] + subER[idx - 3] + subER[idx + 3];
          if (center < 4 * (floorL + floorR) || center < 1e-9) continue;
          votes++; nl += floorL; nr += floorR;
          // Retain the original accumulation order for deterministic replay.
          for (int j = idx - 1; j <= idx + 1; ++j) {
            l += subEL[j]; r += subER[j];
            crossR += subCrRe[j]; crossI += subCrIm[j];
          }
        }
        if (votes < 2 || votes * 3 < nSub || l + r < 0.005 * totalPower ||
           crossR * crossR + crossI * crossI < 0.40 * l * r) continue;
        double p = DspMath.Pan(Math.Sqrt(Math.Max(0, l - 0.5 * nl)), Math.Sqrt(Math.Max(0, r - 0.5 * nr)));
        double u = DspMath.Clamp(DspMath.Atanh(p) / alphaF[fi + binLo], -1, 1);
        if (Math.Abs(u) < 0.32) continue;

        int continuation = 0;
        if (votes < 3 || votes * 2 < nSub || l + r < 0.018 * totalPower) {
          LiveTrack nearest = null;
          double distance = 0.12;
          for (int z = 0; z < tracks.Length; z++) {
            LiveTrack tr = tracks[z];
            double du = Math.Abs(tr.U - u);
            if (tr.Active && tr.RidgeBin > 0 && Math.Abs(tr.RidgeBin - fi) <= 1 &&
                nowMs > tr.LastSeenMs && nowMs - tr.LastSeenMs <= 85 &&
                nowMs - tr.LastStrongMs <= 125 && du < distance) {
              nearest = tr; distance = du;
            }
          }
          if (nearest == null) continue;
          continuation = nearest.Id;
          u = 0.60 * u + 0.40 * nearest.U;
        }

        int bin = (int)Math.Round(0.5 * (u + 1) * (NBins - 1));
        double strength = 0;
        for (int b = Math.Max(0, bin - 5); b <= Math.Min(NBins - 1, bin + 5); b++)
          strength = Math.Max(strength, histEval[b]);
        if (strength <= 0) continue;

        bool shadowed = false;
        for (int j = 0; j < candidates.Count; j++)
          if (Math.Abs(candidates[j].U - u) < 0.35 && candidates[j].RidgePower >= l + r) shadowed = true;
        if (shadowed) continue;

        PeakCand ridge = NextPeak(u, strength, l + r, fi, continuation);
        double[] env = ridge.Env;
        int pk = 0;
        double sum = 0;
        for (int m = 0; m < nSub; m++) {
          env[m] = subEnergy[m * nFreq + fi];
          sum += env[m];
          if (env[m] > env[pk]) pk = m;
        }
        for (int j = candidates.Count - 1; j >= 0; j--) {
          PeakCand other = candidates[j];
          if (other.U * u <= 0) continue;
          if (Math.Abs(other.U - u) >= 0.35 &&
            (other.RidgePower > 0 || IndependentFlank(other.U, nSub, 0))) continue;
          ridge.H = Math.Max(ridge.H, other.H);
          candidates.RemoveAt(j);
        }
        ridge.PeakSub = pk;
        ridge.Crest = nSub * env[pk] / sum;
        candidates.Add(ridge);
      }
    }

    long diffuseCastUntilMs = -10000;

    // Generic anti-phase / stereo-widened centered burst guard (application-agnostic).
    bool CheckDiffuseCast(long nowMs, int nSub, double blockRmsPeak, bool globalSelfFire, bool diffuseFire) {
      if (globalSelfFire || diffuseFire || blockRmsPeak < 0.010 || nSub < 2) {
        diffuseCastUntilMs = -10000;
        return false;
      }
      double totL = 0, totR = 0, totRe = 0, lowL = 0, lowR = 0, lowRe = 0;
      double negReE = 0, totE = 0, posE = 0, negE = 0;
      double antiCentLoE = 0, centNegReE = 0, lo900L = 0, lo900R = 0, lo900Re = 0;
      int lowCut = Math.Min(nFreq, Math.Max(1, (int)Math.Floor(1500.0 * Fft512.N / sr) - binLo + 1));
      int lowCut900 = Math.Min(lowCut, Math.Max(1, (int)Math.Floor(920.0 * Fft512.N / sr) - binLo + 1));
      for (int m = 0; m < nSub; m++) {
        int row = m * nFreq;
        for (int f = 0; f < nFreq; f++) {
          int idx = row + f;
          double l = subEL[idx], r = subER[idx], re = subCrRe[idx], e = l + r;
          totL += l; totR += r; totRe += re; totE += e;
          if (f < lowCut) { lowL += l; lowR += r; lowRe += re; }
          if (f < lowCut900) { lo900L += l; lo900R += r; lo900Re += re; }
          if (re < 0) negReE += e;
          double al = Math.Sqrt(l), ar = Math.Sqrt(r);
          double p = (ar - al) / (ar + al + 1e-12);
          if (Math.Abs(p) < 0.25) {
            if (re < 0) centNegReE += e;
            if (f < lowCut900 && re < -0.55 * al * ar) antiCentLoE += e;
          }
          if (p > 0.15) posE += e;
          else if (p < -0.15) negE += e;
        }
      }
      double energyScale = nSub * Fft512.N * (Fft512.N - 1) * (3.0 / 16.0);
      if (Math.Max(totL, totR) < energyScale * 0.0028 * 0.0028) {
        diffuseCastUntilMs = -10000;
        return false;
      }
      double netPan = Math.Abs(DspMath.Pan(Math.Sqrt(totL), Math.Sqrt(totR)));
      double ic = totRe / (Math.Sqrt(totL * totR) + 1e-12);
      double lowIc = lowRe / (Math.Sqrt(lowL * lowR) + 1e-12);
      double lo900Ic = lo900Re / (Math.Sqrt(lo900L * lo900R) + 1e-12);
      double negFrac = negReE / totE;
      double oppPan = Math.Min(posE, negE) / Math.Max(1e-12, posE + negE);
      // Physical HRTF cannot invert phase below 920 Hz at centered pan (|p| < 0.25), whereas centered
      // anti-phase stereo-widened ability casts exhibit strong sub-920 Hz centered anti-phase.
      double antiCentLoFrac = antiCentLoE / Math.Max(1e-12, lo900L + lo900R);
      double centNegFrac = centNegReE / Math.Max(1e-12, totE);
      bool hasCenteredAnti = (antiCentLoFrac >= 0.32) || (lo900Ic < -0.45 && centNegFrac >= 0.26);
      bool hit = netPan < 0.24 && oppPan >= 0.14 && hasCenteredAnti &&
                 ((ic < 0.22 && negFrac > 0.42) || (lowIc < 0.15 && negFrac > 0.36));
      if (hit) {
        diffuseCastUntilMs = Math.Max(diffuseCastUntilMs, nowMs + 150);
        return true;
      }
      if (nowMs < diffuseCastUntilMs && netPan < 0.28 && oppPan >= 0.10) return true;
      if (netPan >= 0.30 || oppPan < 0.08) diffuseCastUntilMs = -10000;
      return false;
    }

    // A widened center can form two apparent side peaks even after rejecting
    // inverted low bins. Keep the generic 1.2.9.9 consistency check only.
    bool ConsistentInDiffuseBlock(double u, int nSub, long nowMs) {
      if (Math.Abs(u) < .25 || nSub < 3) return false;
      int stable = 0;
      double aligned = 0, total = 0;
      for (int m = 0; m < nSub; ++m) {
        double left = 0, right = 0, part = 0;
        for (int f = 0; f < nFreq; ++f) {
          int idx = m * nFreq + f;
          left += subEL[idx];
          right += subER[idx];
          if (subActive[idx] && Math.Abs(subUTf[idx] - u) < .19) part += subEnergy[idx];
        }
        total += left + right;
        aligned += part;
        if (DspMath.Pan(Math.Sqrt(left), Math.Sqrt(right)) * Math.Sign(u) > .24) ++stable;
      }
      if (stable * 4 >= 3 * nSub && aligned > .32 * total) return true;
      if (aligned <= .22 * total) return false;
      foreach (LiveTrack tr in tracks) {
        if (tr.Active && nowMs - tr.LastSeenMs <= 95 && tr.U * u > 0 && Math.Abs(tr.U - u) < .22)
          return IndependentFlank(u, nSub, 0);
      }
      return false;
    }

    public int AnalyzeAndTrack(long nowMs, double blockRmsPeak, bool globalSelfFire, TrackRecord[] outTracks, bool diffuseFire = false, bool needSpatial = true) {
      CenterProbe = null;
      DiffuseCastMask = false;
      if (blockRmsPeak < 0.0028) { newSamples = 0; diffuseCastUntilMs = -10000; }
      if (newSamples < Fft512.N) return DecayAndCollect(nowMs, outTracks, null);

      int avail = newSamples;
      newSamples = 0;
      int nSub = Math.Min(MaxSub, 1 + (avail - Fft512.N) / 256);
      double sumLeft;
      double total = MeasureSpectrum(avail, nSub, diffuseFire, out sumLeft);
      bool diffuseCast = CheckDiffuseCast(nowMs, nSub, blockRmsPeak, globalSelfFire, diffuseFire);
      DiffuseCastMask = diffuseCast;

      bool maskCenter;
      double minPeakH;
      if (!BuildHistogram(avail, nSub, total, globalSelfFire, diffuseFire, diffuseCast, out maskCenter, out minPeakH)) {
        if (needSpatial && !diffuseCast && !globalSelfFire && !diffuseFire) AttachSpatialBands(nSub, outTracks, 0);
        return DecayAndCollect(nowMs, outTracks, null);
      }

      double upper = 0;
      if (diffuseFire) {
        lastProtectedMs = nowMs;
        upper = UpperBalance(nSub, nowMs);
        double treble = TrebleEvidence(nSub, nowMs);
        if (upper == 0) upper = treble;
      }

      FindPeaks(nowMs, nSub, total, sumLeft, minPeakH, upper, globalSelfFire, diffuseFire);
      MergePeaks(nSub, upper, diffuseFire);
      int count = BuildObservations(nSub, total, blockRmsPeak, maskCenter, globalSelfFire);
      if (diffuseCast) {
        int keep = 0;
        for (int i = 0; i < count; ++i) {
          if (ConsistentInDiffuseBlock(observations[i].Signal.ULat, nSub, nowMs))
            observations[keep++] = observations[i];
        }
        count = keep;
      }
      int reported = UpdateTracks(nowMs, count, outTracks);
      if (needSpatial && !diffuseCast && !globalSelfFire && !diffuseFire) AttachSpatialBands(nSub, outTracks, reported);
      return reported;
    }

    void AttachSpatialBands(int nSub, TrackRecord[] output, int count) {
      int liveCount = 0;
      for (int i = 0; i < count; i++) {
        if (output[i].Rms > 0) liveIdxBuf[liveCount++] = i;
      }
      if (nSub < 3 || sr < 44100 || sr > 96000) return;

      if (liveCount <= 1) {
        int owner = liveCount == 1 ? liveIdxBuf[0] : -1;
        Array.Clear(spatial, 0, spatial.Length);
        int halfCount = owner >= 0 && nSub >= 5 ? (nSub - 1) / 2 : 0;
        if (halfCount > 0) Array.Clear(split, 0, split.Length);
        for (int f = 0; f < nFreq; f++) {
          int scaledHz = (binLo + f) * sr - 72000;
          if (scaledHz < 0) continue;
          int band = scaledHz / (375 * Fft512.N);
          if (band >= StereoIpcProtocol.SpatialBands) break;
          double l = 0, r = 0, re = 0, im = 0;
          for (int m = 0; m < nSub; m++) {
            int idx = m * nFreq + f;
            double el = subEL[idx], er = subER[idx], cre = subCrRe[idx], cim = subCrIm[idx];
            l += el; r += er; re += cre; im += cim;
            if (m < halfCount || m >= nSub - halfCount) {
              int at = 4 * (band + (m < halfCount ? 0 : StereoIpcProtocol.SpatialBands));
              split[at] += (float)el; split[at + 1] += (float)er;
              split[at + 2] += (float)cre; split[at + 3] += (float)cim;
            }
          }
          int pos = band * 4;
          spatial[pos] += (float)l; spatial[pos + 1] += (float)r;
          spatial[pos + 2] += (float)re; spatial[pos + 3] += (float)im;
        }
        if (owner >= 0) {
          output[owner].Spatial = spatial;
          output[owner].Purity = 1.0f;
          if (halfCount > 0) output[owner].Split = split;
        } else {
          double sum = 0;
          for (int i = 0; i < StereoIpcProtocol.SpatialBands; i++) sum += spatial[4 * i] + spatial[4 * i + 1];
          double lo = spatial[40] + spatial[41], hi = spatial[80] + spatial[81];
          if (sum > 1e-6 && lo > .06 * sum && hi > .08 * sum && lo + hi + spatial[84] + spatial[85] > .31 * sum &&
             Math.Abs(spatial[40] - spatial[41]) < .42 * lo && Math.Abs(spatial[80] - spatial[81]) < .42 * hi)
            CenterProbe = spatial;
        }
        return;
      }

      // Multi-source path (2..4 live tracks): build full-band side-aware Wiener DUET masked 28-band spectra
      // and disjoint half-window split spectra for dominant primary tracks.
      int halfCountMulti = nSub >= 5 ? (nSub - 1) / 2 : 0;
      for (int li = 0; li < liveCount; li++) {
        Array.Clear(multiSpatial[li], 0, StereoIpcProtocol.SpatialFloats);
        if (halfCountMulti > 0) Array.Clear(multiSplit[li], 0, StereoIpcProtocol.SplitFloats);
        liveCleanSum[li] = 0.0;
        liveTotalSum[li] = 0.0;
      }
      double minAbsU = lastMaskCenter ? 0.15 : 0.06;
      for (int f = 0; f < nFreq; f++) {
        int scaledHz = (binLo + f) * sr - 72000;
        if (scaledHz < 0) continue;
        int band = scaledHz / (375 * Fft512.N);
        if (band >= StereoIpcProtocol.SpatialBands) break;
        int pos = band * 4;
        int k = binLo + f;
        double invAlpha = 1.0 / alphaF[k];
        double fMaxE = 0.0;
        for (int m = 0; m < nSub; m++) {
          double e = subEnergy[m * nFreq + f];
          if (e > fMaxE) fMaxE = e;
        }
        if (fMaxE <= 1e-11) continue;
        double fFloor = fMaxE * 1e-4;
        for (int m = 0; m < nSub; m++) {
          int idx = m * nFreq + f;
          double eTot = subEnergy[idx];
          if (eTot < fFloor) continue;
          int f0 = f > 0 ? idx - 1 : idx;
          int f2 = f < nFreq - 1 ? idx + 1 : idx;
          double cRe = subCrRe[f0] + subCrRe[idx] + subCrRe[f2];
          double cIm = subCrIm[f0] + subCrIm[idx] + subCrIm[f2];
          double bL = subEL[f0] + subEL[idx] + subEL[f2];
          double bR = subER[f0] + subER[idx] + subER[f2];
          double prod = bL * bR;
          double cMagSq = cRe * cRe + cIm * cIm;
          if (cMagSq < 0.0784 * prod) continue; // local 3-bin coherence >= 0.28
          double coh3 = Math.Sqrt(cMagSq) / (Math.Sqrt(prod) + 1e-12);
          double al = Math.Sqrt(subEL[idx]);
          double ar = Math.Sqrt(subER[idx]);
          double rawPan = (ar - al) / (ar + al + 1e-12);
          double u = DspMath.Clamp(DspMath.Atanh(rawPan) * invAlpha, -1.0, 1.0);
          if (Math.Abs(u) < minAbsU) continue;

          // Match only to same-side tracks (zero cross-ear contamination!), competing against other tracks & center clutter
          int bestLi = -1, sameSideCount = 0;
          double d1 = 1e9, d2 = lastMaskCenter ? Math.Abs(u) : 1e9;
          for (int li = 0; li < liveCount; li++) {
            double trU = output[liveIdxBuf[li]].ULat;
            double d = Math.Abs(u - trU);
            if (u * trU > 0.0) {
              sameSideCount++;
              if (d < d1) {
                if (d1 < d2) d2 = d1;
                d1 = d;
                bestLi = li;
              } else if (d < d2) {
                d2 = d;
              }
            } else if (d < d2) {
              d2 = d;
            }
          }
          if (bestLi < 0) continue;
          double trBestU = output[liveIdxBuf[bestLi]].ULat;
          // Reject near-center 50/50 collision bins where opposite-side sources canceled toward u=0
          if (Math.Abs(u) < Math.Max(minAbsU, 0.32 * Math.Abs(trBestU))) continue;
          double sep;
          if (sameSideCount == 1) {
            if (Math.Abs(u) < Math.Abs(trBestU) && d1 > 0.50) continue;
            // Preserve natural ILD across frequency bands without cubing |u|
            sep = DspMath.Clamp(1.0 - 0.75 * Math.Max(0.0, d1 - 0.18), 0.38, 1.0);
          } else {
            if (d1 > 0.48) continue;
            sep = d2 >= 1e8 ? 1.0 : DspMath.Clamp((d2 - d1) / (d2 + d1 + 0.06), 0.0, 1.0);
          }
          double cohW = DspMath.Clamp((coh3 - 0.26) / 0.50, 0.18, 1.0);
          double w = (sameSideCount == 1 ? (sep * sep) : (sep * sep * sep)) * cohW;
          liveTotalSum[bestLi] += eTot;
          if (sep >= 0.35) liveCleanSum[bestLi] += eTot * sep;
          if (w < 0.03) continue;
          float wl = (float)(w * subEL[idx]);
          float wr = (float)(w * subER[idx]);
          float wre = (float)(w * subCrRe[idx]);
          float wim = (float)(w * subCrIm[idx]);
          float[] dst = multiSpatial[bestLi];
          dst[pos] += wl;
          dst[pos + 1] += wr;
          dst[pos + 2] += wre;
          dst[pos + 3] += wim;
          if (halfCountMulti > 0 && (m < halfCountMulti || m >= nSub - halfCountMulti)) {
            int at = 4 * (band + (m < halfCountMulti ? 0 : StereoIpcProtocol.SpatialBands));
            float[] sDst = multiSplit[bestLi];
            sDst[at] += wl;
            sDst[at + 1] += wr;
            sDst[at + 2] += wre;
            sDst[at + 3] += wim;
          }
        }
      }
      int domLi = -1;
      double domRms = 0.0, secRms = 0.0;
      for (int li = 0; li < liveCount; li++) {
        int oi = liveIdxBuf[li];
        double purity = liveTotalSum[li] > 1e-12 ? DspMath.Clamp(liveCleanSum[li] / liveTotalSum[li], 0.0, 1.0) : 0.0;
        if (purity >= 0.18) {
          output[oi].Spatial = multiSpatial[li];
          output[oi].Purity = (float)purity;
        }
        double rVal = output[oi].Rms;
        if (rVal > domRms) {
          secRms = domRms;
          domRms = rVal;
          domLi = li;
        } else if (rVal > secRms) {
          secRms = rVal;
        }
      }
      if (halfCountMulti > 0 && domLi >= 0 && domRms >= 1.35 * Math.Max(1e-9, secRms)) {
        int domOi = liveIdxBuf[domLi];
        if (output[domOi].Spatial != null && output[domOi].Purity >= 0.42f) {
          output[domOi].Split = multiSplit[domLi];
        }
      }
    }

    double MeasureSpectrum(int avail, int nSub, bool diffuseFire, out double sumLeft) {
      int startBase = ringPos - avail;
      if (startBase < 0) startBase += ringLen;
      double sumEnergyAll = 0;
      sumLeft = 0;
      splitLeft = splitRight = 0;

      for (int m = 0; m < nSub; m++) {
        int subStart = startBase + (nSub == 1 ? avail - Fft512.N : m * (avail - Fft512.N) / (nSub - 1));
        for (int i = 0; i < Fft512.N; i++) {
          int idx = subStart + i;
          while (idx >= ringLen) idx -= ringLen;
          double w = hann[i];
          fftRe[i] = ringL[idx] * w;
          fftIm[i] = ringR[idx] * w;
        }
        Fft512.Forward(fftRe, fftIm);

        if (diffuseFire) {
          double hl = 0, hr = 0, lowerL = 0, lowerR = 0;
          for (int k = airLo; k <= airHi; k++) {
            if (k == airSplit) { lowerL = hl; lowerR = hr; }
            int nk = Fft512.N - k;
            double x = fftRe[k] + fftRe[nk], y = fftIm[k] - fftIm[nk];
            double z = fftIm[k] + fftIm[nk], v = fftRe[nk] - fftRe[k];
            hl += x * x + y * y; hr += z * z + v * v;
          }
          airL[m] = hl * 0.25; airR[m] = hr * 0.25;
          if (nSub >= 9 && lowerL + lowerR > 0.04 && hl + hr - lowerL - lowerR > 0.04) {
            double a = DspMath.Pan(Math.Sqrt(lowerL), Math.Sqrt(lowerR));
            double b = DspMath.Pan(Math.Sqrt(hl - lowerL), Math.Sqrt(hr - lowerR));
            if (a > 0.12 && b > 0.12) splitRight++;
            if (a < -0.12 && b < -0.12) splitLeft++;
          }
        }

        int row = m * nFreq;
        for (int fi = 0; fi < nFreq; fi++) {
          int k = binLo + fi;
          int nk = Fft512.N - k;
          double xlRe = 0.5 * (fftRe[k] + fftRe[nk]);
          double xlIm = 0.5 * (fftIm[k] - fftIm[nk]);
          double xrRe = 0.5 * (fftIm[k] + fftIm[nk]);
          double xrIm = 0.5 * (fftRe[nk] - fftRe[k]);
          double el = xlRe * xlRe + xlIm * xlIm;
          double er = xrRe * xrRe + xrIm * xrIm;
          int dst = row + fi;
          subEL[dst] = el;
          subER[dst] = er;
          subCrRe[dst] = xlRe * xrRe + xlIm * xrIm;
          subCrIm[dst] = xlIm * xrRe - xlRe * xrIm;
          double eTot = el + er;
          subEnergy[dst] = eTot;
          sumEnergyAll += eTot;
          sumLeft += el;
        }
      }
      return sumEnergyAll;
    }

    bool BuildHistogram(int avail, int nSub, double sumEnergyAll, bool globalSelfFire,
                        bool diffuseFire, bool diffuseCast, out bool maskCenter, out double minPeakH) {
      double meanE = sumEnergyAll / Math.Max(1, nSub * nFreq);
      double eFloor = Math.Max(1e-9, meanE * 0.18);
      double flankFloor = Math.Max(1e-9, meanE * 0.017);
      int antiPhaseCut = (int)Math.Floor(2000.0 * Fft512.N / sr);
      int qLen = Math.Max(1, nFreq / 4);
      double q0L = 0.0, q0R = 0.0;
      for (int m = 0; m < nSub; m++) {
        int row = m * nFreq;
        for (int fi = 0; fi < qLen && fi < nFreq; fi++) {
          q0L += subEL[row + fi];
          q0R += subER[row + fi];
        }
      }
      double q0E = q0L + q0R;
      // Only activate upper-band floor rescue when centered low-frequency rumble (>76% energy) floods global meanE.
      // Prevents splitting a single clean transient into low-mid and high-air tracks on the same side.
      bool centeredBassFlood = !globalSelfFire && q0E > 0.76 * sumEnergyAll &&
                               Math.Abs(DspMath.Pan(Math.Sqrt(q0L), Math.Sqrt(q0R))) < 0.22;
      double upperRescueFloor = centeredBassFlood
        ? Math.Max(meanE * 0.045, 0.22 * (sumEnergyAll - q0E) / Math.Max(1, nSub * Math.Max(1, nFreq - qLen)))
        : eFloor;
      double minE = globalSelfFire ? flankFloor : Math.Min(eFloor, upperRescueFloor);

      Array.Clear(histRaw, 0, NBins);

      for (int m = 0; m < nSub; m++) {
        int row = m * nFreq;
        int hRow = m * NBins;
        Array.Clear(histSub, hRow, NBins);
        for (int fi = 0; fi < nFreq; fi++) {
          int idx = row + fi;
          int k = binLo + fi;
          double eTot = subEnergy[idx];
          double wf = weightF[k];
          if (eTot < minE || wf <= 0.0) {
            subActive[idx] = false;
            continue;
          }
          int f0 = fi > 0 ? idx - 1 : idx;
          int f2 = fi < nFreq - 1 ? idx + 1 : idx;
          double cRe = subCrRe[f0] + subCrRe[idx] + subCrRe[f2];
          if (diffuseCast && k <= antiPhaseCut && cRe < 0.0) {
            subActive[idx] = false;
            continue;
          }
          double cIm = subCrIm[f0] + subCrIm[idx] + subCrIm[f2];
          double bL = subEL[f0] + subEL[idx] + subEL[f2];
          double bR = subER[f0] + subER[idx] + subER[f2];
          double cMagSq = cRe * cRe + cIm * cIm;
          double prod = bL * bR;
          if (cMagSq < 0.4356 * prod) {
            subActive[idx] = false;
            continue;
          }
          double coh = Math.Sqrt(cMagSq) / (Math.Sqrt(prod) + 1e-12);
          bool upperRescue = centeredBassFlood && fi >= qLen && eTot >= upperRescueFloor && coh >= 0.74;
          bool normalAct = (eTot >= eFloor && coh >= 0.66) || upperRescue;
          bool flankCand = globalSelfFire && !normalAct && coh >= 0.90;
          if (!normalAct && !flankCand) {
            subActive[idx] = false;
            continue;
          }
          double al = Math.Sqrt(subEL[idx]);
          double ar = Math.Sqrt(subER[idx]);
          double rawPan = (ar - al) / (ar + al + 1e-12);
          double u = DspMath.Clamp(DspMath.Atanh(rawPan) / alphaF[k], -1.0, 1.0);
          subUTf[idx] = u;
          bool act = normalAct || (flankCand && Math.Abs(u) >= 0.25);
          subActive[idx] = act;
          if (act) {
            double w = Math.Pow(eTot, 0.60) * coh * coh * wf;
            int bi = (int)Math.Round((u + 1.0) * 0.5 * (NBins - 1));
            if (bi < 0) bi = 0; else if (bi >= NBins) bi = NBins - 1;
            histSub[hRow + bi] += w;
            histRaw[bi] += w;
          }
        }
      }

      double totalHistE = 0, centerHistE = 0;
      for (int b = 0; b < NBins; b++) {
        totalHistE += histRaw[b];
        if (Math.Abs(gridU[b]) < CenterLimit) centerHistE += histRaw[b];
      }
      maskCenter = centerHistE > 0.45 * totalHistE || globalSelfFire;
      lastMaskCenter = maskCenter;
      minPeakH = 0;
      lastMaxPeakU = 0.0;
      lastOppMinPeakH = 0.0;
      if (totalHistE <= 1e-12) return false;
      if (maskCenter) {
        for (int b = 0; b < NBins; b++) latOnly[b] = Math.Abs(gridU[b]) >= CenterLimit ? histRaw[b] : 0.0;
      }
      Convolve9(maskCenter ? latOnly : histRaw, histEval);
      double maxPeak = 0;
      int maxPeakBin = NBins / 2;
      for (int b = 0; b < NBins; b++) {
        if (histEval[b] > maxPeak) { maxPeak = histEval[b]; maxPeakBin = b; }
      }
      if (maxPeak <= 1e-12) return false;
      lastMaxPeakU = gridU[maxPeakBin];
      if (maskCenter) {
        double required = globalSelfFire ? 0.005 : 0.012;
        if (globalSelfFire && !diffuseFire && avail > ReferenceSamples)
          required *= Math.Max(0.65, (double)ReferenceSamples / avail);
        minPeakH = Math.Max(required * totalHistE, 0.18 * maxPeak);
      } else minPeakH = 0.16 * maxPeak;
      // Opposite-side secondary transients (-6..-10 dB quieter than dominant source) have zero side-lobe
      // risk from the dominant peak, so allow a cleaner opposite-hemisphere detection floor.
      lastOppMinPeakH = (globalSelfFire || diffuseFire || diffuseCast)
        ? minPeakH
        : Math.Max(0.009 * totalHistE, 0.075 * maxPeak);
      return true;
    }

    void FindPeaks(long nowMs, int nSub, double sumEnergyAll, double sumLeft,
                   double minPeakH, double upper, bool globalSelfFire, bool diffuseFire) {
      candidates.Clear();
      merged.Clear();
      peakCount = 0;
      double dominant = 0;
      if (!diffuseFire && nowMs > lastProtectedMs && nowMs - lastProtectedMs <= 200)
        dominant = DspMath.Pan(Math.Sqrt(sumLeft), Math.Sqrt(Math.Max(0, sumEnergyAll - sumLeft)));

      int qLenPeak = Math.Max(1, nFreq / 4);
      int phLo = Math.Max(0, (int)Math.Ceiling(1500.0 * Fft512.N / sr) - binLo);
      int phHi = Math.Min(nFreq - 1, (int)Math.Floor(6000.0 * Fft512.N / sr) - binLo);
      for (int b = 0; b < NBins; b++) {
        if (Math.Abs(gridU[b]) < CenterLimit) continue;
        int lo = Math.Max(0, b - 4), hi = Math.Min(NBins - 1, b + 4);
        double localMax = 0;
        for (int j = lo; j <= hi; j++) if (histEval[j] > localMax) localMax = histEval[j];
        double reqH = (Math.Abs(lastMaxPeakU) >= CenterLimit && gridU[b] * lastMaxPeakU < 0.0)
          ? lastOppMinPeakH : minPeakH;
        if (histEval[b] >= localMax && histEval[b] >= reqH) {
          double uEst = gridU[b];
          if (b > 0 && b < NBins - 1) {
            double y0 = histEval[b - 1], y1 = histEval[b], y2 = histEval[b + 1];
            double dp = y0 - 2.0 * y1 + y2;
            if (dp < -1e-12) uEst += DspMath.Clamp(0.5 * (y0 - y2) / dp, -0.5, 0.5) * (2.0 / (NBins - 1));
          }
          if (diffuseFire && !IndependentFlank(uEst, nSub, upper)) continue;
          if (Math.Abs(dominant) > 0.25 && uEst * dominant < 0) {
            bool ongoing = false;
            for (int t = 0; t < tracks.Length; t++) {
              LiveTrack tr = tracks[t];
              if (tr.Active && nowMs - tr.LastSeenMs <= 85 && Math.Abs(tr.U - uEst) < 0.20) { ongoing = true; break; }
            }
            if (!ongoing && !IndependentFlank(uEst, nSub, 0)) continue;
          }
          int eLo = Math.Max(0, b - 2), eHi = Math.Min(NBins - 1, b + 2);
          for (int m = 0; m < nSub; m++) {
            int hRow = m * NBins;
            double s = 0;
            for (int j = eLo; j <= eHi; j++) s += histSub[hRow + j];
            rawEnv[m] = s;
          }
          if (globalSelfFire && nSub >= 3) {
            int supported = 0;
            for (int m = 0; m < nSub; m++) if (rawEnv[m] > 0.0) supported++;
            if (supported < 2) continue;
          } else if (histEval[b] < minPeakH && nSub >= 3) {
            // Secondary opposite-side peak below normal minPeakH must persist across >=3 subframes (rejects 1-frame noise blips)
            int supported = 0;
            for (int m = 0; m < nSub; m++) if (rawEnv[m] > 0.0) supported++;
            if (supported < Math.Min(3, Math.Max(2, nSub / 2))) continue;
          }
          PeakCand peak = NextPeak(DspMath.Clamp(uEst, -1.0, 1.0), histEval[b], 0, 0, 0);
          peak.BandQ[0] = peak.BandQ[1] = peak.BandQ[2] = peak.BandQ[3] = 0.0;
          double phNum = 0.0, phDen = 0.0;
          for (int m = 0; m < nSub; m++) {
            int row = m * nFreq;
            for (int fi = 0; fi < nFreq; fi++) {
              int idx = row + fi;
              if (!subActive[idx] || Math.Abs(subUTf[idx] - peak.U) > 0.14) continue;
              double e = subEnergy[idx];
              peak.BandQ[Math.Min(3, fi / qLenPeak)] += e;
              if (fi >= phLo && fi <= phHi) {
                double prod = Math.Sqrt(subEL[idx] * subER[idx] + 1e-18);
                phNum += (subCrIm[idx] / prod) * e;
                phDen += e;
              }
            }
          }
          DspMath.NormalizeTimbre(peak.BandQ);
          peak.PhaseMid = phDen > 1e-12 ? phNum / phDen : 0.0;
          double envMax = 0, envSum = 0; int pkSub = 0;
          for (int m = 0; m < nSub; m++) {
            double v = 0.50 * rawEnv[m] + 0.25 * (m > 0 ? rawEnv[m - 1] : rawEnv[m]) + 0.25 * (m < nSub - 1 ? rawEnv[m + 1] : rawEnv[m]);
            peak.Env[m] = v; envSum += v;
            if (v > envMax) { envMax = v; pkSub = m; }
          }
          peak.Crest = envMax / Math.Max(1e-12, envSum / Math.Max(1, nSub));
          peak.PeakSub = pkSub;
          candidates.Add(peak);
        }
      }

      if (diffuseFire) ResolveRidges(nSub, sumEnergyAll, nowMs);
      candidates.Sort();
    }

    void MergePeaks(int nSub, double upper, bool diffuseFire) {
      for (int i = 0; i < candidates.Count; i++) {
        PeakCand c = candidates[i];
        if (diffuseFire && c.RidgePower == 0 && upper * c.U > 0) {
          bool used = false;
          for (int j = 0; j < merged.Count; j++) if (merged[j].U * c.U > 0) { used = true; break; }
          if (used && !IndependentFlank(c.U, nSub, 0)) continue;
        }
        bool didMerge = false;
        for (int j = 0; j < merged.Count; j++) {
          PeakCand m = merged[j];
          bool sameHemi = (c.U * m.U) > 0.0;
          double duAbs = Math.Abs(c.U - m.U);
          bool closeU = duAbs < 0.36;
          double dot = 0, n1 = 0, n2 = 0;
          for (int s = 0; s < nSub; s++) {
            dot += c.Env[s] * m.Env[s];
            n1 += c.Env[s] * c.Env[s];
            n2 += m.Env[s] * m.Env[s];
          }
          double cosSim = dot / Math.Max(1e-12, Math.Sqrt(n1 * n2));
          bool bothTransCoinc = (c.Crest >= 1.48 && m.Crest >= 1.48 && Math.Abs(c.PeakSub - m.PeakSub) <= 2);
          double crRatio = Math.Max(c.Crest, m.Crest) / Math.Max(1.0, Math.Min(c.Crest, m.Crest));
          bool distinctDyn = (crRatio >= 1.70) || (c.Crest >= 1.55 && m.Crest >= 1.55 && Math.Abs(c.PeakSub - m.PeakSub) >= 4);
          if (sameHemi && (closeU || (!distinctDyn && (cosSim >= 0.58 || bothTransCoinc)))) {
            double wTot = m.H + c.H;
            m.U = (m.U * m.H + c.U * c.H) / wTot;
            m.H = wTot;
            for (int s = 0; s < nSub; s++) m.Env[s] += c.Env[s];
            didMerge = true;
            break;
          }
        }
        if (!didMerge) merged.Add(c);
      }

      merged.Sort();
      if (merged.Count > StereoIpcProtocol.MaxTracks)
        merged.RemoveRange(StereoIpcProtocol.MaxTracks, merged.Count - StereoIpcProtocol.MaxTracks);
    }

    int BuildObservations(int nSub, double sumEnergyAll, double blockRmsPeak, bool maskCenter, bool globalSelfFire) {
      double maxMergedH = merged.Count > 0 ? merged[0].H : 1.0;
      int qLen = Math.Max(1, nFreq / 4);
      int nObs = 0;
      for (int ci = 0; ci < merged.Count; ci++) {
        PeakCand c = merged[ci];
        Array.Clear(bandEnergy, 0, bandEnergy.Length);
        double eSrc = 0;
        for (int m = 0; m < nSub; m++) {
          int row = m * nFreq;
          for (int fi = 0; fi < nFreq; fi++) {
            int idx = row + fi;
            if (!subActive[idx]) continue;
            double uVal = subUTf[idx];
            if (maskCenter && Math.Abs(uVal) < CenterLimit) continue;
            if (Math.Abs(uVal - c.U) <= 0.25) {
              double e = subEnergy[idx];
              eSrc += e;
              int qb = Math.Min(3, fi / qLen);
              bandEnergy[qb] += e;
            }
          }
        }
        double srcRms = blockRmsPeak * Math.Sqrt(eSrc / Math.Max(1e-12, sumEnergyAll));
        if (srcRms < 0.0026) continue;
        double eTotBands = bandEnergy[0] + bandEnergy[1] + bandEnergy[2] + bandEnergy[3];
        double hiMidFrac = eTotBands > 1e-12 ? (bandEnergy[1] + bandEnergy[2]) / eTotBands : 0.0;
        DspMath.NormalizeTimbre(bandEnergy);
        double relShare = DspMath.Clamp(c.H / Math.Max(1e-12, maxMergedH), 0.22, 1.0);
        double meterNorm = DspMath.Clamp((20.0 * Math.Log10(Math.Max(1e-5, srcRms)) + 52.0) / 46.0, 0.22, 1.0);
        double instStrength = DspMath.Clamp(meterNorm * Math.Pow(relShare, 0.45), 0.20, 1.0);
        bool isGunshot = !globalSelfFire && c.Crest >= 1.65 && srcRms >= 0.030 && hiMidFrac >= 0.40;
        int cueKind = isGunshot ? StereoIpcProtocol.CueGunshot
          : (c.Crest >= 1.45 ? StereoIpcProtocol.CueFootstep : StereoIpcProtocol.CueSustained);

        observations[nObs].RidgeBin = c.RidgeBin;
        observations[nObs].RequiredTrackId = c.ContinuationId;
        observations[nObs++].Signal = new TrackRecord {
          ULat = c.U, Strength = instStrength, Rms = srcRms, CueKind = cueKind,
          T0 = (float)bandEnergy[0], T1 = (float)bandEnergy[1],
          T2 = (float)bandEnergy[2], T3 = (float)bandEnergy[3]
        };
      }
      return nObs;
    }

    int UpdateTracks(long nowMs, int nObs, TrackRecord[] outTracks) {
      Array.Clear(trackMatched, 0, trackMatched.Length);
      for (int k = 0; k < StereoIpcProtocol.MaxTracks; k++)
        if (nowMs - tracks[k].LastSeenMs > TrackLifetimeMs) tracks[k].Active = false;

      bestTotal = double.PositiveInfinity;
      Assign(0, nObs, 0, 0);
      for (int i = 0; i < nObs; i++) {
        int slot = assignment[i];
        int requiredId = observations[i].RequiredTrackId;
        if (requiredId != 0 && (slot < 0 || tracks[slot].Id != requiredId)) assignment[i] = RejectedContinuation;
        else if (slot >= 0) trackMatched[slot] = true;
      }
      for (int i = 0; i < nObs; i++) {
        TrackRecord obs = observations[i].Signal;
        int slot = assignment[i];
        if (slot == RejectedContinuation) continue;
        bool fresh = slot == NewTrack;
        if (fresh) {
          for (int k = 0; k < StereoIpcProtocol.MaxTracks; k++) {
            if (trackMatched[k]) continue;
            if (!tracks[k].Active) { slot = k; break; }
            if (slot < 0 || tracks[k].Strength < tracks[slot].Strength) slot = k;
          }
          trackMatched[slot] = true;
        }
        LiveTrack tr = tracks[slot];
        if (fresh) {
          tr.RidgeBin = 0;
          tr.Active = true;
          tr.Id = nextTrackId++;
          if (nextTrackId > 1000000) nextTrackId = 1;
        }
        if (observations[i].RidgeBin > 0 && observations[i].RequiredTrackId == 0) {
          tr.RidgeBin = observations[i].RidgeBin; tr.LastStrongMs = nowMs;
        }
        tr.U = fresh ? obs.ULat : tr.U + 0.60 * (obs.ULat - tr.U);
        tr.Strength = fresh ? obs.Strength : DspMath.Clamp(Math.Max(obs.Strength, tr.Strength * 0.85 + obs.Strength * 0.35), 0, 1);
        tr.Rms = obs.Rms;
        tr.CueKind = obs.CueKind;
        float w = fresh ? 1f : 0.35f;
        tr.T0 += (obs.T0 - tr.T0) * w; tr.T1 += (obs.T1 - tr.T1) * w;
        tr.T2 += (obs.T2 - tr.T2) * w; tr.T3 += (obs.T3 - tr.T3) * w;
        tr.LastSeenMs = nowMs;
      }

      return DecayAndCollect(nowMs, outTracks, trackMatched);
    }

    int DecayAndCollect(long nowMs, TrackRecord[] outTracks, bool[] justUpdated) {
      int count = 0;
      for (int ti = 0; ti < StereoIpcProtocol.MaxTracks; ti++) {
        LiveTrack tr = tracks[ti];
        if (!tr.Active) continue;
        bool updated = justUpdated != null && justUpdated[ti];
        if (!updated) {
          tr.Strength *= 0.78;
          if (tr.Strength < 0.09 || nowMs - tr.LastSeenMs > TrackLifetimeMs) {
            tr.Active = false;
            tr.Strength = 0;
            continue;
          }
        }
        TrackRecord snap = new TrackRecord();
        snap.TrackId = tr.Id;
        snap.CueKind = tr.CueKind;
        snap.ULat = tr.U;
        snap.Strength = tr.Strength;
        snap.Rms = updated ? tr.Rms : 0.0;
        snap.T0 = tr.T0; snap.T1 = tr.T1; snap.T2 = tr.T2; snap.T3 = tr.T3;
        outTracks[count++] = snap;
      }
      for (int i = 0; i < count - 1; i++) {
        for (int j = i + 1; j < count; j++) {
          if (outTracks[j].Strength > outTracks[i].Strength) {
            TrackRecord tmp = outTracks[i]; outTracks[i] = outTracks[j]; outTracks[j] = tmp;
          }
        }
      }
      return count;
    }
  }
}
