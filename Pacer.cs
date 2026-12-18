using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PixPlane;

/// <summary>
///     Waits until the next datagram is due. At ~80 Mbit/s that is every ~0.14 ms, far below the 1 ms
///     <see cref="Thread.Sleep(int)" /> can do, so the sender used to spin: about one CPU core per panel while
///     a frame goes out. On Linux it sleeps with <c>clock_nanosleep</c> instead, with the thread's timer slack
///     set to 1 us so the kernel wakes it on time. A late wake-up only delays that one datagram: the deadlines
///     are absolute, so the rate stays.
///     Windows timers only wake about every 0.5 ms, so there the sender lets a few datagrams go out together
///     (<see cref="BurstSec" /> ahead of the schedule at most) and sleeps on a high-resolution waitable timer
///     in between. The panel's 100 Mbit/s link spreads such a group out again.
///     Without either, or with PIXPLANE_SPIN_PACING=1, it spins.
/// </summary>
internal static class Pacer
{
    private const int ClockMonotonic = 1;
    private const int PrSetTimerSlack = 29;
    private const double MinSleepSec = 0.000_010;   // shorter waits are not worth a syscall

    [ThreadStatic] private static bool _slackSet;

    private static readonly bool ForceSpin = Environment.GetEnvironmentVariable("PIXPLANE_SPIN_PACING") == "1";
    private static readonly bool NanoSleeps = Probe();
    private static readonly bool TimerSleeps = ProbeTimer();

    [ThreadStatic] private static WindowsTimer? _timer;

    /// <summary>True when this process sleeps between datagrams instead of spinning.</summary>
    public static bool Sleeps => NanoSleeps || TimerSleeps;

    /// <summary>How far datagrams may run ahead of the schedule before the sender sleeps. 0 = one by one.</summary>
    public static double BurstSec => TimerSleeps ? 0.001 : 0;

    /// <summary>
    ///     How long before the next datagram is due a sleep in the middle of a frame should end, so that a
    ///     timer that wakes late does not lower the rate.
    /// </summary>
    public static double WakeEarlySec => TimerSleeps ? 0.0005 : 0;

    public static void WaitUntil(Stopwatch sw, double deadlineSec)
    {
        var wait = deadlineSec - sw.Elapsed.TotalSeconds;
        if (wait <= 0) return;
        if (NanoSleeps)
        {
            if (!_slackSet)
            {
                _slackSet = true;
                try { _ = prctl(PrSetTimerSlack, 1000, 0, 0, 0); }
                catch (Exception) { }
            }

            if (wait < MinSleepSec) return;
            var ns = (long)(wait * 1_000_000_000.0);
            var ts = new Timespec { Sec = (nint)(ns / 1_000_000_000), Nsec = (nint)(ns % 1_000_000_000) };
            _ = clock_nanosleep(ClockMonotonic, 0, ref ts, IntPtr.Zero);   // EINTR: going out a bit early is fine
            return;
        }

        if (TimerSleeps && (_timer ??= new WindowsTimer()).Wait(wait)) return;

        if (wait > 0.0005)
            Thread.Sleep((int)((wait - 0.0003) * 1000)); // coarse
        while (sw.Elapsed.TotalSeconds < deadlineSec)
        {
        } // fine busy-wait
    }

    private static bool Probe()
    {
        if (!OperatingSystem.IsLinux() || ForceSpin) return false;
        try
        {
            var ts = new Timespec { Sec = 0, Nsec = 1 };
            return clock_nanosleep(ClockMonotonic, 0, ref ts, IntPtr.Zero) == 0;
        }
        catch (Exception)
        {
            return false;   // no libc to call: spin
        }
    }

    private static bool ProbeTimer()
    {
        if (!OperatingSystem.IsWindows() || ForceSpin) return false;
        try
        {
            using var timer = new WindowsTimer();
            return timer.Wait(0.0001);
        }
        catch (Exception)
        {
            return false;   // before Windows 10 1803: spin
        }
    }

    /// <summary>A high-resolution waitable timer (Windows 10 1803+), one per sending thread.</summary>
    private sealed class WindowsTimer : WaitHandle
    {
        private const uint HighResolution = 0x2;
        private const uint TimerAllAccess = 0x1F0003;

        public WindowsTimer() =>
            SafeWaitHandle = new SafeWaitHandle(
                CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, TimerAllAccess), true);

        public bool Wait(double seconds)
        {
            if (SafeWaitHandle.IsInvalid) return false;
            var due = -Math.Max(1, (long)(seconds * 10_000_000.0));   // negative = relative, 100 ns units
            return SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false) && WaitOne();
        }
    }

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

    [DllImport("kernel32", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr routine,
        IntPtr arg, [MarshalAs(UnmanagedType.Bool)] bool resume);

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint Sec;
        public nint Nsec;
    }

    [DllImport("libc", EntryPoint = "clock_nanosleep")]
    private static extern int clock_nanosleep(int clockId, int flags, ref Timespec request, IntPtr remain);

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
