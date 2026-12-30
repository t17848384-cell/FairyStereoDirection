using System;
using FairyStereo.Desktop.Com;

namespace FairyStereo.Desktop.Dsp {
  // Native 360-degree Gerzon energy-vector bearing estimator for discrete 4.0 / 5.1 (0x3F & 0x60F) / 7.1 endpoints.
  // Uses true energy weighting (Gerzon rE = |sum(E_i * u_i)| / sum(E_i)) and strict anti-upmix & anti-reverb gates.
  internal sealed class SurroundDirectionEstimator {
    readonly AudioFormatSpec fmt;
    readonly double[] chEnergy;
    double crossFLBL, crossFRBR;
    long confirmedUntilMs = -1;

    public bool Enabled { get { return fmt != null && fmt.HasDiscreteRear; } }

    public SurroundDirectionEstimator(AudioFormatSpec format) {
      fmt = format;
      chEnergy = new double[format != null ? format.Channels : 2];
    }

    public void ResetBlock() {
      Array.Clear(chEnergy, 0, chEnergy.Length);
      crossFLBL = 0.0;
      crossFRBR = 0.0;
    }

    public void PushFrame(double[] samples) {
      int n = chEnergy.Length;
      for (int c = 0; c < n; c++) {
        double s = samples[c];
        chEnergy[c] += s * s;
      }
      int fl = fmt.IdxFL, fr = fmt.IdxFR, bl = fmt.IdxBL, br = fmt.IdxBR;
      if (fl >= 0 && bl >= 0) crossFLBL += samples[fl] * samples[bl];
      if (fr >= 0 && br >= 0) crossFRBR += samples[fr] * samples[br];
    }

    public void ComputeBlock(long nowMs, long frameCount, bool selfFire, int duetsTrackCount,
      out bool discreteConfirmed, out int fbCode, out double confidence, out double angleDeg) {
      fbCode = 0;
      confidence = 0.0;
      angleDeg = 0.0;
      if (!Enabled || frameCount <= 0) {
        discreteConfirmed = false;
        return;
      }

      double invN = 1.0 / frameCount;
      double eFront = 0.0, eRear = 0.0;
      double vx = 0.0, vy = 0.0, sumEnergy = 0.0, maxEnergy = 0.0;

      for (int c = 0; c < chEnergy.Length; c++) {
        if (!fmt.UseInVector[c]) continue;
        double e = chEnergy[c] * invN;
        if (e > maxEnergy) maxEnergy = e;
        if (fmt.IsFront[c]) eFront += e;
        if (fmt.IsRear[c]) eRear += e;
        // True Gerzon energy-vector weighting: E_i * unit_vector_i
        vx += e * fmt.SpeakerSin[c];
        vy += e * fmt.SpeakerCos[c];
        sumEnergy += e;
      }

      double rE = sumEnergy > 1e-12 ? (Math.Sqrt(vx * vx + vy * vy) / sumEnergy) : 0.0;

      double flE = fmt.IdxFL >= 0 ? chEnergy[fmt.IdxFL] * invN : 0.0;
      double frE = fmt.IdxFR >= 0 ? chEnergy[fmt.IdxFR] * invN : 0.0;
      double blE = fmt.IdxBL >= 0 ? chEnergy[fmt.IdxBL] * invN : 0.0;
      double brE = fmt.IdxBR >= 0 ? chEnergy[fmt.IdxBR] * invN : 0.0;
      double corrNum = Math.Abs(crossFLBL * invN) + Math.Abs(crossFRBR * invN);
      double corrDen = Math.Sqrt(flE * blE) + Math.Sqrt(frE * brE) + 1e-12;
      double corrFR = corrNum / corrDen;

      // Require real, uncorrelated, directional rear energy (rejects both stereo upmixers and diffuse room reverb).
      bool strongRear = eRear >= 0.006 * 0.006;
      bool distinctRear = strongRear && rE >= 0.55 && (corrFR < 0.80 || Math.Abs(eFront - eRear) > 0.45 * (eFront + eRear));
      if (distinctRear) {
        confirmedUntilMs = Math.Max(confirmedUntilMs, nowMs + 3000);
      }

      discreteConfirmed = nowMs <= confirmedUntilMs;
      // Do not blend multiple simultaneous directional sources into one fake average angle.
      if (!discreteConfirmed || selfFire || duetsTrackCount > 1 || maxEnergy < 0.0028 * 0.0028 || rE < 0.58) {
        return;
      }

      angleDeg = Math.Atan2(vx, vy) * (180.0 / Math.PI);
      double absA = Math.Abs(angleDeg);
      if (absA <= 80.0) {
        fbCode = 1;
        confidence = DspMath.Clamp((rE - 0.45) / 0.50, 0.35, 1.0);
      } else if (absA >= 100.0) {
        fbCode = 2;
        confidence = DspMath.Clamp((rE - 0.45) / 0.50, 0.35, 1.0);
      }
    }
  }
}
