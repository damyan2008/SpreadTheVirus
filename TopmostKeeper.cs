using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace OnScreenGifs;

// "Fullscreen overlay" mode: keeps the overlays above games and other windows that claim the top
// of the screen (borderless fullscreen, and most "fullscreen" games on Windows 10/11, which run
// with Fullscreen Optimizations and so are really borderless windows).
//
// No injection, nothing touches the game: it only re-stacks OUR windows at the top of the
// topmost band with plain SetWindowPos, right after the foreground window changes (a WinEvent,
// received out of context, i.e. in this process) and on a half-second check. It re-stacks only
// when another visible always-on-top window is actually above one of ours, so a game that leaves
// the overlays alone isn't disturbed. It cannot draw over true exclusive fullscreen, which only
// an in-game overlay (injection) can.
static class TopmostKeeper
{
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);
    static DispatcherTimer? timer;      // the regular check
    static DispatcherTimer? raiseAgain; // a second check shortly after the foreground changed
    static WinEventProc? eventProc;     // kept alive while hooked
    static IntPtr eventHook;

    public static bool Enabled { get; private set; }

    public static void SetEnabled(bool on)
    {
        if (Enabled == on) return;
        Enabled = on;
        var dispatcher = Application.Current.Dispatcher;
        if (on)
        {
            timer ??= new DispatcherTimer(Interval, DispatcherPriority.Background, (_, _) => Check(), dispatcher);
            raiseAgain ??= new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) =>
            {
                raiseAgain!.Stop();
                Check();
            }, dispatcher);
            raiseAgain.Stop(); // that constructor starts the timer
            timer.Start();
            eventProc ??= OnForegroundChanged;
            eventHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, eventProc,
                0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            Check();
        }
        else
        {
            timer?.Stop();
            raiseAgain?.Stop();
            if (eventHook != IntPtr.Zero) UnhookWinEvent(eventHook);
            eventHook = IntPtr.Zero;
        }
    }

    // Called by Windows. Nothing may escape from here: an exception in a native callback ends
    // the process instead of reaching WPF's error handler.
    static void OnForegroundChanged(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            Check();
            // A game that just came to the front often sets itself on top a moment later.
            raiseAgain?.Stop();
            raiseAgain?.Start();
        }
        catch (Exception ex)
        {
            OverlayManager.Log($"Fullscreen overlay error: {ex.Message}");
        }
    }

    static void Check()
    {
        if (!Enabled || Application.Current == null) return;
        // Overlays first, then the path-drawing marks and hint, so those end up above the overlays.
        var ours = Application.Current.Windows.OfType<Window>()
            .Where(w => w.Topmost && w.IsVisible)
            .OrderBy(w => w is OverlayWindow ? 0 : 1)
            .Select(w => new WindowInteropHelper(w).Handle)
            .Where(h => h != IntPtr.Zero)
            .ToList();
        if (ours.Count == 0 || !CoveredBySomeoneElse(ours)) return;
        foreach (IntPtr hwnd in ours)
            OverlayWindow.RestackQuietly(hwnd, Native.HWND_TOPMOST);
    }

    // Walks the z-order from the top: true if a visible, always-on-top window of another program
    // sits above any of ours.
    static bool CoveredBySomeoneElse(List<IntPtr> ours)
    {
        var set = new HashSet<IntPtr>(ours);
        int seen = 0;
        for (IntPtr h = Native.GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = Native.GetWindow(h, GW_HWNDNEXT))
        {
            if (set.Contains(h))
            {
                if (++seen == set.Count) return false;
                continue;
            }
            if ((Native.GetWindowLong(h, Native.GWL_EXSTYLE) & WS_EX_TOPMOST) == 0) return true; // ours are lower than the top band's end
            if (!Native.IsWindowVisible(h)) continue;
            if (Native.DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            if (!Native.GetWindowRect(h, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) continue;
            return true;
        }
        return false;
    }

    // --- Win32 ---------------------------------------------------------------

    const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    const uint WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;
    const uint GW_HWNDNEXT = 2;
    const int WS_EX_TOPMOST = 0x00000008;
    const int DWMWA_CLOAKED = 14;

    delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc proc,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
}
