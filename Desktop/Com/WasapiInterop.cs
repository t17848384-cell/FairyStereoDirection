using System;
using System.Runtime.InteropServices;
using System.Threading;

// WASAPI stays on the capture thread. The watchdog owns a separate enumerator.
// COM callbacks never block,
// open devices, touch files or retain native string pointers.
[ComVisible(true), Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IStereoEndpointEvents {
  [PreserveSig] int OnDeviceStateChanged(IntPtr id, uint state);
  [PreserveSig] int OnDeviceAdded(IntPtr id);
  [PreserveSig] int OnDeviceRemoved(IntPtr id);
  [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, IntPtr id);
  [PreserveSig] int OnPropertyValueChanged(IntPtr id, StereoPropertyKey key);
}

[StructLayout(LayoutKind.Sequential)]
public struct StereoPropertyKey {
  public Guid format;
  public uint property;
}

namespace FairyStereo.Desktop.Com {
  [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  internal interface IMMDeviceEnumerator {
    [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IntPtr result);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    [PreserveSig] int RegisterEndpointNotificationCallback(IStereoEndpointEvents events);
    [PreserveSig] int UnregisterEndpointNotificationCallback(IStereoEndpointEvents events);
  }

  [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  internal interface IMMDevice {
    [PreserveSig] int Activate(ref Guid id, uint context, IntPtr args, [MarshalAs(UnmanagedType.IUnknown)] out object client);
    [PreserveSig] int OpenPropertyStore(int mode, out IntPtr store);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
  }

  [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  internal interface IAudioClient {
    [PreserveSig] int Initialize(int mode, uint flags, long duration, long periodicity, IntPtr format, IntPtr session);
    [PreserveSig] int GetBufferSize(out uint v);
    [PreserveSig] int GetStreamLatency(out long v);
    [PreserveSig] int GetCurrentPadding(out uint v);
    [PreserveSig] int IsFormatSupported(int mode, IntPtr format, out IntPtr nearest);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long d, out long m);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr e);
    [PreserveSig] int GetService(ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object service);
  }

  [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  internal interface IAudioCaptureClient {
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong qpc);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
  }

  [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
  internal sealed class OutputChangeNotifier : IStereoEndpointEvents {
    public const int RenderFlow = 0;
    public const int MultimediaRole = 1;
    int pending;

    public int OnDeviceStateChanged(IntPtr id, uint state) { return 0; }
    public int OnDeviceAdded(IntPtr id) { return 0; }
    public int OnDeviceRemoved(IntPtr id) { return 0; }
    public int OnPropertyValueChanged(IntPtr id, StereoPropertyKey key) { return 0; }

    public int OnDefaultDeviceChanged(int flow, int role, IntPtr id) {
      // A null ID also matters: Windows just lost its last default output.
      if (flow == RenderFlow && role == MultimediaRole) Interlocked.Exchange(ref pending, 1);
      return 0;
    }

    public bool Take() { return Interlocked.Exchange(ref pending, 0) != 0; }
  }

  internal sealed class AudioFormatSpec {
    public int SampleRate;
    public int Channels;
    public int BitsPerSample;
    public int BlockAlign;
    public bool IsFloat;
    public double[] LeftMix;
    public double[] RightMix;
    public bool IsDirectStereo;
    // Per-channel Gerzon speaker geometry for discrete 4.0 / 5.1 / 7.1 surround detection
    public double[] SpeakerSin;
    public double[] SpeakerCos;
    public bool[] UseInVector;
    public bool[] IsFront;
    public bool[] IsRear;
    public bool HasDiscreteRear;
    public int IdxFL = -1, IdxFR = -1, IdxBL = -1, IdxBR = -1;

    static readonly Guid SubtypePcm = new Guid("00000001-0000-0010-8000-00AA00389B71");
    static readonly Guid SubtypeFloat = new Guid("00000003-0000-0010-8000-00AA00389B71");

    // Standard Windows speaker channel mask bits
    const uint SpeakerFL = 0x1;
    const uint SpeakerFR = 0x2;
    const uint SpeakerFC = 0x4;
    const uint SpeakerLFE = 0x8;
    const uint SpeakerBL = 0x10;
    const uint SpeakerBR = 0x20;
    const uint SpeakerFLC = 0x40;
    const uint SpeakerFRC = 0x80;
    const uint SpeakerBC = 0x100;
    const uint SpeakerSL = 0x200;
    const uint SpeakerSR = 0x400;

    public static AudioFormatSpec TryParse(IntPtr format) {
      if (format == IntPtr.Zero) return null;
      int tag = (ushort)Marshal.ReadInt16(format, 0);
      int channels = (ushort)Marshal.ReadInt16(format, 2);
      int sampleRate = Marshal.ReadInt32(format, 4);
      int align = (ushort)Marshal.ReadInt16(format, 12);
      int bits = (ushort)Marshal.ReadInt16(format, 14);
      if (sampleRate <= 0 || channels < 2 || channels > 8) return null;
      if (tag == 65534 && (ushort)Marshal.ReadInt16(format, 16) < 22) return null;

      Guid subtype = tag == 65534
        ? (Guid)Marshal.PtrToStructure(IntPtr.Add(format, 24), typeof(Guid))
        : Guid.Empty;
      bool isFloat = tag == 3 || subtype == SubtypeFloat;
      bool isPcm = tag == 1 || subtype == SubtypePcm;
      if (!(isPcm || isFloat)) return null;
      if (isFloat ? bits != 32 : (bits != 16 && bits != 24 && bits != 32)) return null;
      if (align != channels * (bits / 8)) return null;

      uint mask = tag == 65534 ? (uint)Marshal.ReadInt32(format, 20) : 0u;
      var spec = new AudioFormatSpec {
        SampleRate = sampleRate,
        Channels = channels,
        BitsPerSample = bits,
        BlockAlign = align,
        IsFloat = isFloat
      };
      if (!BuildDownmixMatrix(channels, mask, spec)) return null;
      return spec;
    }

    public static bool BuildDownmixMatrix(int channels, uint channelMask, out double[] leftMix, out double[] rightMix, out bool directStereo) {
      var tmp = new AudioFormatSpec { Channels = channels };
      bool ok = BuildDownmixMatrix(channels, channelMask, tmp);
      leftMix = tmp.LeftMix;
      rightMix = tmp.RightMix;
      directStereo = tmp.IsDirectStereo;
      return ok;
    }

    public static bool BuildDownmixMatrix(int channels, uint channelMask, AudioFormatSpec spec) {
      spec.LeftMix = null;
      spec.RightMix = null;
      spec.IsDirectStereo = false;
      spec.HasDiscreteRear = false;
      spec.IdxFL = spec.IdxFR = spec.IdxBL = spec.IdxBR = -1;
      if (channels < 2 || channels > 8) return false;

      spec.SpeakerSin = new double[channels];
      spec.SpeakerCos = new double[channels];
      spec.UseInVector = new bool[channels];
      spec.IsFront = new bool[channels];
      spec.IsRear = new bool[channels];

      if (channels == 2) {
        if (channelMask != 0 && channelMask != (SpeakerFL | SpeakerFR)) return false;
        spec.LeftMix = new double[] { 1.0, 0.0 };
        spec.RightMix = new double[] { 0.0, 1.0 };
        spec.IsDirectStereo = true;
        return true;
      }

      // Support standard 4.0 / 5.1 / 7.1 endpoints via ITU-R BS.775 stereo downmix
      // (excluding LFE) and record speaker azimuth vectors for native Gerzon 360 detection.
      double[] leftMix = new double[channels];
      double[] rightMix = new double[channels];

      uint effectiveMask = channelMask;
      if (effectiveMask == 0) {
        if (channels == 4) effectiveMask = SpeakerFL | SpeakerFR | SpeakerBL | SpeakerBR;
        else if (channels == 6) effectiveMask = SpeakerFL | SpeakerFR | SpeakerFC | SpeakerLFE | SpeakerBL | SpeakerBR;
        else if (channels == 8) effectiveMask = SpeakerFL | SpeakerFR | SpeakerFC | SpeakerLFE | SpeakerBL | SpeakerBR | SpeakerSL | SpeakerSR;
        else return false;
      }

      // Detect 5.1 Side layout (0x60F: FL|FR|FC|LFE|SL|SR, no BL/BR): ITU places SL/SR at +/-110 deg.
      bool sideAsRear51 = channels == 6
        && (effectiveMask & (SpeakerBL | SpeakerBR | SpeakerBC)) == 0
        && (effectiveMask & (SpeakerSL | SpeakerSR)) == (SpeakerSL | SpeakerSR);

      const double CenterGain = 0.7071067811865475;
      const double SurroundGain = 0.7071067811865475;
      const double Deg2Rad = Math.PI / 180.0;
      int ch = 0;
      double sumL = 0, sumR = 0;
      bool hasL = false, hasR = false, hasFront = false, hasRear = false;

      for (int bit = 0; bit < 32 && ch < channels; bit++) {
        uint flag = 1u << bit;
        if ((effectiveMask & flag) == 0) continue;
        double azDeg = double.NaN;
        switch (flag) {
          case SpeakerFL:
            leftMix[ch] = 1.0; hasL = true; hasFront = true; spec.IsFront[ch] = true; spec.IdxFL = ch; azDeg = -30.0; break;
          case SpeakerFR:
            rightMix[ch] = 1.0; hasR = true; hasFront = true; spec.IsFront[ch] = true; spec.IdxFR = ch; azDeg = 30.0; break;
          case SpeakerFC:
            leftMix[ch] = CenterGain; rightMix[ch] = CenterGain; hasFront = true; spec.IsFront[ch] = true; azDeg = 0.0; break;
          case SpeakerBC:
            leftMix[ch] = CenterGain; rightMix[ch] = CenterGain; hasRear = true; spec.IsRear[ch] = true; azDeg = 180.0; break;
          case SpeakerBL:
            leftMix[ch] = SurroundGain; hasL = true; hasRear = true; spec.IsRear[ch] = true; spec.IdxBL = ch; azDeg = -135.0; break;
          case SpeakerBR:
            rightMix[ch] = SurroundGain; hasR = true; hasRear = true; spec.IsRear[ch] = true; spec.IdxBR = ch; azDeg = 135.0; break;
          case SpeakerSL:
            leftMix[ch] = SurroundGain; hasL = true;
            if (sideAsRear51) { hasRear = true; spec.IsRear[ch] = true; spec.IdxBL = ch; azDeg = -110.0; }
            else { azDeg = -90.0; }
            break;
          case SpeakerSR:
            rightMix[ch] = SurroundGain; hasR = true;
            if (sideAsRear51) { hasRear = true; spec.IsRear[ch] = true; spec.IdxBR = ch; azDeg = 110.0; }
            else { azDeg = 90.0; }
            break;
          case SpeakerFLC:
            leftMix[ch] = SurroundGain; hasL = true; hasFront = true; spec.IsFront[ch] = true; azDeg = -15.0; break;
          case SpeakerFRC:
            rightMix[ch] = SurroundGain; hasR = true; hasFront = true; spec.IsFront[ch] = true; azDeg = 15.0; break;
          case SpeakerLFE:
          default:
            break;
        }
        if (!double.IsNaN(azDeg)) {
          spec.UseInVector[ch] = true;
          spec.SpeakerSin[ch] = Math.Sin(azDeg * Deg2Rad);
          spec.SpeakerCos[ch] = Math.Cos(azDeg * Deg2Rad);
        }
        sumL += leftMix[ch];
        sumR += rightMix[ch];
        ch++;
      }

      if (ch != channels || !hasL || !hasR || sumL <= 0 || sumR <= 0) return false;
      double norm = Math.Max(1.0, Math.Max(sumL, sumR));
      if (norm > 1.0) {
        double inv = 1.0 / norm;
        for (int i = 0; i < channels; i++) {
          leftMix[i] *= inv;
          rightMix[i] *= inv;
        }
      }
      spec.LeftMix = leftMix;
      spec.RightMix = rightMix;
      // An assumed channel order is usable for downmix, never as evidence
      // of discrete rear speakers.
      spec.HasDiscreteRear = channelMask != 0 && hasFront && hasRear;
      return true;
    }

    public static double ReadSample(byte[] b, int p, int bits, bool floats) {
      switch (bits) {
        case 16: return BitConverter.ToInt16(b, p) * (1.0 / 32768.0);
        case 24:
          int v = b[p] | (b[p + 1] << 8) | (b[p + 2] << 16);
          return ((v << 8) >> 8) * (1.0 / 8388608.0);
        case 32:
          if (!floats) return BitConverter.ToInt32(b, p) * (1.0 / 2147483648.0);
          float f = BitConverter.ToSingle(b, p);
          if (float.IsNaN(f) || float.IsInfinity(f)) return 0.0;
          return f < -1.0f ? -1.0 : (f > 1.0f ? 1.0 : (double)f);
        default: return 0.0;
      }
    }
  }

  internal static class ComHelper {
    public static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    public static void Release(object o) { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }
  }
}
