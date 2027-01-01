using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;
using FairyStereo.Ipc;

namespace FairyStereo.Desktop.Ipc {
  // Single-writer per slot seqlock bus:
  //   Slot 0 (FSL2): written exclusively by UWP UI (read here)
  //   Slot 1 (FST2): written exclusively by C# StereoCapture (includes native 5.1/7.1 FB + ProtocolVersion)
  //   Slot 2 (FSF2): written exclusively by Python Engine (never written by C#)
  //   Slot 3 (FSM3): written exclusively by C# StereoCapture
  //   Slot 4 (FSB4): written exclusively by Python Engine (never written by C#)
  internal sealed class SharedMemoryBus : IDisposable {
    FileStream fs;
    MemoryMappedFile mmf;
    MemoryMappedViewAccessor view;
    int seq;
    int multiSeq;

    readonly byte[] leaseBuf = new byte[StereoIpcProtocol.LeaseRegionSize];
    readonly byte[] telemBuf = new byte[StereoIpcProtocol.TelemetryRegionSize];
    readonly byte[] multiBuf = new byte[StereoIpcProtocol.MultiTrackRegionSize];
    readonly byte[] rateBuf = new byte[20];
    readonly byte[] splitHdrBuf = new byte[16];
    readonly byte[] multiSpHdrBuf = new byte[StereoIpcProtocol.MultiSpatialHeaderSize];
    readonly byte[] multiSpEntryHdrBuf = new byte[StereoIpcProtocol.MultiSpatialEntryHeaderSize];

    public string ShmPath { get; private set; }
    public bool Ready { get { return view != null; } }

    // The optional snapshot writer can outlive the main bus during a slow OS
    // write. Give it a read-only lease view and a separate seqlock buffer.
    SharedMemoryBus() { }

    internal SharedMemoryBus OpenLeaseReader() {
      if (mmf == null) return null;
      try {
        return new SharedMemoryBus {
          view = mmf.CreateViewAccessor(StereoIpcProtocol.LeaseOffset,
            StereoIpcProtocol.LeaseRegionSize, MemoryMappedFileAccess.Read)
        };
      } catch (IOException) {
        return null;
      } catch (UnauthorizedAccessException) {
        return null;
      }
    }

    public SharedMemoryBus(string dir) {
      ShmPath = Path.Combine(dir, StereoIpcProtocol.ShmFileName);
      try {
        fs = new FileStream(ShmPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < StereoIpcProtocol.ShmSize) fs.SetLength(StereoIpcProtocol.ShmSize);
        mmf = MemoryMappedFile.CreateFromFile(fs, null, StereoIpcProtocol.ShmSize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false);
        view = mmf.CreateViewAccessor(0, StereoIpcProtocol.ShmSize, MemoryMappedFileAccess.ReadWrite);
      } catch (Exception) {
        Dispose();
      }
    }

    public bool TryReadLease(out string token, out long leaseUtcMs, out bool activeFlag, out bool fbEnabled) {
      bool observed;
      return TryReadLease(out token, out leaseUtcMs, out activeFlag, out fbEnabled, out observed);
    }

    // A nonzero sequence is evidence of a writer, even if no attempt obtains
    // a complete lease. An untouched mapping still supports file-only clients.
    internal bool TryReadLease(out string token, out long leaseUtcMs, out bool activeFlag, out bool fbEnabled, out bool observed) {
      observed = false;
      token = null; leaseUtcMs = 0; activeFlag = false; fbEnabled = false;
      if (view == null) return false;
      for (int tries = 0; tries < 4; tries++) {
        int s1 = view.ReadInt32(StereoIpcProtocol.LeaseOffset + 4);
        Thread.MemoryBarrier();
        if (s1 != 0) observed = true;
        if (s1 <= 0) continue;
        if ((s1 & 1) != 0) {
          if (tries == 2) Thread.Sleep(1);
          continue;
        }
        view.ReadArray(StereoIpcProtocol.LeaseOffset, leaseBuf, 0, StereoIpcProtocol.LeaseRegionSize);
        Thread.MemoryBarrier();
        int s2 = view.ReadInt32(StereoIpcProtocol.LeaseOffset + 4);
        if (s1 == s2) {
          if (StereoIpcProtocol.ReadInt32(leaseBuf, 0) != StereoIpcProtocol.MagicLease) return false;
          leaseUtcMs = StereoIpcProtocol.ReadInt64(leaseBuf, 8);
          activeFlag = StereoIpcProtocol.ReadInt32(leaseBuf, 16) != 0;
          token = StereoIpcProtocol.DecodeToken(leaseBuf, 20);
          fbEnabled = StereoIpcProtocol.ReadInt32(leaseBuf, 52) != 0;
          return true;
        }
      }
      return false;
    }

    public void WriteTelemetry(string token, long utcMs, int stateCode, int flags,
      double l, double r, double panDir, double panCore, double corePeak, double lowPeak,
      int nativeFbCode, double nativeFbAngle, double nativeFbConf) {
      if (view == null) return;
      try {
        StereoIpcProtocol.WriteInt64(telemBuf, 8, utcMs);
        StereoIpcProtocol.WriteInt32(telemBuf, 16, stateCode);
        StereoIpcProtocol.WriteInt32(telemBuf, 20, flags);
        StereoIpcProtocol.WriteDouble(telemBuf, 24, l);
        StereoIpcProtocol.WriteDouble(telemBuf, 32, r);
        StereoIpcProtocol.WriteDouble(telemBuf, 40, panDir);
        StereoIpcProtocol.WriteDouble(telemBuf, 48, panCore);
        StereoIpcProtocol.WriteDouble(telemBuf, 56, corePeak);
        StereoIpcProtocol.WriteDouble(telemBuf, 64, lowPeak);
        StereoIpcProtocol.EncodeToken(token, telemBuf, 72);
        StereoIpcProtocol.WriteInt32(telemBuf, 104, nativeFbCode);
        StereoIpcProtocol.WriteInt32(telemBuf, 108, StereoIpcProtocol.ProtocolVersion);
        StereoIpcProtocol.WriteDouble(telemBuf, 112, nativeFbAngle);
        StereoIpcProtocol.WriteDouble(telemBuf, 120, nativeFbConf);

        seq += 1; if ((seq & 1) == 0) seq += 1;
        view.Write(StereoIpcProtocol.TelemetryOffset, StereoIpcProtocol.MagicTelem);
        view.Write(StereoIpcProtocol.TelemetryOffset + 4, seq);
        Thread.MemoryBarrier();
        view.WriteArray(StereoIpcProtocol.TelemetryOffset + 8, telemBuf, 8, StereoIpcProtocol.TelemetryRegionSize - 8);
        Thread.MemoryBarrier();
        seq += 1;
        view.Write(StereoIpcProtocol.TelemetryOffset + 4, seq);
      } catch (Exception) { }
    }

    public void WriteMultiTrackTelemetry(string token, long utcMs, int count, bool selfFire,
      TrackRecord[] tracks, float[] centerProbe, int analysisRate, bool writeSpatial) {
      if (view == null) return;
      try {
        int safeCount = Math.Max(0, Math.Min(StereoIpcProtocol.MaxTracks, count));
        Array.Clear(multiBuf, 8, StereoIpcProtocol.MultiTrackRegionSize - 8);
        StereoIpcProtocol.WriteInt64(multiBuf, 8, utcMs);
        StereoIpcProtocol.WriteInt32(multiBuf, 16, safeCount);
        StereoIpcProtocol.WriteInt32(multiBuf, 20, selfFire ? 1 : 0);
        StereoIpcProtocol.EncodeToken(token, multiBuf, 24);

        int owner = 0;
        int liveCount = 0;
        bool hasLive = false;
        float[] spatialSrc = null;
        float[] splitSrc = null;

        for (int i = 0; i < safeCount; i++) {
          int off = 56 + i * 48;
          TrackRecord t = tracks[i];
          StereoIpcProtocol.WriteInt32(multiBuf, off, t.TrackId);
          StereoIpcProtocol.WriteInt32(multiBuf, off + 4, t.CueKind);
          StereoIpcProtocol.WriteDouble(multiBuf, off + 8, t.ULat);
          StereoIpcProtocol.WriteDouble(multiBuf, off + 16, t.Strength);
          StereoIpcProtocol.WriteDouble(multiBuf, off + 24, t.Rms);
          StereoIpcProtocol.WriteSingle(multiBuf, off + 32, t.T0);
          StereoIpcProtocol.WriteSingle(multiBuf, off + 36, t.T1);
          StereoIpcProtocol.WriteSingle(multiBuf, off + 40, t.T2);
          StereoIpcProtocol.WriteSingle(multiBuf, off + 44, t.T3);
          if (t.Rms > 0) { hasLive = true; liveCount++; }
        }
        if (writeSpatial && !selfFire && liveCount >= 1) {
          for (int i = 0; i < safeCount; i++) {
            TrackRecord t = tracks[i];
            if (t.Rms > 0 && t.Spatial != null && (liveCount == 1 || (t.Split != null && t.Split.Length == StereoIpcProtocol.SplitFloats))) {
              owner = t.TrackId;
              spatialSrc = t.Spatial;
              if (t.Split != null && t.Split.Length == StereoIpcProtocol.SplitFloats) splitSrc = t.Split;
              break;
            }
          }
        }

        bool probe = writeSpatial && !selfFire && !hasLive && centerProbe != null && centerProbe.Length == StereoIpcProtocol.SpatialFloats;
        StereoIpcProtocol.WriteInt32(multiBuf, 248, owner);
        StereoIpcProtocol.WriteInt32(multiBuf, 252, probe ? StereoIpcProtocol.CenterProbeMagic : StereoIpcProtocol.SpatialMagic);

        multiSeq += 1; if ((multiSeq & 1) == 0) multiSeq += 1;
        view.Write(StereoIpcProtocol.MultiTrackOffset, StereoIpcProtocol.MagicMulti);
        view.Write(StereoIpcProtocol.MultiTrackOffset + 4, multiSeq);
        Thread.MemoryBarrier();

        view.WriteArray(StereoIpcProtocol.MultiTrackOffset + 8, multiBuf, 8, StereoIpcProtocol.MultiTrackRegionSize - 8);
        if (writeSpatial) {
          view.Write(StereoIpcProtocol.SplitOffset, 0);
          if (spatialSrc != null) {
            view.WriteArray(StereoIpcProtocol.SpatialOffset, spatialSrc, 0, StereoIpcProtocol.SpatialFloats);
            if (splitSrc != null) {
              StereoIpcProtocol.WriteInt32(splitHdrBuf, 0, StereoIpcProtocol.SplitMagic);
              StereoIpcProtocol.WriteInt32(splitHdrBuf, 4, owner);
              StereoIpcProtocol.WriteInt64(splitHdrBuf, 8, utcMs);
              view.WriteArray(StereoIpcProtocol.SplitOffset, splitHdrBuf, 0, 16);
              view.WriteArray(StereoIpcProtocol.SplitOffset + 16, splitSrc, 0, splitSrc.Length);
            }
          } else if (probe) {
            view.WriteArray(StereoIpcProtocol.SpatialOffset, centerProbe, 0, StereoIpcProtocol.SpatialFloats);
          }

          if ((owner > 0 || probe) && analysisRate > 0) {
            StereoIpcProtocol.WriteInt32(rateBuf, 0, StereoIpcProtocol.RateMagic);
            StereoIpcProtocol.WriteInt32(rateBuf, 4, analysisRate);
            StereoIpcProtocol.WriteInt64(rateBuf, 8, utcMs);
            StereoIpcProtocol.WriteInt32(rateBuf, 16, owner);
            view.WriteArray(StereoIpcProtocol.RateOffset, rateBuf, 0, 20);
          } else {
            view.Write(StereoIpcProtocol.RateOffset, 0);
          }

          // Multi-track DUET-masked 28-band spatial extension (3072..4951)
          int multiWritten = 0;
          if (!selfFire && hasLive) {
            for (int i = 0; i < safeCount; i++) {
              TrackRecord t = tracks[i];
              if (t.Rms <= 0 || t.Spatial == null || t.Spatial.Length != StereoIpcProtocol.SpatialFloats) continue;
              int eOff = StereoIpcProtocol.MultiSpatialOffset + StereoIpcProtocol.MultiSpatialHeaderSize + multiWritten * StereoIpcProtocol.MultiSpatialEntrySize;
              StereoIpcProtocol.WriteInt32(multiSpEntryHdrBuf, 0, t.TrackId);
              StereoIpcProtocol.WriteSingle(multiSpEntryHdrBuf, 4, t.Purity > 0 ? t.Purity : 1.0f);
              StereoIpcProtocol.WriteInt32(multiSpEntryHdrBuf, 8, t.CueKind);
              StereoIpcProtocol.WriteInt32(multiSpEntryHdrBuf, 12, 0);
              view.WriteArray(eOff, multiSpEntryHdrBuf, 0, StereoIpcProtocol.MultiSpatialEntryHeaderSize);
              view.WriteArray(eOff + StereoIpcProtocol.MultiSpatialEntryHeaderSize, t.Spatial, 0, StereoIpcProtocol.SpatialFloats);
              multiWritten++;
            }
          }
          if (multiWritten > 0) {
            StereoIpcProtocol.WriteInt32(multiSpHdrBuf, 0, StereoIpcProtocol.MultiSpatialMagic);
            StereoIpcProtocol.WriteInt32(multiSpHdrBuf, 4, multiWritten);
            StereoIpcProtocol.WriteInt64(multiSpHdrBuf, 8, utcMs);
            StereoIpcProtocol.WriteInt32(multiSpHdrBuf, 16, analysisRate > 0 ? analysisRate : 48000);
            StereoIpcProtocol.WriteInt32(multiSpHdrBuf, 20, 0);
            view.WriteArray(StereoIpcProtocol.MultiSpatialOffset, multiSpHdrBuf, 0, StereoIpcProtocol.MultiSpatialHeaderSize);
          } else {
            view.Write(StereoIpcProtocol.MultiSpatialOffset, 0);
          }
        } else {
          view.Write(StereoIpcProtocol.MultiSpatialOffset, 0);
        }

        Thread.MemoryBarrier();
        multiSeq += 1;
        view.Write(StereoIpcProtocol.MultiTrackOffset + 4, multiSeq);
      } catch (Exception) { }
    }

    public void WriteLeaseForTest(string token, long leaseUtcMs, bool active, bool fbEnabled) {
      if (view == null) return;
      Array.Clear(leaseBuf, 0, leaseBuf.Length);
      StereoIpcProtocol.WriteInt64(leaseBuf, 8, leaseUtcMs);
      StereoIpcProtocol.WriteInt32(leaseBuf, 16, active ? 1 : 0);
      StereoIpcProtocol.EncodeToken(token, leaseBuf, 20);
      StereoIpcProtocol.WriteInt32(leaseBuf, 52, (active && fbEnabled) ? 1 : 0);
      StereoIpcProtocol.WriteInt32(leaseBuf, 56, StereoIpcProtocol.ProtocolVersion);
      view.Write(StereoIpcProtocol.LeaseOffset, StereoIpcProtocol.MagicLease);
      view.Write(StereoIpcProtocol.LeaseOffset + 4, 1);
      Thread.MemoryBarrier();
      view.WriteArray(StereoIpcProtocol.LeaseOffset + 8, leaseBuf, 8, 52);
      Thread.MemoryBarrier();
      view.Write(StereoIpcProtocol.LeaseOffset + 4, 2);
    }

    public bool TryReadTelemetryForTest(out int stateCode, out int flags, out double panDir, out string token,
      out int protoVer, out int nativeFbCode, out double nativeFbAngle) {
      stateCode = 0; flags = 0; panDir = 0; token = "";
      protoVer = 0; nativeFbCode = 0; nativeFbAngle = 0;
      if (view == null) return false;
      int magic = view.ReadInt32(StereoIpcProtocol.TelemetryOffset);
      int s1 = view.ReadInt32(StereoIpcProtocol.TelemetryOffset + 4);
      Thread.MemoryBarrier();
      if (magic != StereoIpcProtocol.MagicTelem || (s1 & 1) != 0 || s1 <= 0) return false;
      view.ReadArray(StereoIpcProtocol.TelemetryOffset, telemBuf, 0, StereoIpcProtocol.TelemetryRegionSize);
      Thread.MemoryBarrier();
      if (s1 != view.ReadInt32(StereoIpcProtocol.TelemetryOffset + 4)) return false;
      stateCode = StereoIpcProtocol.ReadInt32(telemBuf, 16);
      flags = StereoIpcProtocol.ReadInt32(telemBuf, 20);
      panDir = StereoIpcProtocol.ReadDouble(telemBuf, 40);
      token = StereoIpcProtocol.DecodeToken(telemBuf, 72);
      nativeFbCode = StereoIpcProtocol.ReadInt32(telemBuf, 104);
      protoVer = StereoIpcProtocol.ReadInt32(telemBuf, 108);
      nativeFbAngle = StereoIpcProtocol.ReadDouble(telemBuf, 112);
      return true;
    }

    public bool TryReadMultiTrackForTest(out int count, TrackRecord[] dst) {
      count = 0;
      if (view == null) return false;
      int magic = view.ReadInt32(StereoIpcProtocol.MultiTrackOffset);
      int s1 = view.ReadInt32(StereoIpcProtocol.MultiTrackOffset + 4);
      Thread.MemoryBarrier();
      if (magic != StereoIpcProtocol.MagicMulti || (s1 & 1) != 0 || s1 <= 0) return false;
      view.ReadArray(StereoIpcProtocol.MultiTrackOffset, multiBuf, 0, StereoIpcProtocol.MultiTrackRegionSize);
      Thread.MemoryBarrier();
      if (s1 != view.ReadInt32(StereoIpcProtocol.MultiTrackOffset + 4)) return false;
      count = StereoIpcProtocol.ReadInt32(multiBuf, 16);
      int safe = Math.Min(StereoIpcProtocol.MaxTracks, Math.Max(0, count));
      for (int i = 0; i < safe; i++) {
        int off = 56 + i * 48;
        dst[i].TrackId = StereoIpcProtocol.ReadInt32(multiBuf, off);
        dst[i].CueKind = StereoIpcProtocol.ReadInt32(multiBuf, off + 4);
        dst[i].ULat = StereoIpcProtocol.ReadDouble(multiBuf, off + 8);
        dst[i].Strength = StereoIpcProtocol.ReadDouble(multiBuf, off + 16);
        dst[i].Rms = StereoIpcProtocol.ReadDouble(multiBuf, off + 24);
      }
      return true;
    }

    public void Dispose() {
      try { if (view != null) view.Dispose(); } catch (Exception) { }
      try { if (mmf != null) mmf.Dispose(); } catch (Exception) { }
      try { if (fs != null) fs.Dispose(); } catch (Exception) { }
      view = null; mmf = null; fs = null;
    }
  }
}
