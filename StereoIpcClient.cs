using System;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FairyStereo.Ipc;
using Windows.Storage;

namespace FairyStereoWidget {
  // Encapsulates zero-allocation SHM seqlock IPC, text fallback, and lightweight ring diagnostics.
  internal sealed class StereoIpcClient : IDisposable {
    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    FileStream shmFs;
    MemoryMappedFile shmMmf;
    MemoryMappedViewAccessor shmView;

    // Preallocated buffers eliminate 30 Hz byte[]/string heap churn.
    readonly byte[] leaseBuf = new byte[StereoIpcProtocol.LeaseRegionSize];
    readonly byte[] telemBuf = new byte[StereoIpcProtocol.TelemetryRegionSize];
    readonly byte[] fbBuf = new byte[StereoIpcProtocol.FbRegionSize];
    readonly byte[] multiBuf = new byte[StereoIpcProtocol.MultiTrackRegionSize];
    readonly byte[] multiFbBuf = new byte[StereoIpcProtocol.MultiFbRegionSize];
    readonly byte[] expectedTokBuf = new byte[StereoIpcProtocol.TokenBytes];
    string cachedToken = "";

    // In-memory ring diagnostic counters (zero disk writes unless explicitly exported).
    const int DiagRingCap = 256;
    readonly long[] tickGapsMs = new long[DiagRingCap];
    int tickGapCursor;
    int tickGapCount;
    long lastTickMs;

    public long ShmReads { get; private set; }
    public long ShmRetries { get; private set; }
    public long FileFallbacks { get; private set; }
    public long Exceptions { get; private set; }
    public string LastError { get; private set; } = "";
    public bool ShmReady { get { return shmView != null; } }

    // Ultra-fast 4-byte sequence peeks for VSync rendering gate (zero buffer copy or allocation).
    public int PeekTelemetrySeq() {
      if (shmView == null) return 0;
      try { return shmView.ReadInt32(StereoIpcProtocol.TelemetryOffset + 4); } catch (Exception) { return 0; }
    }

    public int PeekSingleFbSeq() {
      if (shmView == null) return 0;
      try { return shmView.ReadInt32(StereoIpcProtocol.FbOffset + 4); } catch (Exception) { return 0; }
    }

    public int PeekMultiFbSeq() {
      if (shmView == null) return 0;
      try { return shmView.ReadInt32(StereoIpcProtocol.MultiFbOffset + 4); } catch (Exception) { return 0; }
    }

    static StorageFolder State { get { return ApplicationData.Current.LocalFolder; } }
    public static long UtcNowMs() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }

    public void RecordTickGap(long nowMs) {
      if (lastTickMs > 0 && nowMs >= lastTickMs) {
        tickGapsMs[tickGapCursor] = nowMs - lastTickMs;
        tickGapCursor = (tickGapCursor + 1) % DiagRingCap;
        if (tickGapCount < DiagRingCap) tickGapCount++;
      }
      lastTickMs = nowMs;
    }

    public void RecordError(string where, Exception ex) {
      Exceptions++;
      LastError = where + ": " + (ex == null ? "unknown" : ex.GetType().Name);
    }

    public void ResetSessionStats() {
      InvalidateSnapshots();
      acceptedToken = startupToken = publicToken = null;
      tickGapCursor = 0;
      tickGapCount = 0;
      lastTickMs = 0;
      ShmReads = 0;
      ShmRetries = 0;
      FileFallbacks = 0;
      Exceptions = 0;
      LastError = "";
    }

    public string FormatDiagnosticSummary() {
      long maxGap = 0, sumGap = 0;
      for (int i = 0; i < tickGapCount; i++) {
        long g = tickGapsMs[i];
        if (g > maxGap) maxGap = g;
        sumGap += g;
      }
      double avgGap = tickGapCount > 0 ? (double)sumGap / tickGapCount : 0.0;
      return string.Format(
        Ci,
        "utc_ms={0}\nshm_ready={1}\nshm_reads={2}\nshm_retries={3}\nfile_fallbacks={4}\nexceptions={5}\nlast_error={6}\ntick_samples={7}\ntick_avg_ms={8:F1}\ntick_max_ms={9}\n",
        UtcNowMs(),
        shmView != null,
        ShmReads,
        ShmRetries,
        FileFallbacks,
        Exceptions,
        LastError,
        tickGapCount,
        avgGap,
        maxGap);
    }

    public async Task<string> ExportDiagnosticsAsync() {
      string summary = FormatDiagnosticSummary();
      var file = await State.CreateFileAsync("stereo-diag.txt", CreationCollisionOption.ReplaceExisting);
      await FileIO.WriteTextAsync(file, summary);
      return file.Path;
    }

    void EnsureCachedToken(string expectedToken) {
      if (string.Equals(cachedToken, expectedToken, StringComparison.Ordinal)) return;
      cachedToken = expectedToken ?? "";
      StereoIpcProtocol.EncodeToken(cachedToken, expectedTokBuf, 0);
    }

    bool EnsureShm() {
      if (shmView != null) return true;
      try {
        string path = Path.Combine(State.Path, StereoIpcProtocol.ShmFileName);
        shmFs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (shmFs.Length < StereoIpcProtocol.ShmSize) shmFs.SetLength(StereoIpcProtocol.ShmSize);
        shmMmf = MemoryMappedFile.CreateFromFile(shmFs, null, StereoIpcProtocol.ShmSize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false);
        shmView = shmMmf.CreateViewAccessor(0, StereoIpcProtocol.ShmSize, MemoryMappedFileAccess.ReadWrite);
        return true;
      } catch (Exception ex) {
        RecordError("EnsureShm", ex);
        CloseShm();
        return false;
      }
    }

    public void CloseShm() {
      InvalidateSnapshots();
      try { if (shmView != null) shmView.Dispose(); } catch (Exception) { }
      try { if (shmMmf != null) shmMmf.Dispose(); } catch (Exception) { }
      try { if (shmFs != null) shmFs.Dispose(); } catch (Exception) { }
      shmView = null; shmMmf = null; shmFs = null;
    }

    // Multiple pages can refer to the same files. Only an explicit start
    // may acquire ownership. Never queue Stop behind a storage operation.
    static readonly object leaseGate = new object();
    static readonly SemaphoreSlim leaseFiles = new SemaphoreSlim(1, 1);
    static volatile string owner;

    // Only the session which reached file I/O needs cleanup. Stop cancels
    // queued writers without waiting for a previous session's file operation.
    sealed class FileSession {
      readonly CancellationTokenSource waiting = new CancellationTokenSource();
      FileStream proof;
      public readonly string Token;
      public bool Published;
      public volatile bool Lost;
      public FileSession(string token) { Token = token; }
      public CancellationToken Cancel { get { return waiting.Token; } }
      public bool Open() {
        if (Cancel.IsCancellationRequested) return false;
        if (proof != null) return true;
        // A tagged lease is valid only while this exclusive handle exists.
        // Never hold a monitor over the operating system open.
        string path = Path.Combine(State.Path, StereoIpcProtocol.LeaseProof(Token));
        var f = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
          1, FileOptions.DeleteOnClose);
        lock (this) {
          if (!Cancel.IsCancellationRequested) { proof = f; return true; }
        }
        f.Dispose();
        return false;
      }
      public bool End() {
        waiting.Cancel();
        FileStream f;
        lock (this) { f = proof; proof = null; }
        if (f == null) return false;
        f.Dispose();
        return true;
      }
    }
    FileSession session;

    // Cooperative writer gate across UI processes. Keep the empty gate file:
    // deleting it during hand-off would allow two independent locks. The OS
    // releases the exclusive handle on close or process termination.
    static async Task<FileStream> EnterFilesAsync(CancellationToken cancel) {
      string path = Path.Combine(State.Path, "stereo-lease-io.lock");
      var clock = System.Diagnostics.Stopwatch.StartNew();
      while (true) {
        cancel.ThrowIfCancellationRequested();
        try {
          return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        } catch (IOException ex) {
          if ((ex.HResult & 0xffff) != 32 || clock.ElapsedMilliseconds >= 2000) throw;
        }
        await Task.Delay(15, cancel).ConfigureAwait(false);
      }
    }

    static bool Matches(string raw, string token) {
      string expected = StereoIpcProtocol.ProofPrefix + token;
      return raw == expected || raw == expected + " fb8";
    }
    public bool IsOwner(string activeToken) { return owner == activeToken; }

    // Only a new owner must serialize behind an outgoing writer. Stop and
    // polling must be able to leave as soon as another page owns the lease.
    static bool EnterLease(string activeToken, bool begin) {
      if (begin) { Monitor.Enter(leaseGate); return true; }
      while (owner == activeToken) {
        if (Monitor.TryEnter(leaseGate, 1)) return true;
      }
      return false;
    }

    public bool CurrentLease(string activeToken) {
      if (!EnterLease(activeToken, false)) return false;
      try {
        if (!IsOwner(activeToken) || (session != null && session.Lost)) return false;
        if (shmView == null) return true;
        try { return OwnedMapping(activeToken); }
        catch (Exception ex) { RecordError("LeaseOwner", ex); return false; }
      } finally { Monitor.Exit(leaseGate); }
    }

    bool OwnedMapping(string activeToken) {
      EnsureCachedToken(activeToken);
      for (int i = 0; i < 4; i++) {
        int seq = shmView.ReadInt32(StereoIpcProtocol.LeaseOffset + 4);
        if (seq == 0) return true;
        if ((seq & 1) != 0) continue;
        Interlocked.MemoryBarrier();
        shmView.ReadArray(StereoIpcProtocol.LeaseOffset, leaseBuf, 0, leaseBuf.Length);
        Interlocked.MemoryBarrier();
        if (seq != shmView.ReadInt32(StereoIpcProtocol.LeaseOffset + 4)) continue;
        return StereoIpcProtocol.ReadInt32(leaseBuf, 0) == StereoIpcProtocol.MagicLease
          && StereoIpcProtocol.TokenEquals(leaseBuf, 20, expectedTokBuf)
          && StereoIpcProtocol.ReadInt32(leaseBuf, 16) == 1;
      }
      return false;
    }

    public bool WriteShmLease(string activeToken, bool isActive, bool fbEnabled, bool begin = false) {
      if (!EnterLease(activeToken, begin)) return false;
      try {
        // Retrying a busy start must not reclaim a newer local session.
        if (begin && (session == null || session.Token != activeToken)) {
          owner = activeToken;
          session = new FileSession(activeToken);
        }
        if (!IsOwner(activeToken)) return false;
        if (!isActive) owner = null;
        if (!isActive && shmView == null) return true;
        if (!EnsureShm()) return true;
        try {
          // The monitor covers pages in this process only. Cooperating
          // writers lock one byte of the backing file across check + commit.
          // Mapped readers still use the seqlock. Never wait here on Stop.
          try { shmFs.Lock(StereoIpcProtocol.LeaseOffset, 1); }
          catch (IOException ex) when ((ex.HResult & 0xffff) == 33) { return false; }
          try {
            if (!begin && !OwnedMapping(activeToken)) return false;
            CommitLease(activeToken, isActive, fbEnabled);
          } finally { shmFs.Unlock(StereoIpcProtocol.LeaseOffset, 1); }
        } catch (Exception ex) {
          RecordError("WriteShmLease", ex);
          CloseShm();
        }
        return true;
      } finally { Monitor.Exit(leaseGate); }
    }

    void CommitLease(string activeToken, bool isActive, bool fbEnabled) {
        Array.Clear(leaseBuf, 0, leaseBuf.Length);
        StereoIpcProtocol.WriteInt64(leaseBuf, 8, UtcNowMs());
        StereoIpcProtocol.WriteInt32(leaseBuf, 16, isActive ? 1 : 0);
        StereoIpcProtocol.EncodeToken(activeToken, leaseBuf, 20);
        StereoIpcProtocol.WriteInt32(leaseBuf, 52, (isActive && fbEnabled) ? 1 : 0);
        StereoIpcProtocol.WriteInt32(leaseBuf, 56, StereoIpcProtocol.ProtocolVersion);

        // Continue the shared sequence across owners, including recovery
        // from an interrupted writer. Keep committed values positive.
        int previous = shmView.ReadInt32(StereoIpcProtocol.LeaseOffset + 4);
        int leaseSeq = previous < 0 || previous >= int.MaxValue - 2 ? 1 : (previous + 1) | 1;
        shmView.Write(StereoIpcProtocol.LeaseOffset, StereoIpcProtocol.MagicLease);
        shmView.Write(StereoIpcProtocol.LeaseOffset + 4, leaseSeq);
        Interlocked.MemoryBarrier();
        shmView.WriteArray(StereoIpcProtocol.LeaseOffset + 8, leaseBuf, 8, 52);
        Interlocked.MemoryBarrier();
        leaseSeq += 1;
        shmView.Write(StereoIpcProtocol.LeaseOffset + 4, leaseSeq);
    }

    public async Task WriteLeaseFileAsync(string activeToken, bool fbEnabled, Func<bool> stillActive) {
      // Call the page predicate on its dispatcher. Use only the process owner
      // after suspension so a closed dispatcher cannot strand the semaphore.
      var current = session;
      if (current == null || current.Token != activeToken || !stillActive()) return;
      try { await leaseFiles.WaitAsync(current.Cancel).ConfigureAwait(false); }
      catch (OperationCanceledException) { return; }
      try {
        if (!IsOwner(activeToken)) return;
        await Task.Run(async () => {
          using (await EnterFilesAsync(current.Cancel).ConfigureAwait(false)) {
            if (!IsOwner(activeToken) || current.Lost || !current.Open()) return;
            // Only the initial publication can displace another process.
            // A renewal must never recreate or overwrite a replaced lease.
            if (current.Published) {
              var prior = await State.TryGetItemAsync(StereoIpcProtocol.LeaseFileName) as StorageFile;
              if (prior == null || !Matches((await FileIO.ReadTextAsync(prior)).Trim(), activeToken)) {
                current.Lost = true;
                return;
              }
            }
            if (!IsOwner(activeToken)) return;
            var file = await State.CreateFileAsync(StereoIpcProtocol.LeaseFileName,
              CreationCollisionOption.OpenIfExists);
            if (!IsOwner(activeToken)) return;
            await FileIO.WriteTextAsync(file, StereoIpcProtocol.ProofPrefix + activeToken + (fbEnabled ? " fb8" : ""));
            current.Published = true;
          }
        }).ConfigureAwait(false);
      } catch (OperationCanceledException) when (current.Cancel.IsCancellationRequested) {
        // The page stopped while waiting for another process.
      } finally { leaseFiles.Release(); }
    }

    public async Task DeleteLeaseFileIfOwnedAsync(string priorToken) {
      var current = session;
      if (current == null || current.Token != priorToken) return;
      session = null;
      if (!current.End()) return;
      await leaseFiles.WaitAsync().ConfigureAwait(false);
      try {
        // The departing window may never pump another callback.
        await Task.Run(async () => {
          using (await EnterFilesAsync(CancellationToken.None).ConfigureAwait(false)) {
            var file = await State.TryGetItemAsync(StereoIpcProtocol.LeaseFileName) as StorageFile;
            if (file == null) return;
            string cur = (await FileIO.ReadTextAsync(file)).Trim();
            if (Matches(cur, priorToken)) await file.DeleteAsync();
          }
        }).ConfigureAwait(false);
      } catch (Exception ex) {
        if (owner == null) RecordError("DeleteLeaseFile", ex);
      } finally { leaseFiles.Release(); }
    }

    public bool TryReadShmTelemetry(string expectedToken, out long utcMs, out int stateCode, out int flags, out double l, out double r, out double pan) {
      utcMs = 0; stateCode = 0; flags = 0; l = 0; r = 0; pan = 0;
      if (!EnsureShm()) return false;
      EnsureCachedToken(expectedToken);
      for (int tries = 0; tries < 4; tries++) {
        int s1 = shmView.ReadInt32(StereoIpcProtocol.TelemetryOffset + 4);
        Interlocked.MemoryBarrier();
        if ((s1 & 1) != 0 || s1 <= 0) { ShmRetries++; continue; }
        shmView.ReadArray(StereoIpcProtocol.TelemetryOffset, telemBuf, 0, StereoIpcProtocol.TelemetryRegionSize);
        Interlocked.MemoryBarrier();
        int s2 = shmView.ReadInt32(StereoIpcProtocol.TelemetryOffset + 4);
        if (s1 == s2) {
          if (StereoIpcProtocol.ReadInt32(telemBuf, 0) != StereoIpcProtocol.MagicTelem) return false;
          if (!StereoIpcProtocol.TokenEquals(telemBuf, 72, expectedTokBuf)) return false;
          if (StereoIpcProtocol.ReadInt32(telemBuf, 108) != StereoIpcProtocol.ProtocolVersion) return false;
          utcMs = StereoIpcProtocol.ReadInt64(telemBuf, 8);
          stateCode = StereoIpcProtocol.ReadInt32(telemBuf, 16);
          flags = StereoIpcProtocol.ReadInt32(telemBuf, 20);
          l = StereoIpcProtocol.ReadDouble(telemBuf, 24);
          r = StereoIpcProtocol.ReadDouble(telemBuf, 32);
          pan = StereoIpcProtocol.ReadDouble(telemBuf, 40);
          ShmReads++;
          return true;
        }
        ShmRetries++;
      }
      return false;
    }

    public bool TryReadShmMultiTrack(string expectedToken, long nowMs, out int count, out bool multiSelfFire, out long audioMs, TrackRecord[] dst) {
      count = 0; multiSelfFire = false; audioMs = 0;
      if (!EnsureShm()) return false;
      EnsureCachedToken(expectedToken);
      try {
        for (int tries = 0; tries < 4; tries++) {
          int s1 = shmView.ReadInt32(StereoIpcProtocol.MultiTrackOffset + 4);
          Interlocked.MemoryBarrier();
          if ((s1 & 1) != 0 || s1 <= 0) { ShmRetries++; continue; }
          shmView.ReadArray(StereoIpcProtocol.MultiTrackOffset, multiBuf, 0, StereoIpcProtocol.MultiTrackRegionSize);
          Interlocked.MemoryBarrier();
          int s2 = shmView.ReadInt32(StereoIpcProtocol.MultiTrackOffset + 4);
          if (s1 == s2) {
            if (StereoIpcProtocol.ReadInt32(multiBuf, 0) != StereoIpcProtocol.MagicMulti) return false;
            if (!StereoIpcProtocol.TokenEquals(multiBuf, 24, expectedTokBuf)) return false;
            long ts = StereoIpcProtocol.ReadInt64(multiBuf, 8);
            if (nowMs - ts < -1000 || nowMs - ts > 350) return false;
            int cnt = StereoIpcProtocol.ReadInt32(multiBuf, 16);
            int sf = StereoIpcProtocol.ReadInt32(multiBuf, 20);
            int safeCnt = Math.Max(0, Math.Min(StereoIpcProtocol.MaxTracks, cnt));
            for (int i = 0; i < safeCnt; i++) {
              int off = 56 + i * 48;
              dst[i].TrackId = StereoIpcProtocol.ReadInt32(multiBuf, off);
              dst[i].CueKind = StereoIpcProtocol.ReadInt32(multiBuf, off + 4);
              dst[i].ULat = StereoIpcProtocol.ReadDouble(multiBuf, off + 8);
              dst[i].Strength = StereoIpcProtocol.ReadDouble(multiBuf, off + 16);
              dst[i].Rms = StereoIpcProtocol.ReadDouble(multiBuf, off + 24);
            }
            count = safeCnt;
            multiSelfFire = sf != 0;
            audioMs = ts;
            return true;
          }
          ShmRetries++;
        }
      } catch (Exception ex) {
        RecordError("TryReadShmMultiTrack", ex);
      }
      return false;
    }

    // Consume the slot 1 snapshot already validated by TryReadShmTelemetry.
    // Never pair a native frame with a prior Python slot 2 publication.
    public int NativeBearing(out double angle, out double confidence) {
      angle = confidence = 0;
      if (StereoIpcProtocol.ReadInt32(telemBuf, 108) != StereoIpcProtocol.ProtocolVersion ||
          (StereoIpcProtocol.ReadInt32(telemBuf, 20) & StereoIpcProtocol.FlagDiscreteSurround) == 0) return 0;
      int code = StereoIpcProtocol.ReadInt32(telemBuf, 104);
      double a = StereoIpcProtocol.ReadDouble(telemBuf, 112);
      double c = StereoIpcProtocol.ReadDouble(telemBuf, 120);
      if (!(c > 0 && c <= 1) || !MarkerLayout.ValidBearing(code, a)) return 0;
      angle = a;
      confidence = c;
      return code;
    }

    public int ReadDecoupledFrontBack(bool fbEnabled, long nowMs, out bool mmLocked, out double bearing) {
      bearing = 0;
      mmLocked = false;
      if (!fbEnabled || !EnsureShm()) return 0;
      try {
        for (int tries = 0; tries < 3; tries++) {
          int s1 = shmView.ReadInt32(StereoIpcProtocol.FbOffset + 4);
          Interlocked.MemoryBarrier();
          if ((s1 & 1) != 0 || s1 <= 0) continue;
          shmView.ReadArray(StereoIpcProtocol.FbOffset, fbBuf, 0, StereoIpcProtocol.FbRegionSize);
          Interlocked.MemoryBarrier();
          int s2 = shmView.ReadInt32(StereoIpcProtocol.FbOffset + 4);
          if (s1 == s2) {
            if (StereoIpcProtocol.ReadInt32(fbBuf, 0) != StereoIpcProtocol.MagicFb) return 0;
            long ts = StereoIpcProtocol.ReadInt64(fbBuf, 8);
            int fb = StereoIpcProtocol.ReadInt32(fbBuf, 16);
            int locked = StereoIpcProtocol.ReadInt32(fbBuf, 20);
            double angle = StereoIpcProtocol.ReadDouble(fbBuf, 48);
            long audioTime = StereoIpcProtocol.ReadInt64(fbBuf, 56);
            bool fresh = nowMs - ts >= -500 && nowMs - ts < 350;
            mmLocked = fresh && locked != 0;
            if (mmLocked && nowMs - audioTime >= -50 && nowMs - audioTime <= 150 && MarkerLayout.ValidBearing(fb, angle)) {
              bearing = angle;
              return fb;
            }
            return 0;
          }
        }
      } catch (Exception ex) {
        RecordError("ReadDecoupledFrontBack", ex);
      }
      return 0;
    }

    public int TryReadShmMultiFb(bool fbEnabled, long nowMs, out bool mmLocked, out double yaw, TrackFbRecord[] dst) {
      yaw = 0.0;
      mmLocked = false;
      if (!fbEnabled || !EnsureShm()) return 0;
      try {
        for (int tries = 0; tries < 3; tries++) {
          int s1 = shmView.ReadInt32(StereoIpcProtocol.MultiFbOffset + 4);
          Interlocked.MemoryBarrier();
          if ((s1 & 1) != 0 || s1 <= 0) continue;
          shmView.ReadArray(StereoIpcProtocol.MultiFbOffset, multiFbBuf, 0, StereoIpcProtocol.MultiFbRegionSize);
          Interlocked.MemoryBarrier();
          int s2 = shmView.ReadInt32(StereoIpcProtocol.MultiFbOffset + 4);
          if (s1 == s2) {
            if (StereoIpcProtocol.ReadInt32(multiFbBuf, 0) != StereoIpcProtocol.MagicMultiFb) return 0;
            long ts = StereoIpcProtocol.ReadInt64(multiFbBuf, 8);
            int cnt = StereoIpcProtocol.ReadInt32(multiFbBuf, 16);
            int locked = StereoIpcProtocol.ReadInt32(multiFbBuf, 20);
            double listenerYaw = StereoIpcProtocol.ReadDouble(multiFbBuf, 24);
            long audioMs = StereoIpcProtocol.ReadInt64(multiFbBuf, 160);
            int pulseMask = StereoIpcProtocol.ReadInt32(multiFbBuf, 168);
            int multiSafeMask = StereoIpcProtocol.ReadInt32(multiFbBuf, 172);
            int safeCnt = Math.Max(0, Math.Min(StereoIpcProtocol.MaxTracks, cnt));
            for (int i = 0; i < safeCnt; i++) {
              int off = 32 + i * 32;
              dst[i].TrackId = StereoIpcProtocol.ReadInt32(multiFbBuf, off);
              dst[i].FbCode = StereoIpcProtocol.ReadInt32(multiFbBuf, off + 4);
              dst[i].Confidence = StereoIpcProtocol.ReadDouble(multiFbBuf, off + 8);
              dst[i].AlphaRelDeg = StereoIpcProtocol.ReadDouble(multiFbBuf, off + 16);
              dst[i].Acoustic = dst[i].FbCode != 0 && StereoIpcProtocol.ReadDouble(multiFbBuf, off + 24) == 0;
              dst[i].AudioMs = audioMs;
              dst[i].Pulse = (pulseMask & (1 << i)) != 0;
              dst[i].MultiSafe = (multiSafeMask & (1 << i)) != 0;
              double sp = StereoIpcProtocol.ReadDouble(multiFbBuf, 176 + i * 8);
              dst[i].SpreadDeg = (double.IsNaN(sp) || double.IsInfinity(sp) || sp < 0.0) ? 0.0 : sp;
            }
            bool fresh = nowMs - ts >= -500 && nowMs - ts < 350;
            mmLocked = fresh && locked != 0;
            yaw = listenerYaw;
            return mmLocked ? safeCnt : 0;
          }
        }
      } catch (Exception ex) {
        RecordError("TryReadShmMultiFb", ex);
      }
      return 0;
    }

    static bool ParseNumber(string s, out double v) {
      return double.TryParse(s, NumberStyles.Float, Ci, out v) && !double.IsInfinity(v) && !double.IsNaN(v);
    }

    string acceptedToken;
    long acceptedAt;
    int acceptedFlags, acceptedCode;
    bool acceptedFile;
    double acceptedLeft, acceptedRight, acceptedPan;

    // Apply the same order across ticks and transports. Repeated samples are
    // normal at UI refresh rates, especially with the 500 ms file heartbeat.
    public bool TryAcceptFrame(string token, long now, long at, int code, int flags,
      bool file, double left, double right, double pan) {
      if (!StereoStatus.Accept(now, at, code, file, left, right, pan)) return false;
      if (acceptedToken == token) {
        if (at < acceptedAt) return false;
        if (at == acceptedAt) {
          int before = acceptedFlags >> 8, next = flags >> 8;
          if (before != next) {
            // SessionRunner increments 1..0x7fffff then wraps to 1.
            // A fatal error may be published with no stream identifier.
            if (before <= 0 || next <= 0) {
              if (next != 0 || code != StereoIpcProtocol.StateError) return false;
            } else {
              int advance = next - before;
              if (advance < 0) advance += 0x7fffff;
              if (advance > 0x3fffff) return false;
            }
          } else if (acceptedCode >= StereoIpcProtocol.StateUnsupported &&
                     (code == StereoIpcProtocol.StateLive || code == StereoIpcProtocol.StateQuiet)) {
            // A completed Watch cannot publish another live frame on that stream.
            return false;
          } else if (file) {
            // A text copy cannot supersede the same mapped publication.
            if (!acceptedFile || code != acceptedCode || flags != acceptedFlags ||
                left != acceptedLeft || right != acceptedRight || pan != acceptedPan) return false;
          }
        }
      }
      acceptedToken = token;
      acceptedAt = at;
      acceptedCode = code;
      acceptedFlags = flags;
      acceptedFile = file;
      acceptedLeft = left;
      acceptedRight = right;
      acceptedPan = pan;
      return true;
    }

    // Stop and restart invalidate in-flight opens, including any sharing retries.
    volatile int snapshotEpoch;
    // The dispatcher creates and detaches a source per epoch. Request
    // cancellation off the dispatcher; a provider may block or ignore it.
    // Only the actual completion of each operation returns a read slot.
    CancellationTokenSource snapshotCancel;
    void InvalidateSnapshots() {
      snapshotEpoch++;
      var old = snapshotCancel;
      snapshotCancel = null;
      if (old != null) _ = Task.Run(() => {
        try { old.Cancel(); }
        catch (AggregateException) { /* best effort, epoch already retired */ }
      });
    }
    string startupToken, publicToken;
    static readonly Tuple<bool, long, int, int, double, double, double> NoSnapshot =
      Tuple.Create(false, 0L, 0, 0, 0.0, 0.0, 0.0);
    // Two slots allow a restart past one orphaned read. Do not queue more
    // work or release a slot until the underlying operation really completes.
    static readonly SemaphoreSlim snapshotSlots = new SemaphoreSlim(2, 2);
    async Task<string> ReadSnapshotAsync(string name, int epoch) {
      if (!snapshotSlots.Wait(0)) return "";
      try {
        if (epoch != snapshotEpoch) return "";
        if (snapshotCancel == null) snapshotCancel = new CancellationTokenSource();
        return await ReadSnapshotCoreAsync(name, epoch, snapshotCancel.Token).ConfigureAwait(false);
      }
      finally { snapshotSlots.Release(); }
    }

    async Task<string> ReadSnapshotCoreAsync(string name, int epoch, CancellationToken cancel) {
      string raw = "";
      // A rename can invalidate the StorageFile obtained just before it.
      // Reopen by name on a transient sharing conflict without blocking XAML.
      for (int attempt = 0; attempt < 3 && epoch == snapshotEpoch; ++attempt) {
        try {
          var file = await State.TryGetItemAsync(name).AsTask(cancel).ConfigureAwait(false) as StorageFile;
          if (file != null && epoch == snapshotEpoch) raw = await FileIO.ReadTextAsync(file).AsTask(cancel).ConfigureAwait(false);
          break;
        } catch (Exception ex) {
          if (epoch != snapshotEpoch) return "";
          int code = ex.HResult & 0xffff;
          if (code != 2 && code != 32 && code != 33) throw;
          if (attempt == 2) {
            RecordError("ReadSnapshot", ex);
            return "";
          }
        }
        await Task.Delay(6, cancel).ConfigureAwait(false);
      }
      return raw;
    }

    public async Task<Tuple<bool, long, int, int, double, double, double>> TryReadTextFallbackAsync(string expectedToken, long minTimestampExclusive) {
      FileFallbacks++;
      int epoch = snapshotEpoch;
      string raw = await ReadSnapshotAsync(StereoIpcProtocol.LevelsFileName, epoch);
      if (epoch != snapshotEpoch) return NoSnapshot;
      // Once the public file belongs to this session, never fall back to an older startup copy.
      if (publicToken != expectedToken) {
        string prefix = expectedToken + " ";
        if (!raw.StartsWith(prefix, StringComparison.Ordinal)) {
          string name = StereoIpcProtocol.StartupFile(expectedToken);
          if (name != null) {
            raw = await ReadSnapshotAsync(name, epoch);
            if (epoch != snapshotEpoch) return NoSnapshot;
            if (raw.StartsWith(prefix, StringComparison.Ordinal)) startupToken = expectedToken;
            else if (startupToken == expectedToken) {
              // The writer may have promoted the staged file between the two opens.
              raw = await ReadSnapshotAsync(StereoIpcProtocol.LevelsFileName, epoch);
              if (epoch != snapshotEpoch) return NoSnapshot;
              if (raw.StartsWith(prefix, StringComparison.Ordinal)) publicToken = expectedToken;
            }
          }
        } else publicToken = expectedToken;
      }
      string[] f = raw.Trim().Split(' ');
      long at;
      double l, r, p;
      if (f.Length >= 6 && f[0] == expectedToken && long.TryParse(f[1], out at) && at > minTimestampExclusive
          && ParseNumber(f[3], out l) && ParseNumber(f[4], out r) && ParseNumber(f[5], out p)) {
        int code = StereoStatus.Code(f[2]);
        int fFlags = 0;
        if ((code == StereoIpcProtocol.StateQuiet && f[2] != "quiet")
            || (f.Length >= 7 && !int.TryParse(f[6], out fFlags))) {
          return NoSnapshot;
        }
        // Nine-field legacy text has no version or native bearing.
        fFlags &= ~StereoIpcProtocol.FlagDiscreteSurround;
        return Tuple.Create(true, at, code, fFlags, l, r, p);
      }
      return NoSnapshot;
    }

    public void Dispose() {
      if (session != null) { session.End(); session = null; }
      CloseShm();
    }
  }
}
