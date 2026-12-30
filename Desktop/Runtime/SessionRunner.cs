using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using FairyStereo.Desktop.Com;
using FairyStereo.Desktop.Dsp;
using FairyStereo.Desktop.Ipc;
using FairyStereo.Ipc;

namespace FairyStereo.Desktop.Runtime {
  internal static class SessionRunner {
    static readonly Guid ClsidDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
    const uint StreamFlagLoopback = 0x00020000;
    const uint StreamFlagEventCallback = 0x00040000;

    internal static double LoadChannelBiasGainR() {
      try {
        string app = Path.GetDirectoryName(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string cfgPath = Path.Combine(app, "Engine", "config.json");
        if (!File.Exists(cfgPath)) return 1.0;
        string text = File.ReadAllText(cfgPath);
        Match m = Regex.Match(text, "\"channel_bias_db\"\\s*:\\s*(-?[0-9]+(?:\\.[0-9]+)?)");
        if (!m.Success) return 1.0;
        double biasDb;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out biasDb)) return 1.0;
        if (double.IsNaN(biasDb) || double.IsInfinity(biasDb)) return 1.0;
        biasDb = DspMath.Clamp(biasDb, -6.0, 6.0);
        return Math.Pow(10.0, -biasDb / 20.0);
      } catch (Exception) {
        return 1.0;
      }
    }

    public static void Run(string dir, string reqPath, string token, SharedMemoryBus shm) {
      Type type = Type.GetTypeFromCLSID(ClsidDeviceEnumerator);
      var devices = (IMMDeviceEnumerator)Activator.CreateInstance(type);
      try {
        RunSession(devices, dir, reqPath, token, shm);
      } finally {
        ComHelper.Release(devices);
      }
    }

    // Only the periodic endpoint identity query runs off-thread. The capture
    // client, packet buffers and notification registration stay on their owner.
    sealed class EndpointProbe {
      sealed class Result {
        public int Stream;
        public string Endpoint;
      }
      readonly IMMDeviceEnumerator managedDevices;
      int busy;
      Result completed;

      public EndpointProbe(IMMDeviceEnumerator devices) {
        // Never carry the capture apartment's COM object to the thread pool.
        if (!Marshal.IsComObject(devices)) managedDevices = devices;
      }

      public bool Request(int stream) {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return false;
        if (ThreadPool.QueueUserWorkItem(_ => Query(stream))) return true;
        Interlocked.Exchange(ref busy, 0);
        return false;
      }

      void Query(int stream) {
        IMMDeviceEnumerator probe = managedDevices;
        IMMDevice current = null;
        var result = new Result { Stream = stream };
        try {
          if (probe == null)
            probe = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidDeviceEnumerator));
          ComHelper.Check(probe.GetDefaultAudioEndpoint(OutputChangeNotifier.RenderFlow,
            OutputChangeNotifier.MultimediaRole, out current));
          string present;
          ComHelper.Check(current.GetId(out present));
          result.Endpoint = present;
        } catch (Exception) {
          result.Endpoint = null;
        } finally {
          ComHelper.Release(current);
          if (managedDevices == null) ComHelper.Release(probe);
          Interlocked.Exchange(ref completed, result);
          Interlocked.Exchange(ref busy, 0);
        }
      }

      public string TakeChange(int stream, string selected) {
        Result r = Interlocked.Exchange(ref completed, null);
        if (r == null || r.Stream != stream) return null;
        if (string.IsNullOrEmpty(r.Endpoint)) return "error";
        return string.Equals(r.Endpoint, selected, StringComparison.OrdinalIgnoreCase) ? null : "switching";
      }
    }

    public static void RunSession(IMMDeviceEnumerator devices, string dir, string reqPath, string token, SharedMemoryBus shm) {
      var changes = new OutputChangeNotifier();
      var probe = new EndpointProbe(devices);
      bool subscribed = false;
      double rightGain = LoadChannelBiasGainR();
      using (var sleeper = new HighResSleeper())
      using (var publisher = new TelemetryPublisher(dir, shm, token))
      using (var vision = new VisionEngineSupervisor(shm != null ? shm.ShmPath : null)) {
        try {
          try { subscribed = devices.RegisterEndpointNotificationCallback(changes) >= 0; }
          catch (COMException) { }
          var heartbeat = new LeaseMonitor(reqPath, token, shm);
          int stream = 0;
          while (heartbeat.Alive()) {
            vision.Sync(heartbeat.FbEnabled);
            string state;
            stream = stream % 0x7fffff + 1;
            try {
              state = Watch(devices, publisher, heartbeat, vision, changes, probe, sleeper, subscribed ? 2000 : 500, stream, rightGain);
            } catch (Exception) {
              state = "error";
            }
            if (state == null || !heartbeat.Alive()) break;
            publisher.Publish(state, 0, 0, 0, 0, 0, 0, false, false, 0, null, true, heartbeat.UsingShm, null, 0, stream, false);
            if (state == "switching") continue;
            int delay = state == "unsupported" ? 650 : 450;
            for (int elapsed = 0; elapsed < delay; elapsed += 50) {
              if (changes.Take()) break;
              sleeper.SleepMs(50);
              if (elapsed % 150 == 100 && !heartbeat.Alive()) return;
            }
          }
        } finally {
          if (subscribed) {
            try { devices.UnregisterEndpointNotificationCallback(changes); }
            catch (COMException) { }
          }
          GC.KeepAlive(changes);
        }
      }
    }

    static void PushBuffer(
      byte[] buffer,
      int bytes,
      AudioFormatSpec fmt,
      double rightGain,
      double[] chScratch,
      SurroundDirectionEstimator surround,
      MultiBandAnalyzer analyzer,
      MultiSourceDecomposer multiDecomp,
      ref double swL, ref double swR,
      ref double scL, ref double scR,
      ref double sloL, ref double sloR,
      ref double shiL, ref double shiR) {
      int align = fmt.BlockAlign;
      if (fmt.IsDirectStereo) {
        if (fmt.IsFloat && fmt.BitsPerSample == 32) {
          for (int off = 0; off < bytes; off += 8) {
            float fx = BitConverter.ToSingle(buffer, off);
            float fy = BitConverter.ToSingle(buffer, off + 4);
            double x = (float.IsNaN(fx) || float.IsInfinity(fx)) ? 0.0 : (fx < -1f ? -1.0 : (fx > 1f ? 1.0 : (double)fx));
            double y = (float.IsNaN(fy) || float.IsInfinity(fy)) ? 0.0 : (fy < -1f ? -1.0 : (fy > 1f ? 1.0 : (double)fy));
            y *= rightGain;
            analyzer.PushSample(x, y, ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
            multiDecomp.PushSample(x, y);
          }
          return;
        }
        if (!fmt.IsFloat && fmt.BitsPerSample == 16) {
          const double Inv16 = 1.0 / 32768.0;
          for (int off = 0; off < bytes; off += 4) {
            double x = BitConverter.ToInt16(buffer, off) * Inv16;
            double y = BitConverter.ToInt16(buffer, off + 2) * Inv16 * rightGain;
            analyzer.PushSample(x, y, ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
            multiDecomp.PushSample(x, y);
          }
          return;
        }
        int step = fmt.BitsPerSample / 8;
        for (int off = 0; off < bytes; off += align) {
          double x = AudioFormatSpec.ReadSample(buffer, off, fmt.BitsPerSample, fmt.IsFloat);
          double y = AudioFormatSpec.ReadSample(buffer, off + step, fmt.BitsPerSample, fmt.IsFloat) * rightGain;
          analyzer.PushSample(x, y, ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
          multiDecomp.PushSample(x, y);
        }
        return;
      }

      int chCount = fmt.Channels;
      int chBytes = fmt.BitsPerSample / 8;
      double[] lMix = fmt.LeftMix;
      double[] rMix = fmt.RightMix;
      bool trackSurround = surround != null && surround.Enabled;
      for (int off = 0; off < bytes; off += align) {
        double x = 0.0, y = 0.0;
        for (int c = 0; c < chCount; c++) {
          double s = AudioFormatSpec.ReadSample(buffer, off + c * chBytes, fmt.BitsPerSample, fmt.IsFloat);
          if (trackSurround) chScratch[c] = s;
          double lw = lMix[c], rw = rMix[c];
          if (lw != 0.0) x += s * lw;
          if (rw != 0.0) y += s * rw;
        }
        if (trackSurround) surround.PushFrame(chScratch);
        y *= rightGain;
        analyzer.PushSample(x, y, ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
        multiDecomp.PushSample(x, y);
      }
    }

    static string Watch(
      IMMDeviceEnumerator devices,
      TelemetryPublisher publisher,
      LeaseMonitor heartbeat,
      VisionEngineSupervisor vision,
      OutputChangeNotifier changes,
      EndpointProbe probe,
      HighResSleeper sleeper,
      int pollMs,
      int stream,
      double rightGain) {
      IMMDevice dev = null;
      IAudioClient client = null;
      IAudioCaptureClient reader = null;
      IntPtr format = IntPtr.Zero;
      AutoResetEvent packetEvent = null;
      bool running = false;
      bool eventDriven = false;
      try {
        ComHelper.Check(devices.GetDefaultAudioEndpoint(OutputChangeNotifier.RenderFlow, OutputChangeNotifier.MultimediaRole, out dev));
        string selected;
        ComHelper.Check(dev.GetId(out selected));
        object obj;
        Guid iid = typeof(IAudioClient).GUID;
        ComHelper.Check(dev.Activate(ref iid, 23, IntPtr.Zero, out obj));
        client = (IAudioClient)obj;
        ComHelper.Check(client.GetMixFormat(out format));

        AudioFormatSpec fmt = AudioFormatSpec.TryParse(format);
        if (fmt == null) return "unsupported";

        // Prefer event-driven WASAPI loopback (wakes on exact packet arrival, ~30 wakes/sec when silent).
        // Fall back to standard loopback + 10 ms high-res timer if a driver rejects EVENTCALLBACK.
        int initHr = client.Initialize(0, StreamFlagLoopback | StreamFlagEventCallback, 1000000, 0, format, IntPtr.Zero);
        if (initHr >= 0) {
          packetEvent = new AutoResetEvent(false);
          if (client.SetEventHandle(packetEvent.SafeWaitHandle.DangerousGetHandle()) >= 0) {
            eventDriven = true;
          } else {
            packetEvent.Close();
            packetEvent = null;
          }
        }
        if (!eventDriven) {
          ComHelper.Release(client);
          client = null;
          ComHelper.Check(dev.Activate(ref iid, 23, IntPtr.Zero, out obj));
          client = (IAudioClient)obj;
          ComHelper.Check(client.Initialize(0, StreamFlagLoopback, 1000000, 0, format, IntPtr.Zero));
        }

        iid = typeof(IAudioCaptureClient).GUID;
        ComHelper.Check(client.GetService(ref iid, out obj));
        reader = (IAudioCaptureClient)obj;
        ComHelper.Check(client.Start());
        running = true;

        var analyzer = new MultiBandAnalyzer(fmt.SampleRate);
        var multiDecomp = new MultiSourceDecomposer(fmt.SampleRate);
        var surround = new SurroundDirectionEstimator(fmt);
        var chScratch = new double[fmt.Channels];
        var trackSnaps = new TrackRecord[StereoIpcProtocol.MaxTracks];
        var clock = Stopwatch.StartNew();
        long show = 0, lease = 0, output = pollMs;
        double l = 0, r = 0, panSm = 0;
        double swL = 0, swR = 0, scL = 0, scR = 0, sloL = 0, sloR = 0, shiL = 0, shiR = 0;
        long count = 0;
        byte[] buffer = new byte[0];

        long silentSettleFrames = Math.Max(512, fmt.SampleRate / 25);
        long silentRunFrames = 0;
        bool discreteSurroundActive = false;

        while (true) {
          long now = clock.ElapsedMilliseconds;
          if (now >= lease) {
            if (!heartbeat.Alive()) return null;
            lease = now + 200;
            vision.Sync(heartbeat.FbEnabled && !discreteSurroundActive);
          }
          string change = probe.TakeChange(stream, selected);
          if (change != null) return change;
          if (changes.Take() || now >= output) {
            // If a change arrived during a slow lookup, retry soon without
            // piling up background work or consuming the new notification.
            output = now + (probe.Request(stream) ? pollMs : 25);
          }

          uint pending;
          ComHelper.Check(reader.GetNextPacketSize(out pending));
          int packets = 0;
          while (pending != 0 && packets++ < 16) {
            IntPtr data;
            uint frames, flags;
            ulong pos, qpc;
            ComHelper.Check(reader.GetBuffer(out data, out frames, out flags, out pos, out qpc));
            try {
              count += frames;
              if ((flags & 2) == 0 && data != IntPtr.Zero) {
                silentRunFrames = 0;
                int bytes = checked((int)frames * fmt.BlockAlign);
                if (buffer.Length < bytes) buffer = new byte[bytes];
                Marshal.Copy(data, buffer, 0, bytes);
                PushBuffer(buffer, bytes, fmt, rightGain, chScratch, surround, analyzer, multiDecomp,
                  ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
              } else if ((flags & 2) != 0) {
                if (silentRunFrames < silentSettleFrames) {
                  uint feed = (uint)Math.Min((long)frames, silentSettleFrames - silentRunFrames);
                  for (uint z = 0; z < feed; z++) {
                    analyzer.PushSample(0.0, 0.0, ref swL, ref swR, ref scL, ref scR, ref sloL, ref sloR, ref shiL, ref shiR);
                    multiDecomp.PushSample(0.0, 0.0);
                  }
                }
                silentRunFrames += frames;
              }
            } finally {
              ComHelper.Check(reader.ReleaseBuffer(frames));
            }
            ComHelper.Check(reader.GetNextPacketSize(out pending));
          }

          if (now >= show) {
            double wL = count == 0 ? 0 : Math.Sqrt(swL / count);
            double wR = count == 0 ? 0 : Math.Sqrt(swR / count);
            double cL = count == 0 ? 0 : Math.Sqrt(scL / count);
            double cR = count == 0 ? 0 : Math.Sqrt(scR / count);
            double loL = count == 0 ? 0 : Math.Sqrt(sloL / count);
            double loR = count == 0 ? 0 : Math.Sqrt(sloR / count);
            double hiL = count == 0 ? 0 : Math.Sqrt(shiL / count);
            double hiR = count == 0 ? 0 : Math.Sqrt(shiR / count);

            l += (wL - l) * (wL >= l ? .68 : .45);
            r += (wR - r) * (wR >= r ? .68 : .45);

            double panDir, panCore;
            bool selfFire, coreActive;
            analyzer.ComputeFrame(now, wL, wR, cL, cR, loL, loR, hiL, hiR, out panDir, out panCore, out selfFire, out coreActive);

            bool fbRequested = heartbeat.FbEnabled;
            bool needSpatial = StereoIpcProtocol.DesktopTrackingEnabled && fbRequested && !discreteSurroundActive;
            bool stereoOnly = !fbRequested;
            bool quiet = (stereoOnly ? Math.Max(wL, wR) : Math.Max(l, r)) < 0.0028;
            if (quiet) { l = r = 0; panSm = 0; }
            else if (selfFire) { panSm = 0; }
            else { panSm += (panDir - panSm) * 0.60; }

            int trackCnt = multiDecomp.AnalyzeAndTrack(now, Math.Max(wL, wR), selfFire, trackSnaps, analyzer.DiffuseFire, needSpatial);
            bool diffuseCast = multiDecomp.DiffuseCastMask;
            if (diffuseCast) { panSm = 0; }

            bool discreteConfirmed = false;
            int nativeFbCode = 0;
            double nativeFbConf = 0.0, nativeFbAngle = 0.0;
            if (surround.Enabled) {
              surround.ComputeBlock(now, count, selfFire || diffuseCast, trackCnt, out discreteConfirmed, out nativeFbCode, out nativeFbConf, out nativeFbAngle);
              surround.ResetBlock();
            }
            discreteSurroundActive = fbRequested && discreteConfirmed;

            publisher.Publish(
              quiet ? "quiet" : "live",
              l, r, panSm, panCore,
              Math.Max(cL, cR), Math.Max(loL, loR),
              selfFire, coreActive,
              trackCnt, trackSnaps,
              false,
              heartbeat.UsingShm,
              (quiet || !needSpatial) ? null : multiDecomp.CenterProbe,
              multiDecomp.AnalysisRate,
              stream,
              needSpatial,
              diffuseCast,
              discreteSurroundActive,
              quiet ? 0 : nativeFbCode,
              quiet ? 0.0 : nativeFbConf,
              quiet ? 0.0 : nativeFbAngle);

            swL = swR = scL = scR = sloL = sloR = shiL = shiR = 0;
            count = 0;
            // Maintain calibrated 33 ms cadence across all modes so MultiBandAnalyzer and nSub stay aligned.
            show = now - show <= 15 ? show + 33 : now + 33;
          }

          if (pending == 0) {
            int rem = (int)Math.Max(1, Math.Min(33, show - clock.ElapsedMilliseconds));
            if (eventDriven) packetEvent.WaitOne(rem);
            else sleeper.SleepMs(Math.Min(10, rem));
          }
        }
      } finally {
        try { if (running) client.Stop(); }
        catch (COMException) { }
        if (packetEvent != null) { try { packetEvent.Close(); } catch (Exception) { } }
        ComHelper.Release(reader);
        ComHelper.Release(client);
        ComHelper.Release(dev);
        if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
      }
    }
  }
}
