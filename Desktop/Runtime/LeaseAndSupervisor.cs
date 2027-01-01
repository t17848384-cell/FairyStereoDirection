using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using FairyStereo.Desktop.Ipc;

namespace FairyStereo.Desktop.Runtime {
  internal sealed class LeaseMonitor {
    readonly string path;
    readonly string token;
    readonly SharedMemoryBus shm;
    const int LifetimeMs = 6000;
    const int ClockSkewMs = 2000;
    long verifiedMs;

    public bool FbEnabled { get; private set; }
    public bool UsingShm { get; private set; }

    public LeaseMonitor(string path, string token, SharedMemoryBus shm) {
      this.path = path;
      this.token = token;
      this.shm = shm;
    }

    internal static bool Fresh(long stamp, long now) {
      return stamp > now - LifetimeMs && stamp <= now + ClockSkewMs;
    }

    bool needsProof;
    public static string ReadLeaseFile(string filePath) {
      bool tagged;
      return ReadLeaseFile(filePath, out tagged);
    }

    static string ReadLeaseFile(string filePath, out bool tagged) {
      using (var f = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
      using (var r = new StreamReader(f)) {
        string raw = r.ReadToEnd().Trim();
        string prefix = FairyStereo.Ipc.StereoIpcProtocol.ProofPrefix;
        tagged = raw.StartsWith(prefix, StringComparison.Ordinal);
        return tagged ? raw.Substring(prefix.Length) : raw;
      }
    }

    bool HasProof() {
      // Only a sharing violation on this token's exclusive, delete-on-close
      // file is positive. An absent, accessible or denied file is not a lease.
      try {
        string name = FairyStereo.Ipc.StereoIpcProtocol.LeaseProof(token);
        using (new FileStream(Path.Combine(Path.GetDirectoryName(path), name),
          FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) return false;
      } catch (IOException e) { return (e.HResult & 0xffff) == 32; }
      catch (UnauthorizedAccessException) { return false; }
      catch (ArgumentException) { return false; }
    }

    bool AcceptShared(long stamp, bool fb, long now) {
      FbEnabled = fb;
      UsingShm = true;
      verifiedMs = Math.Min(stamp, now);
      return true;
    }

    // After blocking file I/O, prefer a committed renewal. Never let an old
    // file or sharing-error grace override a stop, foreign owner or clock skew.
    bool? AfterFileRead(bool hadMapping) {
      string latest;
      long stamp;
      bool active, fb;
      if (shm == null) return null;
      bool observed;
      if (!shm.TryReadLease(out latest, out stamp, out active, out fb, out observed))
        return (hadMapping || observed) ? (bool?)false : null;
      if (latest != token || !active) return false;
      long now = TelemetryPublisher.UtcNowMs();
      if (stamp > now + ClockSkewMs) return false;
      if (Fresh(stamp, now)) return AcceptShared(stamp, fb, now);
      return null;
    }

    public bool Alive() {
      long after = 0;
      string shmTok = null;
      long shmTs;
      bool shmAct = false, shmFb, hadMapping = false;
      if (shm != null && shm.TryReadLease(out shmTok, out shmTs, out shmAct, out shmFb, out hadMapping)) {
        if (shmTok == token) {
          if (!shmAct) { UsingShm = false; return false; }
          long now = TelemetryPublisher.UtcNowMs();
          if (Fresh(shmTs, now)) return AcceptShared(shmTs, shmFb, now);
          if (shmTs > now + ClockSkewMs) { UsingShm = false; return false; }
        } else {
          Guid otherId;
          if (Guid.TryParseExact(shmTok, "N", out otherId)) {
            UsingShm = false;
            // A mapping can survive a stopped or expired previous session.
            // A live foreign lease, a clock anomaly, or a takeover since our
            // last proof must never be displaced by an older file.
            long now = TelemetryPublisher.UtcNowMs();
            if (shmTs <= 0 || shmTs > now || (shmAct && Fresh(shmTs, now)) ||
                (verifiedMs != 0 && shmTs >= verifiedMs)) return false;
            after = shmTs;
          }
        }
      }

      UsingShm = false;
      try {
        long beforeRead = after == 0 ? 0 :
          new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
        bool tagged;
        string current = ReadLeaseFile(path, out tagged);
        string[] parts = current.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        string tokPart = parts.Length > 0 ? parts[0] : current;
        if (tokPart == token) {
          long stamp = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds();
          long now = TelemetryPublisher.UtcNowMs();
          if (after == 0) {
            bool? latestDecision = AfterFileRead(hadMapping);
            if (latestDecision.HasValue) return latestDecision.Value;
          }
          if (!Fresh(stamp, now)) return false;
          if (after != 0) {
            // Require a strictly newer, stable file. Recheck shared ownership
            // in case the UI renewed or stopped while storage was blocked.
            if (stamp <= after || stamp != beforeRead || parts.Length > 2 ||
                (parts.Length == 2 && parts[1] != "fb8")) return false;
            string latest;
            long ts;
            bool active, fb;
            if (!shm.TryReadLease(out latest, out ts, out active, out fb)) return false;
            if (latest == token) return active && Fresh(ts, now) && AcceptShared(ts, fb, now);
            if (latest != shmTok || ts != after || active != shmAct) return false;
          }
          // Bare legacy tokens can survive Stop while deletion is pending.
          // Never grant a file-only lease without the live UI proof.
          if (!tagged || parts.Length > 2 || (parts.Length == 2 && parts[1] != "fb8") || !HasProof()) return false;
          needsProof = true;
          FbEnabled = parts.Length > 1 && parts[1] == "fb8";
          verifiedMs = Math.Min(stamp, now);
          return true;
        }
        Guid id;
        if (Guid.TryParseExact(tokPart, "N", out id)) return AfterFileRead(hadMapping) ?? false;
      } catch (FileNotFoundException) {
        return AfterFileRead(hadMapping) ?? false;
      } catch (DirectoryNotFoundException) {
        return AfterFileRead(hadMapping) ?? false;
      } catch (IOException e) {
        int code = e.HResult & 0xffff;
        if (code != 32 && code != 33) throw;
      }
      return AfterFileRead(hadMapping) ?? (after == 0 && Fresh(verifiedMs, TelemetryPublisher.UtcNowMs())
        && (!needsProof || HasProof()));
    }
  }

  // Launches and stops the bundled Python 3.10+ vision engine asynchronously via a named
  // Windows stop event so stopping never stalls the real-time WASAPI capture thread.
  internal sealed class VisionEngineSupervisor : IDisposable {
    volatile bool retiring;
    Process proc;
    EventWaitHandle stopEvent;
    readonly Stopwatch retry = new Stopwatch();
    readonly string pythonExe;
    readonly string scriptPath;
    readonly string shmPath;

    public VisionEngineSupervisor(string shmPath) {
      this.shmPath = shmPath;
      if (!FairyStereo.Ipc.StereoIpcProtocol.DesktopTrackingEnabled) return;
      scriptPath = FindEngineScript();
      pythonExe = FindVerifiedPython310Plus();
    }

    static string FindEngineScript() {
      string app = Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
      string script = Path.Combine(app, "Engine", "fairy_core_engine.py");
      return File.Exists(script) ? script : null;
    }

    static bool VerifyPython310Plus(string exe) {
      try {
        var psi = new ProcessStartInfo {
          FileName = exe,
          Arguments = "-c \"import sys, numpy; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)\"",
          UseShellExecute = false,
          CreateNoWindow = true,
          WindowStyle = ProcessWindowStyle.Hidden
        };
        using (var p = Process.Start(psi)) {
          return p != null && p.WaitForExit(2000) && p.ExitCode == 0;
        }
      } catch (Exception) {
        return false;
      }
    }

    static string FindVerifiedPython310Plus() {
      try {
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] versions = new string[] { "Python314", "Python313", "Python312", "Python311", "Python310" };
        for (int i = 0; i < versions.Length; i++) {
          string cand = Path.Combine(localApp, "Programs", "Python", versions[i], "python.exe");
          if (File.Exists(cand) && VerifyPython310Plus(cand)) return cand;
        }
      } catch (Exception) { }
      return VerifyPython310Plus("python.exe") ? "python.exe" : null;
    }

    public void Sync(bool shouldRun) {
      if (!shouldRun) { Stop(false); return; }
      if (retiring || string.IsNullOrEmpty(scriptPath) || string.IsNullOrEmpty(pythonExe)) return;
      if (proc != null) {
        try { if (!proc.HasExited) return; } catch (Exception) { }
        CleanupLocal(proc, stopEvent, false);
        proc = null;
        stopEvent = null;
      }
      if (retry.IsRunning && retry.ElapsedMilliseconds < 2500) return;
      retry.Restart();
      EventWaitHandle evt = null;
      try {
        string evtName = @"Local\FairyStereoStop_" + Guid.NewGuid().ToString("N");
        evt = new EventWaitHandle(false, EventResetMode.ManualReset, evtName);
        var psi = new ProcessStartInfo();
        psi.FileName = pythonExe;
        string shmArg = string.IsNullOrEmpty(shmPath) ? "" : (" --shm-path \"" + shmPath + "\"");
        psi.Arguments = "-B \"" + scriptPath + "\" --mode live --duration 86400 --publish-shm --follow-lease"
          + shmArg + " --stop-event \"" + evtName + "\"";
        psi.WorkingDirectory = Path.GetDirectoryName(scriptPath);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.WindowStyle = ProcessWindowStyle.Hidden;
        proc = Process.Start(psi);
        if (proc != null) {
          stopEvent = evt;
          evt = null;
        }
      } catch (Exception) {
        proc = null;
      } finally {
        if (evt != null) { try { evt.Close(); } catch (Exception) { } }
      }
    }

    void Stop(bool waitSync) {
      Process p = proc;
      EventWaitHandle evt = stopEvent;
      proc = null;
      stopEvent = null;
      if (p == null) {
        if (evt != null) { try { evt.Close(); } catch (Exception) { } }
        return;
      }
      // Signal immediately (<0.01 ms) so Python wakes from any sleep and clears Slot 2/4 cleanly.
      if (evt != null) {
        try { evt.Set(); } catch (Exception) { }
      }
      if (waitSync) {
        CleanupLocal(p, evt, true);
      } else {
        // Never block the real-time WASAPI capture thread with WaitForExit.
        retiring = true;
        ThreadPool.QueueUserWorkItem(delegate {
          try { CleanupLocal(p, evt, true); }
          finally { retiring = false; }
        });
      }
    }

    static void CleanupLocal(Process p, EventWaitHandle evt, bool waitGraceful) {
      try {
        if (p != null) {
          if (waitGraceful && !p.HasExited && !p.WaitForExit(500)) {
            p.Kill();
          }
          p.Dispose();
        }
      } catch (Exception) { }
      if (evt != null) {
        try { evt.Close(); } catch (Exception) { }
      }
    }

    public void Dispose() { Stop(true); }
  }
}
