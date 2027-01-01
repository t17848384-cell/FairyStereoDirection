using System;
using System.IO;
using System.Diagnostics;
using System.Collections.Generic;
using FairyStereo.Ipc;

namespace FairyStereo.Release {
  // For a controlled, cold switch of one known UI + worker pair. Callers must
  // own activation of both versions, keep the target offline during commit,
  // and retire the old activation route before returning from commit.
  // Not a general-purpose readiness flag or a Windows package installer.
  public static partial class LeaseCutover {
    static FileStream Pin(string path) {
      return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    static bool Running(string image) {
      Process[] matches = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(image));
      try { return matches.Length != 0; }
      finally { foreach (var process in matches) process.Dispose(); }
    }

    static bool Idle(FileStream map) {
      if (map.Length != StereoIpcProtocol.ShmSize) return false;
      using (var r = new BinaryReader(map, System.Text.Encoding.UTF8, true)) {
        map.Position = StereoIpcProtocol.LeaseOffset;
        var b = r.ReadBytes(StereoIpcProtocol.LeaseRegionSize);
        if (b.Length != StereoIpcProtocol.LeaseRegionSize) return false;
        int seq = StereoIpcProtocol.ReadInt32(b, 4);
        if (seq == 0) return Array.TrueForAll(b, x => x == 0);
        Guid id;
        return seq > 0 && (seq & 1) == 0 &&
          StereoIpcProtocol.ReadInt32(b, 0) == StereoIpcProtocol.MagicLease &&
          StereoIpcProtocol.ReadInt32(b, 16) == 0 &&
          StereoIpcProtocol.ReadInt32(b, 56) == StereoIpcProtocol.ProtocolVersion &&
          Guid.TryParseExact(StereoIpcProtocol.DecodeToken(b, 20), "N", out id);
      }
    }

    // Refuse on any ambiguity. No leases are modified or deleted. No process
    // is stopped. Commit exceptions propagate so the caller can handle them.
    public static string TrySwitch(string root, string oldUi, string oldWorker, Action commit) {
      if (commit == null) throw new ArgumentNullException("commit");
      var pins = new Stack<FileStream>();
      try {
        try {
          if (!Directory.Exists(root)) return "state-unavailable";
          if (Running(oldUi) || Running(oldWorker)) return "running";
          pins.Push(Pin(oldUi));
          pins.Push(Pin(oldWorker));
          // Recheck after closing the process-start race for the named images.
          if (Running(oldUi) || Running(oldWorker)) return "running";
          try { pins.Push(Pin(Path.Combine(root, "stereo-lease-io.lock"))); }
          catch (FileNotFoundException) { }
          if (Directory.GetFileSystemEntries(root, "stereo-live-*.lock").Length != 0)
            return "proof-present";
          if (Directory.GetFileSystemEntries(root, StereoIpcProtocol.LeaseFileName).Length != 0)
            return "file-present";
          FileStream map = null;
          try { map = Pin(Path.Combine(root, StereoIpcProtocol.ShmFileName)); }
          catch (FileNotFoundException) { }
          if (map != null) {
            pins.Push(map);
            if (!Idle(map)) return "mapping-not-stopped";
          }
        } catch (IOException) { return "busy-or-unreadable"; }
        catch (UnauthorizedAccessException) { return "unavailable"; }
        catch (System.ComponentModel.Win32Exception) { return "process-unknown"; }
        commit();
        return "committed";
      } finally {
        while (pins.Count != 0) pins.Pop().Dispose();
      }
    }
  }
}
