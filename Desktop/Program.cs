using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FairyStereo.Desktop;
using FairyStereo.Desktop.Ipc;
using FairyStereo.Desktop.Runtime;
using FairyStereo.Ipc;

internal static class StereoCapture {
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
  static extern int GetCurrentPackageFamilyName(ref uint length, StringBuilder name);

  static int Main(string[] args) {
    if (args.Length == 1 && args[0] == "--selftest") {
      return SelfTests.RunAll() ? 0 : 1;
    }

    uint n = 0;
    GetCurrentPackageFamilyName(ref n, null);
    if (n == 0) return 2;
    var name = new StringBuilder((int)n);
    if (GetCurrentPackageFamilyName(ref n, name) != 0) return 2;

    string root = Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "Packages",
      name.ToString(),
      "LocalState");
    string req = Path.Combine(root, StereoIpcProtocol.LeaseFileName);
    string token = null;

    using (var shm = new SharedMemoryBus(root)) {
      for (int attempt = 0; attempt < 3; attempt++) {
        string shmTok;
        long shmTs;
        bool shmAct, shmFb;
        Guid tmpId;
        if (shm.TryReadLease(out shmTok, out shmTs, out shmAct, out shmFb)
            && shmAct && LeaseMonitor.Fresh(shmTs, TelemetryPublisher.UtcNowMs())
            && Guid.TryParseExact(shmTok, "N", out tmpId)) {
          token = shmTok;
          break;
        }
        try {
          string rawLease = LeaseMonitor.ReadLeaseFile(req);
          string[] lp = rawLease.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
          token = lp.Length > 0 ? lp[0] : rawLease;
          break;
        } catch (IOException) {
          if (attempt == 2) return 0;
          Thread.Sleep(30);
        }
      }
      if (token == null) return 0;
      Guid id;
      if (!Guid.TryParseExact(token, "N", out id)) return 0;

      bool first;
      using (var m = new Mutex(true, @"Local\FairyStereo_" + token, out first)) {
        if (!first) return 0;
        try {
          // Validate the selected token before opening any endpoint.
          if (!new LeaseMonitor(req, token, shm).Alive()) return 0;
          SessionRunner.Run(root, req, token, shm);
        } catch (Exception) {
          TelemetryPublisher.WriteFatalErrorSync(root, shm, token);
        }
      }
    }
    return 0;
  }
}
