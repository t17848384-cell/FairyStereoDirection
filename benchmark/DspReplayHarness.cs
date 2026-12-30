using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using FairyStereo.Desktop.Dsp;
using FairyStereo.Desktop.Ipc;
using FairyStereo.Ipc;

namespace FairyStereo.Benchmark {
  // Standalone offline replay harness compiled directly against production
  // Shared/StereoIpcProtocol.cs, Desktop/Dsp/*.cs, and Desktop/Ipc/SharedMemoryBus.cs.
  // Streams stereo float32 PCM through MultiBandAnalyzer + MultiSourceDecomposer at 30 Hz
  // and emits exact 8192-byte Seqlock SHM packets plus microsecond DSP timing statistics.
  internal static class DspReplayHarness {
    static int Main(string[] args) {
      if (args.Length < 3) {
        Console.Error.WriteLine("Usage: dsp_replay.exe <input.f32> <output.dat> <sample_rate> [timing.json]");
        return 2;
      }
      string inPath = Path.GetFullPath(args[0]);
      string outPath = Path.GetFullPath(args[1]);
      int rate = int.Parse(args[2], CultureInfo.InvariantCulture);
      string timingPath = args.Length >= 4 ? Path.GetFullPath(args[3]) : null;
      int hop = Math.Max(1, rate / 30);

      string workDir = Path.Combine(Path.GetTempPath(), "fairy_bench_" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(workDir);
      try {
        var analyzer = new MultiBandAnalyzer(rate);
        var decomp = new MultiSourceDecomposer(rate);
        var tracks = new TrackRecord[StereoIpcProtocol.MaxTracks];
        var packetBuf = new byte[StereoIpcProtocol.ShmSize];
        long totalBytes = new FileInfo(inPath).Length;
        int totalBlocks = (int)(totalBytes / (hop * 8L));
        var blockMs = new double[Math.Max(1, totalBlocks)];
        int blockIdx = 0;

        using (var bus = new SharedMemoryBus(workDir))
        using (var snap = new FileStream(Path.Combine(workDir, StereoIpcProtocol.ShmFileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var target = new FileStream(outPath, FileMode.Create, FileAccess.Write))
        using (var reader = new BinaryReader(File.OpenRead(inPath))) {
          double left = 0.0, right = 0.0, smooth = 0.0;
          var sw = new Stopwatch();
          double ticksToMs = 1000.0 / Stopwatch.Frequency;

          for (long end = hop; reader.BaseStream.Length - reader.BaseStream.Position >= hop * 8L; end += hop) {
            double swL = 0, swR = 0, scL = 0, scR = 0, sloL = 0, sloR = 0, shiL = 0, shiR = 0;
            sw.Restart();
            for (int i = 0; i < hop; i++) {
              double x = reader.ReadSingle();
              double y = reader.ReadSingle();
              analyzer.PushSample(x, y, ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
              decomp.PushSample(x, y);
            }
            long ms = end * 1000L / rate;
            double wl = Math.Sqrt(swL / hop);
            double wr = Math.Sqrt(swR / hop);
            double cl = Math.Sqrt(scL / hop);
            double cr = Math.Sqrt(scR / hop);
            double lol = Math.Sqrt(sloL / hop);
            double lor = Math.Sqrt(sloR / hop);
            double hil = Math.Sqrt(shiL / hop);
            double hir = Math.Sqrt(shiR / hop);

            double panDir, panCore;
            bool selfFire, coreActive;
            analyzer.ComputeFrame(ms, wl, wr, cl, cr, lol, lor, hil, hir, out panDir, out panCore, out selfFire, out coreActive);
            int nTracks = decomp.AnalyzeAndTrack(ms, Math.Max(wl, wr), selfFire, tracks, analyzer.DiffuseFire, true);
            bool diffuse = decomp.DiffuseCastMask;
            bool effFire = selfFire || diffuse;

            left += (wl - left) * (wl >= left ? 0.68 : 0.45);
            right += (wr - right) * (wr >= right ? 0.68 : 0.45);
            bool quiet = Math.Max(left, right) < 0.0028;
            if (quiet) { left = 0.0; right = 0.0; }
            smooth = (quiet || effFire) ? 0.0 : (smooth + (panDir - smooth) * 0.60);

            int flags = (effFire ? StereoIpcProtocol.FlagSelfFire : 0)
              | (coreActive ? StereoIpcProtocol.FlagHrtfCore : 0)
              | (diffuse ? StereoIpcProtocol.FlagDiffuseCast : 0);

            bus.WriteTelemetry(
              "benchmark", ms,
              quiet ? StereoIpcProtocol.StateQuiet : StereoIpcProtocol.StateLive,
              flags, left, right, smooth, panCore,
              Math.Max(cl, cr), Math.Max(lol, lor),
              0, 0.0, 0.0);
            bus.WriteMultiTrackTelemetry(
              "benchmark", ms, nTracks, effFire, tracks,
              quiet ? null : decomp.CenterProbe,
              decomp.AnalysisRate, true);
            sw.Stop();
            if (blockIdx < blockMs.Length) blockMs[blockIdx++] = sw.ElapsedTicks * ticksToMs;

            snap.Position = 0;
            if (snap.Read(packetBuf, 0, packetBuf.Length) != packetBuf.Length) {
              throw new IOException("Short SHM snapshot read");
            }
            target.Write(packetBuf, 0, packetBuf.Length);
          }
        }

        if (!string.IsNullOrEmpty(timingPath) && blockIdx > 0) {
          Array.Sort(blockMs, 0, blockIdx);
          double p50 = blockMs[(int)Math.Min(blockIdx - 1, Math.Round((blockIdx - 1) * 0.50))];
          double p95 = blockMs[(int)Math.Min(blockIdx - 1, Math.Round((blockIdx - 1) * 0.95))];
          double p99 = blockMs[(int)Math.Min(blockIdx - 1, Math.Round((blockIdx - 1) * 0.99))];
          double mean = 0.0;
          for (int i = 0; i < blockIdx; i++) mean += blockMs[i];
          mean /= blockIdx;
          string json = string.Format(
            CultureInfo.InvariantCulture,
            "{{\"blocks\":{0},\"sample_rate\":{1},\"mean_ms\":{2:F4},\"p50_ms\":{3:F4},\"p95_ms\":{4:F4},\"p99_ms\":{5:F4} }}",
            blockIdx, rate, mean, p50, p95, p99);
          File.WriteAllText(timingPath, json);
        }
        return 0;
      } finally {
        try { Directory.Delete(workDir, true); } catch (Exception) { }
      }
    }
  }
}
