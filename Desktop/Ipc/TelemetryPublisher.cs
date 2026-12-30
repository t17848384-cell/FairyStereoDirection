using System;
using System.Globalization;
using System.IO;
using System.Threading;
using FairyStereo.Ipc;
using FairyStereo.Desktop.Runtime;

namespace FairyStereo.Desktop.Ipc {
  // Single-slot latest-value conflating background writer for stereo-levels.txt fallback.
  // Each instance uses a unique temp filename so concurrent instances never collide.
  internal sealed class LatestFileSnapshotWriter : IDisposable {
    static int nextInstanceId;
    readonly string targetPath;
    readonly string tmpPath;
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    readonly Thread worker;
    string pendingPayload;
    string startupPath;
    bool primaryPublished;
    readonly string leasePath;
    readonly string token;
    readonly SharedMemoryBus leaseReader;
    volatile bool stopping;
    volatile bool cancelled;

    public int CompletedWrites { get; private set; }
    public int FailedWrites { get; private set; }

    public LatestFileSnapshotWriter(string dir, string token, SharedMemoryBus shm) {
      this.token = token;
      leasePath = Path.Combine(dir, StereoIpcProtocol.LeaseFileName);
      leaseReader = shm == null ? null : shm.OpenLeaseReader();
      int id = Interlocked.Increment(ref nextInstanceId);
      targetPath = Path.Combine(dir, StereoIpcProtocol.LevelsFileName);
      tmpPath = Path.Combine(dir, "stereo-" + token + "-" + id + ".tmp");
      worker = new Thread(RunLoop);
      worker.IsBackground = true;
      worker.Name = "StereoFileSnapshotWriter";
      worker.Start();
    }

    public void Enqueue(string payload) {
      if (stopping || payload == null) return;
      Interlocked.Exchange(ref pendingPayload, payload);
      try { wake.Set(); } catch (ObjectDisposedException) { }
    }

    void RunLoop() {
      try {
        while (!stopping) {
          wake.WaitOne();
          DrainOne();
        }
        if (!cancelled) DrainOne();
      } finally {
        try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch (Exception) { }
        ClearStartup();
        if (leaseReader != null) leaseReader.Dispose();
        wake.Close();
      }
    }

    void DrainOne() {
      string payload = Interlocked.Exchange(ref pendingPayload, null);
      if (payload == null) return;
      if (WriteAtomic(tmpPath, targetPath, payload, CanCommit, this)) CompletedWrites++;
      else FailedWrites++;
    }

    bool CanCommit() {
      // Do not inherit the grace period of an earlier successful file read.
      return !cancelled && new LeaseMonitor(leasePath, token, leaseReader).Alive() && !cancelled;
    }

    // The process already owns the single-writer mutex for this lease GUID.
    // Use the completed temp file only while another session owns the public path.
    bool StageStartup(string tmp) {
      if (primaryPublished || stopping || !CanCommit()) return false;
      string name = StereoIpcProtocol.StartupFile(token);
      if (name == null) return false;
      string path = Path.Combine(Path.GetDirectoryName(targetPath), name);
      try {
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
        startupPath = path;
        return true;
      } catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    void ClearStartup() {
      if (startupPath == null) return;
      try { File.Delete(startupPath); startupPath = null; } catch (Exception) { }
    }

    internal static bool WriteAtomic(string tmp, string target, string payload, Func<bool> canCommit,
                                     LatestFileSnapshotWriter owner = null) {
      try {
        File.WriteAllText(tmp, payload);
        // Serialize the ownership check and rename across worker processes.
        // Writing the temporary file and the entire capture loop stay outside.
        string name;
        using (var hash = System.Security.Cryptography.SHA256.Create()) {
          byte[] path = System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(target).ToUpperInvariant());
          name = @"Local\FairyStereoSnapshot_" + BitConverter.ToString(hash.ComputeHash(path));
        }
        using (var gate = new Mutex(false, name)) {
          bool held = false;
          try {
            string source = tmp;
            try {
              held = gate.WaitOne(0);
              if (!held && owner != null && owner.StageStartup(tmp)) {
                source = owner.startupPath;
                // Let a fresher payload replace the staged one without waiting for the old writer.
                var handles = new WaitHandle[] { gate, owner.wake };
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds < 1500) {
                  int remaining = Math.Max(0, 1500 - (int)timer.ElapsedMilliseconds);
                  int result = WaitHandle.WaitAny(handles, remaining);
                  if (result != 1) { held = result == 0; break; }
                  if (owner.stopping) return false;
                  // Enqueues may already have been coalesced before DrainOne.
                  if (Volatile.Read(ref owner.pendingPayload) == null) continue;
                  owner.wake.Set();
                  return true;
                }
              } else if (!held) {
                held = gate.WaitOne(1500);
              }
            }
            catch (AbandonedMutexException) { held = true; }
            if (!held || !canCommit()) return false;
            if (File.Exists(target)) File.Replace(source, target, null);
            else File.Move(source, target);
            if (owner != null) {
              owner.primaryPublished = true;
              if (source == owner.startupPath) owner.startupPath = null;
              else owner.ClearStartup();
            }
            return true;
          } finally {
            if (held) gate.ReleaseMutex();
          }
        }
      } catch (IOException) {
        return false;
      } catch (UnauthorizedAccessException) {
        return false;
      } catch (Exception) {
        return false;
      } finally {
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
      }
    }

    public void Dispose() {
      if (stopping) return;
      stopping = true;
      try { wake.Set(); } catch (Exception) { }
      // A blocked OS call cannot be cancelled by closing the wake event.
      // Leave cleanup to the thread and revoke its right to start a late commit.
      if (!worker.Join(500)) cancelled = true;
    }
  }

  internal sealed class TelemetryPublisher : IDisposable {
    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;
    readonly SharedMemoryBus shm;
    readonly string token;
    readonly LatestFileSnapshotWriter fileWriter;
    long lastFilePublishMs;
    string lastFileState = "";

    public TelemetryPublisher(string dir, SharedMemoryBus shm, string token) {
      this.shm = shm;
      this.token = token;
      fileWriter = new LatestFileSnapshotWriter(dir, token, shm);
    }

    public static long UtcNowMs() {
      return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    static bool OwnsLease(string path, string token, SharedMemoryBus shm) {
      try { return new LeaseMonitor(path, token, shm).Alive(); }
      catch (Exception) { return false; }
    }

    // Synchronous fatal crash fallback: never spawns a background thread that could be cut short on process exit.
    public static void WriteFatalErrorSync(string dir, SharedMemoryBus shm, string token) {
      long now = UtcNowMs();
      string lease = Path.Combine(dir, StereoIpcProtocol.LeaseFileName);
      if (shm != null && shm.Ready && OwnsLease(lease, token, shm)) {
        shm.WriteTelemetry(token, now, StereoIpcProtocol.StateError, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
      }
      string target = Path.Combine(dir, StereoIpcProtocol.LevelsFileName);
      string tmp = Path.Combine(dir, "stereo-" + token + "-fatal.tmp");
      string line = string.Format(Ci, "{0} {1} error 0.000000 0.000000 0.00000 0 0.00000 0", token, now);
      LatestFileSnapshotWriter.WriteAtomic(tmp, target, line,
        () => new LeaseMonitor(lease, token, shm).Alive());
    }

    public void Publish(
      string state,
      double l,
      double r,
      double panDir,
      double panCore,
      double corePeak,
      double lowPeak,
      bool selfFire,
      bool coreActive,
      int trackCount,
      TrackRecord[] tracks,
      bool forceFile,
      bool shmLeaseHealthy,
      float[] centerProbe,
      int analysisRate,
      int stream,
      bool writeSpatial,
      bool diffuseCast = false,
      bool discreteSurround = false,
      int nativeFbCode = 0,
      double nativeFbConf = 0.0,
      double nativeFbAngle = 0.0) {
      long now = UtcNowMs();
      int flags = (stream << 8)
        | (selfFire ? StereoIpcProtocol.FlagSelfFire : 0)
        | (coreActive ? StereoIpcProtocol.FlagHrtfCore : 0)
        | (diffuseCast ? StereoIpcProtocol.FlagDiffuseCast : 0)
        | (discreteSurround ? StereoIpcProtocol.FlagDiscreteSurround : 0);

      bool shmOk = shm != null && shm.Ready;
      if (shmOk) {
        shm.WriteMultiTrackTelemetry(token, now, trackCount, selfFire, tracks, centerProbe, analysisRate, writeSpatial);
        shm.WriteTelemetry(
          token, now, StereoIpcProtocol.StateToCode(state), flags,
          l, r, panDir, panCore, corePeak, lowPeak,
          discreteSurround ? nativeFbCode : 0,
          discreteSurround ? nativeFbAngle : 0.0,
          discreteSurround ? nativeFbConf : 0.0);
      }

      bool stateChanged = state != lastFileState;
      bool needFallbackPeriodic = (!shmOk || !shmLeaseHealthy) && (now - lastFilePublishMs >= 500);
      if (forceFile || stateChanged || needFallbackPeriodic) {
        lastFilePublishMs = now;
        lastFileState = state;
        string line = string.Format(
          Ci,
          "{0} {1} {2} {3:F6} {4:F6} {5:F5} {6} {7:F5} {8}",
          token, now, state, l, r, panDir, flags, panCore, trackCount);
        fileWriter.Enqueue(line);
      }
    }

    public void Dispose() {
      fileWriter.Dispose();
    }
  }
}
