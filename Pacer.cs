using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PixPlane;

/// <summary>
///     Waits until the next datagram is due. At ~80 Mbit/s that is every ~0.14 ms, far below the 1 ms
///     <see cref="Thread.Sleep(int)" /> can do, so the sender used to spin: about one CPU core per panel while
///     a frame goes out. On Linux it sleeps with <c>clock_nanosleep</c> instead, with the thread's timer slack
///     set to 1 us so the kernel wakes it on time. A late wake-up only delays that one datagram: the deadlines
///     are absolute, so the rate stays. Elsewhere (Windows dev machines), or with PIXPLANE_SPIN_PACING=1, it
///     spins as before.
/// </summary>
internal static class Pacer
{
    private const int ClockMonotonic = 1;
    private const int PrSetTimerSlack = 29;
    private const double MinSleepSec = 0.000_010;   // shorter waits are not worth a syscall

    [ThreadStatic] private static bool _slackSet;

    /// <summary>True when this process sleeps between datagrams instead of spinning.</summary>
    public static bool Sleeps { get; } = Probe();

    public static void WaitUntil(Stopwatch sw, double deadlineSec)
    {
        var wait = deadlineSec - sw.Elapsed.TotalSeconds;
        if (wait <= 0) return;
        if (Sleeps)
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

        if (wait > 0.0005)
            Thread.Sleep((int)((wait - 0.0003) * 1000)); // coarse
        while (sw.Elapsed.TotalSeconds < deadlineSec)
        {
        } // fine busy-wait
    }

    private static bool Probe()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PIXPLANE_SPIN_PACING") == "1") return false;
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
