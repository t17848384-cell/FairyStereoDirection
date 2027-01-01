using System;
using System.Text;

namespace FairyStereo.Ipc {
#pragma warning disable 0649
  internal struct TrackRecord {
    public int TrackId;
    public int CueKind; // 0 = footstep/transient, 1 = sustained, 2 = gunshot
    public double ULat;
    public double Strength;
    public double Rms;
    public float T0, T1, T2, T3;
    public float Purity;    // [0..1] DUET TF-mask separation purity (1.0 when isolated)
    public float[] Spatial; // Optional 28 x 4 float spectrum (borrowed)
    public float[] Split;   // Optional 2 x 28 x 4 float split spectra (borrowed)
  }

  internal struct TrackFbRecord {
    public bool Acoustic;
    public bool Pulse;
    public bool MultiSafe;  // True when resolved via per-track masked binaural / circular Bayesian filter
    public long AudioMs;
    public int TrackId;
    public int FbCode; // 0 = unknown, 1 = front, 2 = back
    public double Confidence;
    public double AlphaRelDeg;
    public double SpreadDeg; // Angular uncertainty sigma (degrees); 0 = sharp anchor
  }
#pragma warning restore 0649

  // Single source of truth for the 8192-byte stereo-shm.bin seqlock layout,
  // shared by both the UWP widget (StereoPage) and the desktop capture worker.
  internal static class StereoIpcProtocol {
    public const int ProtocolVersion = 5;
    // Enable the decoupled read-only Python 360° minimap + binaural/Bayesian engine for stereo headphones.
    public static readonly bool DesktopTrackingEnabled = true;

    public const int CueFootstep = 0;
    public const int CueSustained = 1;
    public const int CueGunshot = 2;

    public const string LeaseFileName = "stereo-lease.txt";
    public const string ProofPrefix = "v2:";
    public static string LeaseProof(string token) {
      Guid id;
      if (!Guid.TryParseExact(token, "N", out id)) throw new ArgumentException("token");
      return "stereo-live-" + id.ToString("N") + ".lock";
    }
    public const string LevelsFileName = "stereo-levels.txt";
    // Only a validated lease GUID may form a per-session path.
    public static string StartupFile(string token) {
      Guid id;
      return Guid.TryParseExact(token, "N", out id) ? "stereo-start-" + id.ToString("N") + ".txt" : null;
    }
    public const string ShmFileName = "stereo-shm.bin";

    public const int ShmSize = 8192;
    public const int MaxTracks = 4;
    public const int TokenBytes = 32;

    // Slot 0: Lease (0..255)
    public const int LeaseOffset = 0;
    public const int LeaseRegionSize = 64;
    public const int MagicLease = 0x46534C32; // "FSL2"

    // Slot 1: Wide / Multi-band Telemetry + Native Discrete Surround (256..511, exclusive C# writer)
    // Layout: 0..103 legacy telemetry + token; 104 NativeFbCode(i32); 108 ProtocolVersion(i32);
    //         112 NativeFbAngle(f64); 120 NativeFbConf(f64)
    public const int TelemetryOffset = 256;
    public const int TelemetryRegionSize = 128;
    public const int MagicTelem = 0x46535432; // "FST2"

    // Slot 2: Single-source Front/Back Telemetry (512..767)
    public const int FbOffset = 512;
    public const int FbRegionSize = 64;
    public const int MagicFb = 0x46534632; // "FSF2"

    // Slot 3: Multi-track Telemetry (768..1023)
    public const int MultiTrackOffset = 768;
    public const int MultiTrackRegionSize = 256;
    public const int MagicMulti = 0x46534D33; // "FSM3"

    // Slot 4: Per-track Front/Back Telemetry (1024..1279)
    // 0..31 header; 32..159 4x32B track records; 160..167 audioMs; 168..171 pulseMask;
    // 172..175 multiSafeMask; 176..207 4x8B spreadDeg (angular sigma)
    public const int MultiFbOffset = 1024;
    public const int MultiFbRegionSize = 208;
    public const int MagicMultiFb = 0x46534234; // "FSB4"

    // Slot 3 Seqlock-protected extensions (1280..4951)
    public const int SpatialBands = 28;
    public const int SpatialFloats = SpatialBands * 4;
    public const int SpatialOffset = 1280;
    public const int SpatialMagic = 0x46424131;     // "FBA1"
    public const int CenterProbeMagic = 0x46435031; // "FCP1"

    public const int SplitFloats = SpatialBands * 8;
    public const int SplitOffset = SpatialOffset + SpatialBands * 16; // 1728
    public const int SplitMagic = 0x46425332; // "FBS2"

    public const int RateOffset = SplitOffset + 16 + SpatialBands * 32; // 2640
    public const int RateMagic = 0x46535231; // "FSR1"

    // Per-track DUET-masked 28-band spatial extension (3072..4951, protected by Slot 3 seqlock)
    // Header 24B: magic(i32), count(i32), utcMs(i64), analysisRate(i32), reserved(i32)
    // Entry 464B x MaxTracks: trackId(i32), purity(f32), cueKind(i32), reserved(i32), float[112]
    public const int MultiSpatialOffset = 3072;
    public const int MultiSpatialMagic = 0x464D5334; // "FMS4"
    public const int MultiSpatialHeaderSize = 24;
    public const int MultiSpatialEntryHeaderSize = 16;
    public const int MultiSpatialEntrySize = MultiSpatialEntryHeaderSize + SpatialBands * 16; // 464

    // State codes
    public const int StateQuiet = 0;
    public const int StateLive = 1;
    public const int StateUnsupported = 2;
    public const int StateError = 3;
    public const int StateSwitching = 4;

    // Telemetry low-byte flags (bit 2 preserved for generic diffuse anti-phase cast; bit 3 for discrete 5.1/7.1)
    public const int FlagSelfFire = 1;
    public const int FlagHrtfCore = 2;
    public const int FlagDiffuseCast = 4;
    public const int FlagDiscreteSurround = 8;

    public static int StateToCode(string state) {
      if (state == "live") return StateLive;
      if (state == "unsupported") return StateUnsupported;
      if (state == "error") return StateError;
      if (state == "switching") return StateSwitching;
      return StateQuiet;
    }

    public static void EncodeToken(string token, byte[] dst, int offset) {
      for (int i = 0; i < TokenBytes; i++) dst[offset + i] = 0;
      if (string.IsNullOrEmpty(token)) return;
      int len = Math.Min(TokenBytes, token.Length);
      for (int i = 0; i < len; i++) {
        char c = token[i];
        dst[offset + i] = c < 128 ? (byte)c : (byte)'?';
      }
    }

    public static bool TokenEquals(byte[] buf, int offset, byte[] expected32) {
      if (expected32 == null || expected32.Length < TokenBytes) return false;
      for (int i = 0; i < TokenBytes; i++) {
        if (buf[offset + i] != expected32[i]) return false;
      }
      return true;
    }

    public static string DecodeToken(byte[] buf, int offset) {
      int end = TokenBytes;
      while (end > 0 && (buf[offset + end - 1] == 0 || buf[offset + end - 1] == (byte)' ')) end--;
      int start = 0;
      while (start < end && (buf[offset + start] == 0 || buf[offset + start] == (byte)' ')) start++;
      if (end <= start) return "";
      return Encoding.ASCII.GetString(buf, offset + start, end - start);
    }

    public static void WriteInt32(byte[] buf, int off, int v) {
      buf[off] = (byte)v;
      buf[off + 1] = (byte)(v >> 8);
      buf[off + 2] = (byte)(v >> 16);
      buf[off + 3] = (byte)(v >> 24);
    }

    public static void WriteInt64(byte[] buf, int off, long v) {
      ulong u = (ulong)v;
      buf[off] = (byte)u;
      buf[off + 1] = (byte)(u >> 8);
      buf[off + 2] = (byte)(u >> 16);
      buf[off + 3] = (byte)(u >> 24);
      buf[off + 4] = (byte)(u >> 32);
      buf[off + 5] = (byte)(u >> 40);
      buf[off + 6] = (byte)(u >> 48);
      buf[off + 7] = (byte)(u >> 56);
    }

    public static void WriteDouble(byte[] buf, int off, double v) {
      WriteInt64(buf, off, BitConverter.DoubleToInt64Bits(v));
    }

    public static void WriteSingle(byte[] buf, int off, float v) {
      byte[] raw = BitConverter.GetBytes(v);
      buf[off] = raw[0];
      buf[off + 1] = raw[1];
      buf[off + 2] = raw[2];
      buf[off + 3] = raw[3];
    }

    public static int ReadInt32(byte[] buf, int off) {
      return BitConverter.ToInt32(buf, off);
    }

    public static long ReadInt64(byte[] buf, int off) {
      return BitConverter.ToInt64(buf, off);
    }

    public static double ReadDouble(byte[] buf, int off) {
      return BitConverter.ToDouble(buf, off);
    }
  }
}
