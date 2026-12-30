using FairyStereo.Ipc;

namespace FairyStereoWidget {
  // Pure, XAML-independent telemetry freshness and stream-change policy.
  internal static class StereoStatus {
    public static int Code(string state) {
      return StereoIpcProtocol.StateToCode(state);
    }

    public static bool Accept(long now, long stamp, int code, bool fromFile, double left, double right, double pan) {
      // Device retries run every 450/650 ms. A 350 ms deadline on those states
      // would flash a stale-data warning during every retry.
      int limit = code == StereoIpcProtocol.StateUnsupported || code == StereoIpcProtocol.StateError
        ? 1200
        : (fromFile ? 650 : 350);
      return stamp > now - limit && stamp <= now + 100
        && left >= 0 && left <= 1
        && right >= 0 && right <= 1
        && pan >= -1 && pan <= 1;
    }

    public static bool NewStream(int flags, ref int current) {
      int stream = flags >> 8;
      if (stream <= 0 || current == stream) return false;
      current = stream;
      return true;
    }

    public static string Message(int code) {
      return code == StereoIpcProtocol.StateUnsupported
        ? "不支持当前输出格式"
        : code == StereoIpcProtocol.StateSwitching
          ? "正在切换输出…"
          : "等待音频输出";
    }
  }
}
