using System;

namespace FairyStereo.Desktop.Dsp {
  internal static class DspMath {
    public static double Clamp(double v, double lo, double hi) {
      return v < lo ? lo : (v > hi ? hi : v);
    }

    public static double Pan(double l, double r) {
      return (r - l) / Math.Max(1e-9, r + l);
    }

    public static double Atanh(double x) {
      double c = Clamp(x, -0.95, 0.95);
      return 0.5 * Math.Log((1.0 + c) / (1.0 - c));
    }

    public static void NormalizeTimbre(double[] bands) {
      double mean = 0;
      for (int q = 0; q < bands.Length; q++) {
        bands[q] = Math.Log(bands[q] + 1e-9);
        mean += bands[q];
      }
      mean /= bands.Length;
      double norm = 0;
      for (int q = 0; q < bands.Length; q++) {
        bands[q] -= mean;
        norm += bands[q] * bands[q];
      }
      norm = Math.Sqrt(norm);
      if (norm > 1e-9) {
        double inv = 1.0 / norm;
        for (int q = 0; q < bands.Length; q++) bands[q] *= inv;
      }
    }
  }

  // Zero-allocation 512-point radix-2 FFT (packs L in re and R in im for simultaneous stereo STFT).
  internal static class Fft512 {
    public const int N = 512;
    static readonly int[] Rev = BuildRev();
    static readonly double[] CosT = BuildTw(true);
    static readonly double[] SinT = BuildTw(false);

    static int[] BuildRev() {
      int[] r = new int[N];
      for (int i = 0; i < N; i++) {
        int v = 0;
        for (int b = 0; b < 9; b++) if ((i & (1 << b)) != 0) v |= 1 << (8 - b);
        r[i] = v;
      }
      return r;
    }

    static double[] BuildTw(bool cos) {
      double[] t = new double[N / 2];
      for (int k = 0; k < N / 2; k++) {
        double a = -2.0 * Math.PI * k / N;
        t[k] = cos ? Math.Cos(a) : Math.Sin(a);
      }
      return t;
    }

    public static void Forward(double[] re, double[] im) {
      for (int i = 0; i < N; i++) {
        int j = Rev[i];
        if (j > i) {
          double tr = re[i]; re[i] = re[j]; re[j] = tr;
          double ti = im[i]; im[i] = im[j]; im[j] = ti;
        }
      }
      for (int len = 2; len <= N; len <<= 1) {
        int half = len >> 1;
        int step = N / len;
        for (int i = 0; i < N; i += len) {
          int tw = 0;
          for (int j = 0; j < half; j++) {
            double wr = CosT[tw], wi = SinT[tw];
            int a = i + j, b = a + half;
            double tr = wr * re[b] - wi * im[b];
            double ti = wr * im[b] + wi * re[b];
            re[b] = re[a] - tr; im[b] = im[a] - ti;
            re[a] += tr; im[a] += ti;
            tw += step;
          }
        }
      }
    }
  }

  // Linear phase, 31-tap half-band FIR (Kaiser beta=6.5, unity DC gain).
  // Both channels share phase and sample clock across packet boundaries.
  internal sealed class HalfRateDecimator {
    static readonly double[] Coeff = {
      -0.000199630808560093, 0.00137138170868761,
      -0.00443229081003294, 0.0108411482643543,
      -0.0228825682262348, 0.0452705091437853,
      -0.0940391890023160, 0.314086306580039
    };
    readonly double[] left = new double[32];
    readonly double[] right = new double[32];
    int position;

    public bool Push(ref double l, ref double r) {
      int p = position;
      left[p] = l;
      right[p] = r;
      position = (p + 1) & 31;
      if ((p & 1) == 0) return false;
      l = 0.499968666300555 * left[(p - 15) & 31];
      r = 0.499968666300555 * right[(p - 15) & 31];
      for (int k = 0; k < Coeff.Length; k++) {
        int a = (p - 2 * k) & 31, b = (p - 30 + 2 * k) & 31;
        l += Coeff[k] * (left[a] + left[b]);
        r += Coeff[k] * (right[a] + right[b]);
      }
      return true;
    }
  }

  // Lightweight 2nd-order Biquad IIR bandpass filter (Direct Form II Transposed).
  internal sealed class Biquad {
    readonly double b0, b1, b2, a1, a2;
    double z1, z2;

    public Biquad(double sampleRate, double centerHz, double q) {
      double sr = Math.Max(8000.0, sampleRate);
      double fc = Math.Max(20.0, Math.Min(sr * 0.45, centerHz));
      double w0 = 2.0 * Math.PI * fc / sr;
      double alpha = Math.Sin(w0) / (2.0 * Math.Max(0.1, q));
      double cosw = Math.Cos(w0);
      double a0 = 1.0 + alpha;
      b0 = alpha / a0;
      b1 = 0.0;
      b2 = -alpha / a0;
      a1 = (-2.0 * cosw) / a0;
      a2 = (1.0 - alpha) / a0;
    }

    public double Process(double x) {
      double y = b0 * x + z1;
      z1 = b1 * x - a1 * y + z2;
      z2 = b2 * x - a2 * y;
      return y;
    }
  }
}
