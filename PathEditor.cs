using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace OnScreenGifs;

// Drawing a manual movement path on screen:
//   click = add a point ("O"), right-click / Enter = finish, Backspace = undo, Esc = cancel.
//   Holding Ctrl keeps the next segment exactly horizontal or vertical.
//   A point on (or overlapping) the first point's "O" snaps to it, closes the path into a loop
//   and finishes. Only the first point does this.
// A dashed ASCII line follows the cursor from the last point.
//
// Kept cheap: clicks and keys are caught with low-level hooks (installed only while drawing),
// so there is no screen-sized window to redraw. Every finished segment is its own small,
// click-through window drawn once; only the live line redraws, at most once per frame, and its
// window is just the size of that line. Nothing here is saved; only the points are, by the caller.
static class PathEditor
{
    static Session? current;

    public static bool IsActive => current != null;

    // `done` gets the points (physical screen px, first = the overlay's center), or null if
    // cancelled, and whether the path was closed into a loop (the last point leads back to the first).
    public static void Start(OverlayWindow window, Action<List<PathPoint>?, bool> done)
    {
        current?.Cancel();
        var session = new Session(window, done);
        current = session.Ended ? null : session;
    }

    public static void CancelActive() => current?.Cancel();

    sealed class Session
    {
        readonly OverlayWindow target;
        readonly Action<List<PathPoint>?, bool> done;
        readonly List<PathPoint> points = new();
        readonly List<MarkWindow> marks = new(); // marks[i] draws point i (and the segment into it)
        readonly MarkWindow live = new();
        readonly Window hint;
        readonly Native.HookProc mouseProc, keyProc; // kept alive while hooked
        IntPtr mouseHook, keyHook;
        bool liveQueued;
        bool ctrlDown = (Native.GetAsyncKeyState(Native.VK_CONTROL) & 0x8000) != 0;
        bool ended;

        public Session(OverlayWindow target, Action<List<PathPoint>?, bool> done)
        {
            this.target = target;
            this.done = done;

            IntPtr hwnd = new WindowInteropHelper(target).Handle;
            Native.GetWindowRect(hwnd, out var rect);
            var start = new PathPoint { X = (rect.Left + rect.Right) / 2.0, Y = (rect.Top + rect.Bottom) / 2.0 };
            points.Add(start);
            var startMark = new MarkWindow();
            startMark.Draw(null, start);
            marks.Add(startMark);

            hint = MakeHint();
            target.Closed += OnTargetClosed;

            mouseProc = MouseHook;
            keyProc = KeyHook;
            IntPtr module = Native.GetModuleHandle(null);
            mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, module, 0);
            keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, keyProc, module, 0);
            if (mouseHook == IntPtr.Zero)
            {
                OverlayManager.Log("Could not start drawing the path (mouse hook failed).");
                Cancel();
                return;
            }
            UpdateLive();
            OverlayManager.Log($"Drawing a path for {target.Key}: click to add points (Ctrl = straight line), right-click or Enter to finish, " +
                "Backspace to undo, Esc to cancel.");
        }

        public bool Ended => ended;

        public void Cancel() => End(null, false);

        void Finish() => End(points.Count >= 2 ? new List<PathPoint>(points) : null, false);

        void End(List<PathPoint>? result, bool loop)
        {
            if (ended) return;
            ended = true;
            if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
            if (keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(keyHook);
            mouseHook = keyHook = IntPtr.Zero;
            target.Closed -= OnTargetClosed;
            foreach (var mark in marks) mark.Close();
            live.Close();
            hint.Close();
            if (current == this) current = null;
            done(result, loop);
        }

        void OnTargetClosed(object? sender, EventArgs e) => Cancel();

        // The cursor position; with Ctrl held, snapped so the segment from the last point is
        // straight along the screen's x or y axis, whichever is closer to where the mouse is.
        // On the first point's "O" (with or without Ctrl), it snaps to the first point: `closes`.
        PathPoint? NextPoint(out bool closes)
        {
            closes = false;
            if (!Native.GetCursorPos(out var p)) return null;
            var raw = new PathPoint { X = p.X, Y = p.Y };
            var point = new PathPoint { X = p.X, Y = p.Y };
            if (ctrlDown)
            {
                var last = points[^1];
                if (Math.Abs(point.X - last.X) >= Math.Abs(point.Y - last.Y)) point.Y = last.Y; // horizontal
                else point.X = last.X;                                                          // vertical
            }
            if (points.Count >= 2 && (OnStart(raw) || OnStart(point)))
            {
                closes = true;
                return new PathPoint { X = points[0].X, Y = points[0].Y };
            }
            return point;
        }

        // Whether a new point's "O" would touch the first point's "O".
        bool OnStart(PathPoint p)
        {
            double size = MarkWindow.DotSize * VisualTreeHelper.GetDpi(marks[0]).DpiScaleX;
            return Math.Abs(p.X - points[0].X) < size && Math.Abs(p.Y - points[0].Y) < size;
        }

        void AddPoint()
        {
            if (ended || NextPoint(out bool closes) is not { } point) return;
            if (closes)
            {
                End(new List<PathPoint>(points), true);
                return;
            }
            var mark = new MarkWindow();
            mark.Draw(points[^1], point);
            points.Add(point);
            marks.Add(mark);
            UpdateLive();
        }

        void Undo()
        {
            if (ended || points.Count <= 1) return; // the start point stays
            points.RemoveAt(points.Count - 1);
            marks[^1].Close();
            marks.RemoveAt(marks.Count - 1);
            UpdateLive();
        }

        // Mouse moves can come faster than the screen refreshes: redraw once per frame at most.
        void QueueLive()
        {
            if (liveQueued) return;
            liveQueued = true;
            live.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                liveQueued = false;
                UpdateLive();
            });
        }

        void UpdateLive()
        {
            if (ended || NextPoint(out _) is not { } point) return;
            live.Draw(points[^1], point, dotAtEnd: false);
        }

        IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
        {
            try { return MouseHookCore(code, wParam, lParam); }
            catch (Exception ex)
            {
                OverlayManager.Log($"Path drawing error: {ex.Message}");
                return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            }
        }

        IntPtr MouseHookCore(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && !ended)
            {
                switch ((int)wParam)
                {
                    case Native.WM_MOUSEMOVE:
                        QueueLive();
                        break;
                    case Native.WM_LBUTTONDOWN:
                        live.Dispatcher.BeginInvoke(AddPoint);
                        return (IntPtr)1; // swallow, so the click doesn't reach the app below
                    case Native.WM_LBUTTONUP:
                    case Native.WM_RBUTTONDOWN:
                        return (IntPtr)1;
                    case Native.WM_RBUTTONUP:
                        live.Dispatcher.BeginInvoke(Finish);
                        return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        IntPtr KeyHook(int code, IntPtr wParam, IntPtr lParam)
        {
            try { return KeyHookCore(code, wParam, lParam); }
            catch (Exception ex)
            {
                OverlayManager.Log($"Path drawing error: {ex.Message}");
                return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            }
        }

        IntPtr KeyHookCore(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && !ended)
            {
                int vk = Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode
                int msg = (int)wParam;
                bool down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
                if (vk is Native.VK_CONTROL or Native.VK_LCONTROL or Native.VK_RCONTROL)
                {
                    // Track it here: the system key state isn't updated until the hook returns.
                    if (ctrlDown != down)
                    {
                        ctrlDown = down;
                        QueueLive(); // snap or unsnap the live line without waiting for a mouse move
                    }
                    return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
                }
                Action? action = vk switch
                {
                    Native.VK_RETURN => Finish,
                    Native.VK_ESCAPE => Cancel,
                    Native.VK_BACK => Undo,
                    _ => null,
                };
                if (action != null)
                {
                    if (down) live.Dispatcher.BeginInvoke(action);
                    return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        Window MakeHint() => MarkWindow.ShowHint(
            $"Path for {target.Key}:  click = add point   ·   Ctrl = straight line   ·   click the first O = close loop   ·   right-click / Enter = finish   ·   " +
            "Backspace = undo   ·   Esc = cancel");
    }
}

// A small click-through window that draws one ASCII segment "- - - -" from A to B, and an "O"
// at B. Positioned and sized in physical pixels to just fit what it draws.
sealed class MarkWindow : Window
{
    public const double DotSize = 20; // DIPs, the "O" box
    const int Pad = 16;           // physical px around the drawing
    const double FontPx = 15;     // DIPs
    static readonly Brush Back = Frozen(new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)));
    static readonly FontFamily Mono = new("Consolas");

    readonly Canvas canvas = new();
    PathPoint? from;
    PathPoint to = new();
    bool dotAtEnd = true;
    int left, top, width, height;

    public MarkWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;
        Content = canvas;
        SourceInitialized += (_, _) => MakeClickThrough(this);
    }

    // A segment from `from` (if any) to `to`, with an "O" at `to` if asked. Physical px.
    public void Draw(PathPoint? from, PathPoint to, bool dotAtEnd = true)
    {
        this.from = from;
        this.to = to;
        this.dotAtEnd = dotAtEnd;
        double minX = Math.Min(to.X, from?.X ?? to.X), maxX = Math.Max(to.X, from?.X ?? to.X);
        double minY = Math.Min(to.Y, from?.Y ?? to.Y), maxY = Math.Max(to.Y, from?.Y ?? to.Y);
        left = (int)Math.Floor(minX) - Pad;
        top = (int)Math.Floor(minY) - Pad;
        width = (int)Math.Ceiling(maxX) + Pad - left;
        height = (int)Math.Ceiling(maxY) + Pad - top;
        Place();
    }

    // The window may land on a monitor with another scale; WPF then resizes it, so put it back.
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Place();
    }

    void Place()
    {
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, left, top, width, height, Native.SWP_NOACTIVATE);
        Rebuild();
        if (!IsVisible) Show();
    }

    void Rebuild()
    {
        canvas.Children.Clear();
        var dpi = VisualTreeHelper.GetDpi(this);
        Point ToDip(PathPoint p) => new((p.X - left) / dpi.DpiScaleX, (p.Y - top) / dpi.DpiScaleY);

        Point b = ToDip(to);
        if (from != null)
        {
            Point a = ToDip(from);
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            if (length >= 1)
            {
                double lineHeight = FontPx + 2;
                var dashes = new TextBlock
                {
                    Text = new string('-', 1) + string.Concat(System.Linq.Enumerable.Repeat(" -", (int)(length / 4) + 1)),
                    Width = length,
                    Height = lineHeight,
                    FontFamily = Mono,
                    FontSize = FontPx,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    Background = Back,
                    TextWrapping = TextWrapping.NoWrap,
                    ClipToBounds = true,
                    LineHeight = lineHeight,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    RenderTransformOrigin = new Point(0, 0.5),
                    RenderTransform = new RotateTransform(Math.Atan2(dy, dx) * 180 / Math.PI),
                };
                Canvas.SetLeft(dashes, a.X);
                Canvas.SetTop(dashes, a.Y - lineHeight / 2);
                canvas.Children.Add(dashes);
            }
        }
        if (dotAtEnd)
        {
            const double size = DotSize;
            var dot = new TextBlock
            {
                Text = "O",
                Width = size,
                Height = size,
                FontFamily = Mono,
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                Background = Back,
                TextAlignment = TextAlignment.Center,
                LineHeight = size,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            };
            Canvas.SetLeft(dot, b.X - size / 2);
            Canvas.SetTop(dot, b.Y - size / 2);
            canvas.Children.Add(dot);
        }
    }

    // A click-through text bar at the top of the primary monitor's work area. Close it when done.
    public static Window ShowHint(string text)
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            IsHitTestVisible = false,
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 5, 10, 5),
                Child = new TextBlock { Foreground = Brushes.White, FontSize = 13, Text = text },
            },
        };
        window.SourceInitialized += (_, _) => MakeClickThrough(window);
        window.Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            window.Left = area.Left + (area.Width - window.ActualWidth) / 2;
            window.Top = area.Top + 12;
        };
        window.Left = -10000; // off screen until measured
        window.Show();
        return window;
    }

    public static void MakeClickThrough(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        int style = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE,
            style | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
    }

    static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}

static class Native
{
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    public const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;
    public static readonly IntPtr HWND_TOPMOST = new(-1);

    public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    public const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202,
        WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205;
    public const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    public const int VK_BACK = 0x08, VK_RETURN = 0x0D, VK_ESCAPE = 0x1B,
        VK_CONTROL = 0x11, VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
    const uint MONITORINFOF_PRIMARY = 1;

    // Device is Windows' name for the display ("\\.\DISPLAY1"); it identifies a monitor in the settings.
    // Scale = the monitor's display scale (1.25 at 125%).
    public sealed record Monitor(string Device, RECT Bounds, RECT Work, bool Primary, double Scale)
    {
        public string ShortName => Device.StartsWith(@"\\.\", StringComparison.Ordinal) ? Device[4..] : Device;
    }

    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern IntPtr GetTopWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);

    // Every connected monitor, left to right, in physical px. Work = the screen minus the taskbar.
    public static List<Monitor> Monitors()
    {
        var list = new List<Monitor>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, ref _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                double scale = 1;
                try
                {
                    if (GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX > 0) scale = dpiX / 96.0;
                }
                catch (Exception) { } // shcore missing: assume 100%
                list.Add(new Monitor(info.szDevice ?? "", info.rcMonitor, info.rcWork, (info.dwFlags & MONITORINFOF_PRIMARY) != 0, scale));
            }
            return true;
        }, IntPtr.Zero);
        list.Sort((a, b) => a.Bounds.Left != b.Bounds.Left ? a.Bounds.Left.CompareTo(b.Bounds.Left) : a.Bounds.Top.CompareTo(b.Bounds.Top));
        return list;
    }
}
