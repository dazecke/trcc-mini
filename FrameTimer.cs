using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// One auto-reset timer per playback. A negative due time uses 100-ns relative units.
internal sealed class FrameTimer : IDisposable
{
    private readonly TimerHandle timer;
    private readonly WaitHandle[] waits, fallback;

    internal FrameTimer(WaitHandle stop, WaitHandle changed, bool highResolution)
    {
        fallback = changed == null ? new[] { stop } : new[] { stop, changed };
        SafeWaitHandle handle = CreateWaitableTimerEx(IntPtr.Zero, null, highResolution ? 2U : 0U, 0x100002);
        if (handle.IsInvalid && highResolution)
        {
            handle.Dispose();
            handle = CreateWaitableTimerEx(IntPtr.Zero, null, 0, 0x100002);
        }
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return;
        }
        try
        {
            timer = new TimerHandle(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        waits = changed == null ? new[] { stop, timer } : new[] { stop, changed, timer };
    }

    internal bool WaitUntil(long timestamp)
    {
        bool changed;
        return WaitUntil(timestamp, out changed);
    }

    internal bool WaitUntil(long timestamp, out bool changed)
    {
        changed = false;
        long remaining = timestamp - Stopwatch.GetTimestamp();
        if (remaining <= 0) return false;
        if (timer != null)
        {
            long due = -Math.Max(1, (remaining * TimeSpan.TicksPerSecond + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
            if (SetWaitableTimer(timer.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                int signaled = WaitHandle.WaitAny(waits);
                changed = fallback.Length == 2 && signaled == 1;
                return signaled == 0;
            }
        }
        int milliseconds = (int)((remaining * 1000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
        int result = WaitHandle.WaitAny(fallback, milliseconds);
        changed = result == 1;
        return result == 0;
    }

    public void Dispose() { if (timer != null) timer.Dispose(); }

    private sealed class TimerHandle : WaitHandle
    {
        internal TimerHandle(SafeWaitHandle handle) { SafeWaitHandle = handle; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
        IntPtr completion, IntPtr argument, bool resume);
}
