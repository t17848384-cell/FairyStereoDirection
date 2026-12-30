using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace FairyStereo.Desktop.Runtime {
  // Uses Win10 1803+ CREATE_WAITABLE_TIMER_HIGH_RESOLUTION for sub-millisecond sleep precision
  // without altering the global Windows system timer tick rate (unlike timeBeginPeriod).
  internal sealed class HighResSleeper : IDisposable {
    const uint CreateWaitableTimerManualReset = 0x00000001;
    const uint CreateWaitableTimerHighResolution = 0x00000002;
    const uint TimerAllAccess = 0x001F0003;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, string lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetWaitableTimer(IntPtr hTimer, ref long pDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    IntPtr handle;
    public bool IsHighResolution { get; private set; }

    public HighResSleeper() {
      try {
        handle = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerManualReset | CreateWaitableTimerHighResolution, TimerAllAccess);
        if (handle != IntPtr.Zero) {
          IsHighResolution = true;
        } else {
          handle = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerManualReset, TimerAllAccess);
        }
      } catch (Exception) {
        handle = IntPtr.Zero;
      }
    }

    public void SleepMs(int milliseconds) {
      if (milliseconds <= 0) return;
      if (handle != IntPtr.Zero) {
        long due = -(long)milliseconds * 10000L; // relative 100-ns ticks
        if (SetWaitableTimer(handle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) {
          WaitForSingleObject(handle, (uint)(milliseconds + 50));
          return;
        }
      }
      Thread.Sleep(milliseconds);
    }

    public void Dispose() {
      if (handle != IntPtr.Zero) {
        try { CloseHandle(handle); } catch (Exception) { }
        handle = IntPtr.Zero;
      }
    }
  }
}
