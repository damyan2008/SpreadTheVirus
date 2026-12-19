using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace OnScreenGifs;

// The on-screen areas: one window per area, only while "Show areas" or area edit mode is on
// (nothing at all otherwise). Shown: click-through. Area edit mode: on top and clickable (drag
// to move, drag an edge or corner to resize, right-click for a menu); holding Ctrl makes them
// click-through, to reach whatever is under them.
sealed class AreaLayer
{
    readonly OverlayManager manager;
    readonly Dictionary<Area, AreaWindow> windows = new();
    readonly DispatcherTimer ctrlTimer;
    bool passThrough; // Ctrl is held in area edit mode

    public AreaLayer(OverlayManager manager)
    {
        this.manager = manager;
        // Polls the Ctrl key (no keyboard hook), only while area edit mode is on.
        ctrlTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        ctrlTimer.Tick += (_, _) => SetPassThrough((Native.GetAsyncKeyState(Native.VK_CONTROL) & 0x8000) != 0);
    }

    // Brings the windows in line with the areas and the modes.
    public void Refresh()
    {
        bool visible = manager.ShowAreas || manager.AreaEditMode;
        var wanted = visible ? manager.Areas.ToHashSet() : new HashSet<Area>();
        foreach (var area in windows.Keys.Where(a => !wanted.Contains(a)).ToList())
        {
            windows[area].Close();
            windows.Remove(area);
        }
        if (manager.AreaEditMode) { if (!ctrlTimer.IsEnabled) ctrlTimer.Start(); }
        else
        {
            ctrlTimer.Stop();
            passThrough = false;
        }
        foreach (var area in manager.Areas)
        {
            if (!visible) break;
            if (!windows.TryGetValue(area, out var window))
                windows[area] = window = new AreaWindow(area, manager);
            window.Update(manager.AreaEditMode, passThrough);
        }
    }

    void SetPassThrough(bool on)
    {
        if (on == passThrough || windows.Values.Any(w => w.IsDragging)) return; // not in the middle of a drag
        passThrough = on;
        foreach (var window in windows.Values) window.Update(manager.AreaEditMode, passThrough);
    }

    public void CloseAll()
    {
        ctrlTimer.Stop();
        foreach (var window in windows.Values) window.Close();
        windows.Clear();
    }
}

sealed class AreaWindow : Window
{
    const double EdgeGrip = 10; // DIPs from the border that resize instead of move

    [Flags] enum Edges { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }

    static readonly Color Green = Color.FromRgb(0x2E, 0xCC, 0x40), Red = Color.FromRgb(0xFF, 0x41, 0x36);
    static readonly Brush LabelBackground = Frozen(new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)));

    readonly Area area;
    readonly OverlayManager? manager; // null for the preview while drawing
    readonly Border box;
    readonly System.Windows.Shapes.Rectangle outline;
    readonly Border[] handles = new Border[4]; // corner grips, in area edit mode
    readonly TextBlock label;
    bool editable;
    int left, top, width, height;
    Edges dragEdges;
    bool dragging;
    Native.POINT dragStart;
    (int X, int Y, int W, int H) dragFrom;

    public AreaWindow(Area area, OverlayManager? manager)
    {
        this.area = area;
        this.manager = manager;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Title = "Area";

        outline = new System.Windows.Shapes.Rectangle { StrokeThickness = 2, IsHitTestVisible = false };
        label = new TextBlock
        {
            Foreground = Brushes.White,
            Background = LabelBackground,
            Padding = new Thickness(4, 1, 4, 1),
            FontSize = 11,
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        var grid = new Grid();
        grid.Children.Add(outline);
        for (int i = 0; i < 4; i++)
        {
            handles[i] = new Border
            {
                Width = 10,
                Height = 10,
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = i % 2 == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = i < 2 ? VerticalAlignment.Top : VerticalAlignment.Bottom,
                IsHitTestVisible = false,
            };
            grid.Children.Add(handles[i]);
        }
        grid.Children.Add(label);
        box = new Border { Child = grid };
        Content = box;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int style = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, style | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            ApplyClickThrough();
        };
        MouseMove += OnMouseMove;
        MouseLeftButtonDown += OnLeftDown;
        MouseLeftButtonUp += (_, _) => EndDrag();
        LostMouseCapture += (_, _) => EndDrag();
        MouseRightButtonUp += OnRightUp;
    }

    public bool IsDragging => dragging;

    // editing: area edit mode. passThrough: Ctrl held, so clicks go through to what's below.
    public void Update(bool editing, bool passThrough = false)
    {
        editable = editing && !passThrough && manager != null;
        bool keepIn = area.Kind == AreaKind.KeepIn;
        var color = keepIn ? Green : Red;
        byte fill = (byte)(area.Active ? (editable ? 70 : 40) : 15);
        // Clickable: the fill must not be fully transparent anywhere, or clicks fall through.
        box.Background = new SolidColorBrush(Color.FromArgb(Math.Max(fill, (byte)(editable ? 30 : 0)), color.R, color.G, color.B));
        var stroke = new SolidColorBrush(Color.FromArgb((byte)(area.Active ? 230 : 130), color.R, color.G, color.B));
        outline.Stroke = stroke;
        outline.StrokeThickness = editing ? 3 : 2;
        outline.StrokeDashArray = area.Active && !(editing && passThrough) ? null : new DoubleCollection { 4, 3 };
        foreach (var handle in handles)
        {
            handle.Background = stroke;
            handle.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        }
        string name = area.Name.Length > 0 ? area.Name : keepIn ? "Keep in" : "Avoid";
        label.Text = name + (area.Active ? "" : " (off)") +
                     (editable ? $"   {area.Width} × {area.Height}   ·   Ctrl = click through" : editing ? "   (click-through)" : "");
        Cursor = editable ? Cursors.SizeAll : null;
        ApplyClickThrough();
        Place(area.X, area.Y, area.Width, area.Height);
    }

    void ApplyClickThrough()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int style = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
        int wanted = editable ? style & ~Native.WS_EX_TRANSPARENT : style | Native.WS_EX_TRANSPARENT;
        if (wanted != style) Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, wanted);
    }

    // Physical px. A normal SetWindowPos that WPF sees, so its next redraw doesn't move it back.
    void Place(int x, int y, int w, int h)
    {
        bool same = x == left && y == top && w == width && h == height && IsVisible;
        left = x; top = y; width = Math.Max(1, w); height = Math.Max(1, h);
        if (same) return;
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, left, top, width, height, Native.SWP_NOACTIVATE);
        if (!IsVisible) Show();
    }

    // The preview while drawing a new area.
    public void ShowPreview(int x, int y, int w, int h)
    {
        area.X = x; area.Y = y; area.Width = w; area.Height = h;
        Update(false);
    }

    // Moved onto a monitor with another scale: WPF resized it, so put it back.
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        int x = left, y = top, w = width, h = height;
        left = int.MinValue;
        Place(x, y, w, h);
    }

    Edges EdgesAt(Point p)
    {
        double grip = Math.Min(EdgeGrip, Math.Min(ActualWidth, ActualHeight) / 3);
        var edges = Edges.None;
        if (p.X < grip) edges |= Edges.Left;
        else if (p.X > ActualWidth - grip) edges |= Edges.Right;
        if (p.Y < grip) edges |= Edges.Top;
        else if (p.Y > ActualHeight - grip) edges |= Edges.Bottom;
        return edges;
    }

    static Cursor CursorFor(Edges e) => e switch
    {
        Edges.Left | Edges.Top or Edges.Right | Edges.Bottom => Cursors.SizeNWSE,
        Edges.Right | Edges.Top or Edges.Left | Edges.Bottom => Cursors.SizeNESW,
        Edges.Left or Edges.Right => Cursors.SizeWE,
        Edges.Top or Edges.Bottom => Cursors.SizeNS,
        _ => Cursors.SizeAll,
    };

    void OnLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (!editable || manager == null) return;
        if (!Native.GetCursorPos(out dragStart)) return;
        dragEdges = EdgesAt(e.GetPosition(this));
        dragFrom = (area.X, area.Y, area.Width, area.Height);
        dragging = CaptureMouse();
        e.Handled = true;
    }

    void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!editable || manager == null) return;
        if (!dragging)
        {
            Cursor = CursorFor(EdgesAt(e.GetPosition(this)));
            return;
        }
        if (!Native.GetCursorPos(out var now)) return;
        int dx = now.X - dragStart.X, dy = now.Y - dragStart.Y;
        var (x, y, w, h) = dragFrom;
        int right = x + w, bottom = y + h;
        if (dragEdges == Edges.None)
        {
            x += dx; y += dy;
            right += dx; bottom += dy;
        }
        if (dragEdges.HasFlag(Edges.Left)) x = Math.Min(x + dx, right - Area.MinSize);
        if (dragEdges.HasFlag(Edges.Right)) right = Math.Max(right + dx, x + Area.MinSize);
        if (dragEdges.HasFlag(Edges.Top)) y = Math.Min(y + dy, bottom - Area.MinSize);
        if (dragEdges.HasFlag(Edges.Bottom)) bottom = Math.Max(bottom + dy, y + Area.MinSize);
        manager.ChangeArea(area, a =>
        {
            a.X = x; a.Y = y;
            a.Width = right - x; a.Height = bottom - y;
        });
    }

    void EndDrag()
    {
        if (!dragging) return;
        dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    void OnRightUp(object sender, MouseButtonEventArgs e)
    {
        if (!editable || manager == null) return;
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = this };
        menu.Items.Add(new MenuItem { Header = area.Name.Length > 0 ? area.Name : "Area", IsEnabled = false });
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("On", () => manager.ChangeArea(area, a => a.Active = !a.Active), area.Active));
        menu.Items.Add(Item("Keep in (green)", () => manager.ChangeArea(area, a => a.Kind = AreaKind.KeepIn), area.Kind == AreaKind.KeepIn));
        menu.Items.Add(Item("Avoid (red)", () => manager.ChangeArea(area, a => a.Kind = AreaKind.Avoid), area.Kind == AreaKind.Avoid));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Delete", () => manager.RemoveArea(area)));
        menu.Items.Add(Item("Leave area edit mode", () => manager.SetAreaEditMode(false)));
        menu.IsOpen = true;
    }

    static MenuItem Item(string header, Action action, bool isChecked = false)
    {
        var item = new MenuItem { Header = header, IsChecked = isChecked };
        item.Click += (_, _) => action();
        return item;
    }

    static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}

// Drawing a new area: press, drag and release anywhere on screen. Esc or right-click cancels.
// Like PathEditor, it uses low-level hooks only while drawing, so the clicks don't reach the apps below.
static class AreaDrawer
{
    static Session? current;

    public static bool IsActive => current != null;

    // `done` gets the rectangle (physical px), or null if cancelled or too small.
    public static void Start(AreaKind kind, Action<(int X, int Y, int W, int H)?> done)
    {
        current?.Cancel();
        var session = new Session(kind, done);
        current = session.Ended ? null : session;
    }

    public static void CancelActive() => current?.Cancel();

    sealed class Session
    {
        readonly Action<(int X, int Y, int W, int H)?> done;
        readonly AreaWindow preview;
        readonly Window hint;
        readonly Native.HookProc mouseProc, keyProc; // kept alive while hooked
        IntPtr mouseHook, keyHook;
        bool pressed, queued, ended;
        int startX, startY, endX, endY;

        public Session(AreaKind kind, Action<(int X, int Y, int W, int H)?> done)
        {
            this.done = done;
            preview = new AreaWindow(new Area { Kind = kind, Name = "New area" }, null);
            hint = MarkWindow.ShowHint($"New {(kind == AreaKind.KeepIn ? "keep-in (green)" : "avoid (red)")} area:  " +
                "press and drag a rectangle   ·   Esc or right-click = cancel");
            mouseProc = MouseHook;
            keyProc = KeyHook;
            IntPtr module = Native.GetModuleHandle(null);
            mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, module, 0);
            keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, keyProc, module, 0);
            if (mouseHook == IntPtr.Zero)
            {
                OverlayManager.Log("Could not start drawing the area (mouse hook failed).");
                Cancel();
            }
        }

        public bool Ended => ended;

        public void Cancel() => End(null);

        void Finish()
        {
            int x = Math.Min(startX, endX), y = Math.Min(startY, endY);
            int w = Math.Abs(endX - startX), h = Math.Abs(endY - startY);
            if (w < Area.MinSize || h < Area.MinSize)
            {
                OverlayManager.Log($"Area too small ({w} × {h} px); drag at least {Area.MinSize} × {Area.MinSize}.");
                End(null);
                return;
            }
            End((x, y, w, h));
        }

        void End((int X, int Y, int W, int H)? result)
        {
            if (ended) return;
            ended = true;
            if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
            if (keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(keyHook);
            mouseHook = keyHook = IntPtr.Zero;
            preview.Close();
            hint.Close();
            if (current == this) current = null;
            done(result);
        }

        // Redraw at most once per frame: mouse moves can come faster.
        void QueuePreview()
        {
            if (queued) return;
            queued = true;
            preview.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                queued = false;
                if (ended || !pressed) return;
                preview.ShowPreview(Math.Min(startX, endX), Math.Min(startY, endY),
                    Math.Max(1, Math.Abs(endX - startX)), Math.Max(1, Math.Abs(endY - startY)));
            });
        }

        IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (code >= 0 && !ended)
                {
                    int x = Marshal.ReadInt32(lParam), y = Marshal.ReadInt32(lParam, 4); // MSLLHOOKSTRUCT.pt
                    switch ((int)wParam)
                    {
                        case Native.WM_MOUSEMOVE:
                            if (pressed)
                            {
                                endX = x; endY = y;
                                QueuePreview();
                            }
                            break;
                        case Native.WM_LBUTTONDOWN:
                            pressed = true;
                            startX = endX = x; startY = endY = y;
                            return (IntPtr)1; // swallow, so the click doesn't reach the app below
                        case Native.WM_LBUTTONUP:
                            if (pressed)
                            {
                                endX = x; endY = y;
                                pressed = false;
                                preview.Dispatcher.BeginInvoke(Finish);
                            }
                            return (IntPtr)1;
                        case Native.WM_RBUTTONDOWN:
                            return (IntPtr)1;
                        case Native.WM_RBUTTONUP:
                            preview.Dispatcher.BeginInvoke(Cancel);
                            return (IntPtr)1;
                    }
                }
            }
            catch (Exception ex)
            {
                OverlayManager.Log($"Area drawing error: {ex.Message}");
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        IntPtr KeyHook(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (code >= 0 && !ended && Marshal.ReadInt32(lParam) == Native.VK_ESCAPE)
                {
                    if ((int)wParam is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN) preview.Dispatcher.BeginInvoke(Cancel);
                    return (IntPtr)1;
                }
            }
            catch (Exception ex)
            {
                OverlayManager.Log($"Area drawing error: {ex.Message}");
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }
    }
}
