using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FairyStereo.Desktop.Com;

namespace FairyStereo.Tools {
  // Minimal read-only Windows WASAPI loopback recorder for the local binaural calibration wizard.
  // Reuses Desktop/Com/WasapiInterop.cs directly; writes standard 16-bit stereo PCM WAV.
  internal static class LoopbackCapture {
    static readonly Guid ClsidDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
    const uint StreamFlagLoopback = 0x00020000;

    static void WriteWavHeader(BinaryWriter w, int sampleRate, int dataBytes) {
      w.Write(Encoding.ASCII.GetBytes("RIFF"));
      w.Write(36 + dataBytes);
      w.Write(Encoding.ASCII.GetBytes("WAVE"));
      w.Write(Encoding.ASCII.GetBytes("fmt "));
      w.Write(16);
      w.Write((short)1);  // PCM
      w.Write((short)2);  // Stereo
      w.Write(sampleRate);
      w.Write(sampleRate * 4);
      w.Write((short)4);
      w.Write((short)16);
      w.Write(Encoding.ASCII.GetBytes("data"));
      w.Write(dataBytes);
    }

    static short ToInt16(double s) {
      if (double.IsNaN(s) || double.IsInfinity(s)) return 0;
      if (s > 1.0) s = 1.0;
      else if (s < -1.0) s = -1.0;
      return (short)Math.Round(s * 32767.0);
    }

    static int Main(string[] args) {
      if (args.Length < 2) {
        Console.Error.WriteLine("Usage: loopback_capture.exe <out.wav> <duration_sec>");
        return 2;
      }
      string outPath = Path.GetFullPath(args[0]);
      double durSec = double.Parse(args[1], CultureInfo.InvariantCulture);
      if (durSec <= 0.05 || durSec > 60.0) {
        Console.Error.WriteLine("Duration must be between 0.05 and 60 seconds.");
        return 2;
      }

      IMMDeviceEnumerator devices = null;
      IMMDevice dev = null;
      IAudioClient client = null;
      IAudioCaptureClient reader = null;
      IntPtr format = IntPtr.Zero;
      bool started = false;

      try {
        devices = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidDeviceEnumerator));
        ComHelper.Check(devices.GetDefaultAudioEndpoint(OutputChangeNotifier.RenderFlow, OutputChangeNotifier.MultimediaRole, out dev));
        object obj;
        Guid iid = typeof(IAudioClient).GUID;
        ComHelper.Check(dev.Activate(ref iid, 23, IntPtr.Zero, out obj));
        client = (IAudioClient)obj;
        ComHelper.Check(client.GetMixFormat(out format));

        AudioFormatSpec fmt = AudioFormatSpec.TryParse(format);
        if (fmt == null) {
          Console.Error.WriteLine("Unsupported default audio endpoint format.");
          return 3;
        }
        ComHelper.Check(client.Initialize(0, StreamFlagLoopback, 1000000, 0, format, IntPtr.Zero));
        iid = typeof(IAudioCaptureClient).GUID;
        ComHelper.Check(client.GetService(ref iid, out obj));
        reader = (IAudioCaptureClient)obj;
        ComHelper.Check(client.Start());
        started = true;

        int targetFrames = Math.Max(1, (int)Math.Round(durSec * fmt.SampleRate));
        var pcm = new short[targetFrames * 2];
        int writtenFrames = 0;
        double sumL = 0.0, sumR = 0.0, peak = 0.0;
        byte[] rawBuf = new byte[0];
        var sw = Stopwatch.StartNew();
        long timeoutMs = (long)Math.Ceiling(durSec * 1000.0) + 1500;

        while (writtenFrames < targetFrames && sw.ElapsedMilliseconds < timeoutMs) {
          uint pending;
          ComHelper.Check(reader.GetNextPacketSize(out pending));
          if (pending == 0) {
            // Note: WASAPI loopback delivers silence packets only while audio is rendering;
            // when the system endpoint is completely idle, advance silence frames in wall time.
            int elapsedFrames = (int)Math.Min(targetFrames, Math.Round(sw.Elapsed.TotalSeconds * fmt.SampleRate));
            if (elapsedFrames > writtenFrames + fmt.SampleRate / 20) {
              writtenFrames = elapsedFrames;
            }
            Thread.Sleep(5);
            continue;
          }
          while (pending != 0 && writtenFrames < targetFrames) {
            IntPtr data;
            uint frames, flags;
            ulong pos, qpc;
            ComHelper.Check(reader.GetBuffer(out data, out frames, out flags, out pos, out qpc));
            try {
              int take = (int)Math.Min((long)frames, targetFrames - writtenFrames);
              if ((flags & 2) == 0 && data != IntPtr.Zero) {
                int bytes = checked((int)frames * fmt.BlockAlign);
                if (rawBuf.Length < bytes) rawBuf = new byte[bytes];
                Marshal.Copy(data, rawBuf, 0, bytes);
                int chBytes = fmt.BitsPerSample / 8;
                for (int i = 0; i < take; i++) {
                  int off = i * fmt.BlockAlign;
                  double xl = 0.0, xr = 0.0;
                  if (fmt.IsDirectStereo) {
                    xl = AudioFormatSpec.ReadSample(rawBuf, off, fmt.BitsPerSample, fmt.IsFloat);
                    xr = AudioFormatSpec.ReadSample(rawBuf, off + chBytes, fmt.BitsPerSample, fmt.IsFloat);
                  } else {
                    for (int c = 0; c < fmt.Channels; c++) {
                      double s = AudioFormatSpec.ReadSample(rawBuf, off + c * chBytes, fmt.BitsPerSample, fmt.IsFloat);
                      xl += s * fmt.LeftMix[c];
                      xr += s * fmt.RightMix[c];
                    }
                  }
                  sumL += xl * xl;
                  sumR += xr * xr;
                  double pk = Math.Max(Math.Abs(xl), Math.Abs(xr));
                  if (pk > peak) peak = pk;
                  int idx = (writtenFrames + i) * 2;
                  pcm[idx] = ToInt16(xl);
                  pcm[idx + 1] = ToInt16(xr);
                }
              }
              writtenFrames += take;
            } finally {
              ComHelper.Check(reader.ReleaseBuffer(frames));
            }
            ComHelper.Check(reader.GetNextPacketSize(out pending));
          }
        }

        string parent = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        int dataBytes = targetFrames * 4;
        using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs)) {
          WriteWavHeader(bw, fmt.SampleRate, dataBytes);
          byte[] outBytes = new byte[dataBytes];
          Buffer.BlockCopy(pcm, 0, outBytes, 0, dataBytes);
          bw.Write(outBytes);
        }

        double rmsL = Math.Sqrt(sumL / Math.Max(1, targetFrames));
        double rmsR = Math.Sqrt(sumR / Math.Max(1, targetFrames));
        Console.WriteLine(string.Format(
          CultureInfo.InvariantCulture,
          "{{\"ok\":true,\"sample_rate\":{0},\"channels\":{1},\"frames\":{2},\"rms_l\":{3:F5},\"rms_r\":{4:F5},\"peak\":{5:F4} }}",
          fmt.SampleRate, fmt.Channels, targetFrames, rmsL, rmsR, peak));
        return 0;
      } catch (Exception ex) {
        Console.Error.WriteLine("LoopbackCapture error: " + ex.Message);
        return 1;
      } finally {
        if (started && client != null) { try { client.Stop(); } catch (Exception) { } }
        ComHelper.Release(reader);
        ComHelper.Release(client);
        ComHelper.Release(dev);
        ComHelper.Release(devices);
        if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
      }
    }
  }
}
