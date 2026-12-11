using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace OnScreenGifs;

// One background thread that wakes, with ~1 ms precision, exactly when the next GIF frame is
// due, and asks that player's UI thread to show it. WPF then redraws only when a frame really
// changes, instead of every monitor refresh, which matters for transparent windows (each redraw
// of those costs CPU). The new frame still appears on the next vsync.
static class FrameClock
{
    static readonly object Gate = new();
    static readonly List<AnimationPlayer> Players = new();
    static readonly AutoResetEvent Changed = new(false);
    static Thread? thread;

    public static void Add(AnimationPlayer player)
    {
        lock (Gate)
        {
            if (!Players.Contains(player)) Players.Add(player);
            if (thread == null)
            {
                thread = new Thread(Run) { IsBackground = true, Name = "FrameClock", Priority = ThreadPriority.AboveNormal };
                thread.Start();
            }
        }
        Changed.Set();
    }

    public static void Remove(AnimationPlayer player)
    {
        lock (Gate) Players.Remove(player);
    }

    // A player's due time changed.
    public static void Notify() => Changed.Set();

    static void Run()
    {
        using var timer = new HighResolutionTimer();
        var waits = new WaitHandle[] { timer, Changed };
        while (true)
        {
            long now = Stopwatch.GetTimestamp();
            long earliest = long.MaxValue;
            lock (Gate)
            {
                foreach (var player in Players)
                {
                    if (player.TickQueued) continue;
                    long due = player.DueTimestamp;
                    if (due <= now)
                    {
                        player.TickQueued = true;
                        player.Dispatcher.BeginInvoke(DispatcherPriority.Render, player.TickAction);
                    }
                    else if (due < earliest)
                    {
                        earliest = due;
                    }
                }
            }

            if (earliest == long.MaxValue)
            {
                Changed.WaitOne();
            }
            else
            {
                timer.Start(earliest - now);
                WaitHandle.WaitAny(waits);
            }
        }
    }

    // A Windows waitable timer. The high-resolution flag (Windows 10 1803+) gives about 1 ms
    // precision without raising the timer resolution of the whole system.
    sealed class HighResolutionTimer : WaitHandle
    {
        const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
        const uint TIMER_ALL_ACCESS = 0x1F0003;

        public HighResolutionTimer()
        {
            IntPtr handle = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (handle == IntPtr.Zero) handle = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Could not create a timer.");
            SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
        }

        public void Start(long stopwatchTicks)
        {
            // Negative = relative time, in 100 ns units.
            long due = -Math.Max(1, (long)(stopwatchTicks * (10_000_000.0 / Stopwatch.Frequency)));
            SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period,
            IntPtr completionRoutine, IntPtr argument, bool resume);
    }
}
