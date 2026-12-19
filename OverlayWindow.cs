using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace OnScreenGifs;

// One borderless, always-on-top window per image.
// Normal mode: click-through (WS_EX_TRANSPARENT), so the mouse reaches the app behind it.
// Edit mode: drag to move, wheel to resize, Ctrl+wheel for opacity, Shift+wheel to rotate,
// right-click for a menu. "Move randomly" walking (Wanderer) is frozen while in edit mode.
// The window is the bounding box of the (possibly rotated) image; the image sits rotated in its center.
sealed class OverlayWindow : Window
{
    public const double MinImageOpacity = 0.05;
    public const double SmallestWidth = 24;
    public const double LargestWidth = 6000;

    static readonly Brush HitTestBackground = Frozen(new SolidColorBrush(Color.FromArgb(1, 255, 255, 255)));
    static readonly Brush FrameBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x00, 0xB4, 0xFF)));
    static readonly Brush LabelBackground = Frozen(new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)));

    readonly OverlayManager manager;
    readonly Image image = new() { Stretch = Stretch.Fill };
    readonly Border frame;
    readonly Grid imageHost;
    readonly RotateTransform rotate = new();
    readonly ScaleTransform mirror = new();
    readonly TextBlock label;
    readonly DispatcherTimer redecodeTimer;
    readonly Wanderer wanderer;
    DateTime lastMoveNotice;

    // Set while TopmostKeeper re-stacks an overlay (z-order only). WPF's handling of a window-pos
    // change costs 3-5 ms of UI thread and isn't needed when only the z-order changes.
    // Never use it for real moves: WPF's next redraw would put the window back where it thinks
    // it is.
    static bool quietMove;
    ImageData data;
    AnimationPlayer player;
    double aspect = 1;
    double imageWidth;
    double rotation;
    bool flipped;
    FacingDirection defaultFacing;
    bool editMode;
    bool pixelated;

    public string FilePath { get; }
    // Path relative to the assets folder, e.g. "cats/funny.gif".
    public string Key { get; }
    public DateTime Stamp { get; private set; }
    public long CachedBytes => data.CachedBytes;
    public bool Pixelated => pixelated;
    public string Describe() => data.Describe();
    public int NativeWidth => data.NativeWidth;
    public int NativeHeight => data.NativeHeight;
    public double ImageOpacity => image.Opacity;
    public double ImageWidth => imageWidth;
    public double Rotation => rotation;
    public bool Flipped => flipped;
    public FacingDirection DefaultFacing => defaultFacing;
    public MovementSettings Movement { get; }
    public FacingDirection CurrentFacing => flipped ? OverlayEntry.Opposite(defaultFacing) : defaultFacing;

    // Width that shows one image pixel per screen pixel.
    public double OriginalWidth => data.NativeWidth / VisualTreeHelper.GetDpi(this).DpiScaleX;

    // On-screen width in physical pixels (DIPs × monitor scale).
    public double DisplayWidthPx => imageWidth * VisualTreeHelper.GetDpi(this).DpiScaleX;

    public OverlayWindow(OverlayManager manager, string key, string filePath, ImageData data, DateTime stamp,
        OverlayEntry entry, bool editMode)
    {
        this.manager = manager;
        Key = key;
        this.data = data;
        FilePath = filePath;
        Stamp = stamp;
        this.editMode = editMode;
        pixelated = entry.Pixelated;

        Title = key;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;

        label = new TextBlock
        {
            Foreground = Brushes.White,
            Background = LabelBackground,
            Padding = new Thickness(4, 1, 4, 1),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.Wrap,
        };
        label.IsHitTestVisible = false;
        frame = new Border
        {
            BorderBrush = FrameBrush,
            BorderThickness = new Thickness(2),
            IsHitTestVisible = false,
        };
        imageHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = rotate,
        };
        image.RenderTransformOrigin = new Point(0.5, 0.5);
        image.RenderTransform = mirror;
        imageHost.Children.Add(image);
        imageHost.Children.Add(frame);
        var grid = new Grid { ClipToBounds = false };
        grid.Children.Add(imageHost);
        grid.Children.Add(label);
        Content = grid;

        ApplyScalingMode();
        aspect = (double)data.NativeWidth / Math.Max(1, data.NativeHeight);
        player = new AnimationPlayer(image, data);

        imageWidth = Math.Clamp(entry.Width ?? Math.Min(data.NativeWidth, 400), SmallestWidth, LargestWidth);
        rotation = NormalizeAngle(entry.Rotation);
        flipped = entry.Flipped;
        defaultFacing = entry.DefaultFacing;
        mirror.ScaleX = flipped ? -1 : 1;
        ApplyLayout(keepCenter: false);
        Left = entry.Left ?? 100;
        Top = entry.Top ?? 100;
        image.Opacity = Math.Clamp(entry.Opacity, MinImageOpacity, 1);
        Movement = entry.Movement; // shared with the settings, so changes there apply live
        wanderer = new Wanderer(this, Movement) { Frozen = editMode || manager.AreaEditMode };

        redecodeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        redecodeTimer.Tick += (_, _) =>
        {
            redecodeTimer.Stop();
            if (ImageLoader.ShouldRedecode(this.data, DisplayWidthPx, pixelated))
                manager.Redecode(this);
        };

        SourceInitialized += (_, _) =>
        {
            SetExStyle(WS_EX_TOOLWINDOW, true); // keep out of Alt+Tab
            SetExStyle(WS_EX_TRANSPARENT, !this.editMode);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(QuietMoveHook);
        };
        Loaded += (_, _) =>
        {
            ScheduleRedecodeCheck(); // the real monitor DPI is known only now
            wanderer.Update();
        };
        IsVisibleChanged += (_, _) =>
        {
            player.Paused = !IsVisible;
            wanderer.Update();
        };
        Closed += (_, _) =>
        {
            wanderer.Dispose();
            redecodeTimer.Stop();
            player.Dispose();
            this.data.Dispose();
        };
        LocationChanged += (_, _) =>
        {
            // While walking, the window moves every frame: tell the manager only a few times a second.
            if (wanderer.IsWalking && (DateTime.UtcNow - lastMoveNotice).TotalMilliseconds < 250) return;
            lastMoveNotice = DateTime.UtcNow;
            manager.NotifyOverlayChanged(this);
        };
        MouseLeftButtonDown += OnLeftDown;
        MouseRightButtonUp += OnRightUp;
        MouseWheel += OnWheel;

        ApplyEditVisuals();
    }

    public void SetEditMode(bool on)
    {
        editMode = on;
        SetExStyle(WS_EX_TRANSPARENT, !on);
        ApplyEditVisuals();
        UpdateFrozen();
    }

    // Walking pauses in edit mode and in area edit mode.
    public void UpdateFrozen() => wanderer.Frozen = editMode || manager.AreaEditMode;

    // The areas changed: a random walk in progress picks a new way.
    public void ReplanAroundAreas() => wanderer.ReplanAroundAreas();

    public OverlayManager Manager => manager;

    public void Reload(ImageData newData, DateTime stamp)
    {
        player.Dispose();
        data.Dispose();
        data = newData;
        Stamp = stamp;

        double newAspect = (double)newData.NativeWidth / Math.Max(1, newData.NativeHeight);
        if (Math.Abs(newAspect - aspect) > 1e-6)
        {
            // The file was replaced with an image of another shape: keep the center and width.
            aspect = newAspect;
            ApplyLayout(keepCenter: true);
        }
        ApplyScalingMode();
        player = new AnimationPlayer(image, newData);
        player.Paused = !IsVisible;
        UpdateLabel();
    }

    public void WriteTo(OverlayEntry entry)
    {
        entry.Left = Math.Round(Left, 1);
        entry.Top = Math.Round(Top, 1);
        entry.Width = Math.Round(imageWidth, 1);
        entry.Rotation = Math.Round(rotation, 1);
        entry.Flipped = flipped;
        entry.DefaultFacing = defaultFacing;
        wanderer.WriteState(); // entry.Movement is this window's Movement object
        entry.Opacity = Math.Round(image.Opacity, 2);
        entry.Pixelated = pixelated;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ScheduleRedecodeCheck(); // moved to a monitor with a different scale
    }

    void ScheduleRedecodeCheck()
    {
        redecodeTimer.Stop();
        redecodeTimer.Start();
    }

    // Frames are already decoded at no more than ~2× their on-screen size, so linear filtering
    // is clean for animations. HighQuality would rebuild its filter data on every frame change,
    // which costs a lot of CPU; for a still image that happens only once.
    void ApplyScalingMode() =>
        RenderOptions.SetBitmapScalingMode(image,
            pixelated ? BitmapScalingMode.NearestNeighbor
            : data.IsAnimated ? BitmapScalingMode.Linear
            : BitmapScalingMode.HighQuality);

    void ApplyEditVisuals()
    {
        // In edit mode an almost-invisible background makes the whole (rotated) image grabbable,
        // including fully transparent pixels. The corners of the bounding box stay click-through.
        imageHost.Background = editMode ? HitTestBackground : null;
        frame.Visibility = editMode ? Visibility.Visible : Visibility.Collapsed;
        label.Visibility = frame.Visibility;
        Cursor = editMode ? Cursors.SizeAll : null;
        UpdateLabel();
    }

    void UpdateLabel() =>
        label.Text = $"{Key}   {imageWidth:0} px   {image.Opacity * 100:0}%   {rotation:0.#}°   facing {CurrentFacing.ToString().ToLowerInvariant()}{(flipped ? " (flipped)" : "")}   ({data.Describe()})";

    // Wraps an angle into [-180, 180).
    public static double NormalizeAngle(double degrees)
    {
        double r = (degrees % 360 + 360) % 360;
        return r >= 180 ? r - 360 : r;
    }

    // Sizes the image and the window (the image's rotated bounding box).
    void ApplyLayout(bool keepCenter)
    {
        double w = imageWidth, h = imageWidth / aspect;
        double rad = rotation * Math.PI / 180;
        double cos = Math.Abs(Math.Cos(rad)), sin = Math.Abs(Math.Sin(rad));
        double boxW = Math.Ceiling(w * cos + h * sin);
        double boxH = Math.Ceiling(w * sin + h * cos);

        double centerX = Left + Width / 2, centerY = Top + Height / 2;
        imageHost.Width = w;
        imageHost.Height = h;
        rotate.Angle = rotation;
        Width = boxW;
        Height = boxH;
        if (keepCenter && !double.IsNaN(centerX) && !double.IsNaN(centerY))
        {
            Left = centerX - boxW / 2;
            Top = centerY - boxH / 2;
        }
    }

    public void MoveTo(double left, double top)
    {
        Left = left;
        Top = top;
        manager.SaveSoon();
    }

    public void ResizeTo(double newWidth)
    {
        imageWidth = Math.Clamp(newWidth, SmallestWidth, LargestWidth);
        ApplyLayout(keepCenter: true); // grow/shrink around the center
        UpdateLabel();
        manager.SaveSoon();
        manager.NotifyOverlayChanged(this);
        ScheduleRedecodeCheck();
    }

    public void SetImageOpacity(double value)
    {
        image.Opacity = Math.Round(Math.Clamp(value, MinImageOpacity, 1), 2);
        UpdateLabel();
        manager.SaveSoon();
        manager.NotifyOverlayChanged(this);
    }

    public void SetRotation(double degrees)
    {
        rotation = NormalizeAngle(Math.Round(degrees, 1));
        ApplyLayout(keepCenter: true); // turn around the center
        UpdateLabel();
        manager.SaveSoon();
        manager.NotifyOverlayChanged(this);
    }

    // Mirrors the image left-to-right on screen. The tilt is mirrored too, so a rotated image
    // keeps leaning the mirrored way instead of flipping around its own (tilted) axis.
    public void Flip()
    {
        flipped = !flipped;
        mirror.ScaleX = flipped ? -1 : 1;
        rotation = NormalizeAngle(-rotation);
        rotate.Angle = rotation; // same bounding box, so no layout change
        UpdateLabel();
        manager.SaveSoon();
        manager.NotifyOverlayChanged(this);
    }

    // Turns by `degrees` and then, if asked, mirrors, both around the image's own axis: as the
    // image looks unflipped the turn is clockwise, and the mirror keeps the tilt (unlike Flip).
    public void TurnOwnAxis(double degrees, bool mirrorIt)
    {
        rotation = NormalizeAngle(Math.Round(rotation + (flipped ? -degrees : degrees), 1));
        if (mirrorIt)
        {
            flipped = !flipped;
            mirror.ScaleX = flipped ? -1 : 1;
        }
        ApplyLayout(keepCenter: true);
        UpdateLabel();
        manager.SaveSoon();
        manager.NotifyOverlayChanged(this);
    }

    public void SaveSoon() => manager.SaveSoon();

    // Call after changing Movement. `restart` drops the walk in progress (the mode changed).
    public void ResetPathPose() => wanderer.ResetPathPose();

    public void MovementChanged(bool restart)
    {
        if (restart) wanderer.Restart();
        else wanderer.Update();
        manager.SaveSoon();
        manager.NotifyOverlayChanged(this);
    }

    public void SetDefaultFacing(FacingDirection direction)
    {
        defaultFacing = direction;
        UpdateLabel();
        manager.SaveSoon();
        manager.NotifyOverlayChanged(this);
    }

    public void SetPixelated(bool on)
    {
        pixelated = on;
        ApplyScalingMode();
        manager.SaveSoon();
        manager.NotifyOverlayChanged(this);
        ScheduleRedecodeCheck(); // sharp pixels need the full-size frames
    }

    void OnLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (!editMode) return;
        manager.RequestSelect(Key);
        try { DragMove(); } catch (InvalidOperationException) { }
        manager.SaveSoon();
    }

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (!editMode) return;
        int direction = Math.Sign(e.Delta);
        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Shift) != 0)
        {
            // Shift+wheel: 5° steps snapped to the grid; Ctrl+Shift+wheel: 1° fine steps.
            double step = (mods & ModifierKeys.Control) != 0 ? 1 : 5;
            SetRotation(Math.Round(rotation / step) * step + step * direction);
        }
        else if ((mods & ModifierKeys.Control) != 0)
            SetImageOpacity(image.Opacity + 0.05 * direction);
        else
            ResizeTo(imageWidth * (direction > 0 ? 1.1 : 1 / 1.1));
        e.Handled = true;
    }

    void OnRightUp(object sender, MouseButtonEventArgs e)
    {
        if (!editMode) return;
        e.Handled = true;

        double originalWidth = OriginalWidth;
        manager.RequestSelect(Key);

        var menu = new ContextMenu { PlacementTarget = this };
        menu.Items.Add(new MenuItem { Header = Key, IsEnabled = false });
        menu.Items.Add(new Separator());

        var opacity = new MenuItem { Header = "Opacity" };
        foreach (int percent in new[] { 100, 75, 50, 25, 10 })
            opacity.Items.Add(Item($"{percent}%", () => SetImageOpacity(percent / 100.0),
                isChecked: Math.Abs(image.Opacity * 100 - percent) < 0.5));
        menu.Items.Add(opacity);

        var size = new MenuItem { Header = "Size" };
        size.Items.Add(Item($"Original ({data.NativeWidth} px)", () => ResizeTo(originalWidth)));
        size.Items.Add(Item("50% of original", () => ResizeTo(originalWidth * 0.5)));
        size.Items.Add(Item("200% of original", () => ResizeTo(originalWidth * 2)));
        size.Items.Add(Item("300% of original", () => ResizeTo(originalWidth * 3)));
        menu.Items.Add(size);

        var rotationMenu = new MenuItem { Header = "Rotation (Shift+wheel)" };
        foreach (int degrees in new[] { 0, 45, 90, 180, -90, -45 })
            rotationMenu.Items.Add(Item($"{degrees}°", () => SetRotation(degrees),
                isChecked: Math.Abs(rotation - NormalizeAngle(degrees)) < 0.05));
        rotationMenu.Items.Add(new Separator());
        rotationMenu.Items.Add(Item("Rotate 90° left", () => SetRotation(rotation - 90)));
        rotationMenu.Items.Add(Item("Rotate 90° right", () => SetRotation(rotation + 90)));
        menu.Items.Add(rotationMenu);

        menu.Items.Add(Item($"Flip (now facing {CurrentFacing.ToString().ToLowerInvariant()})", Flip, isChecked: flipped));
        var facingMenu = new MenuItem { Header = "Default facing" };
        foreach (var direction in new[] { FacingDirection.Left, FacingDirection.Right })
            facingMenu.Items.Add(Item(direction.ToString(), () => SetDefaultFacing(direction),
                isChecked: defaultFacing == direction));
        menu.Items.Add(facingMenu);
        var movementMenu = new MenuItem { Header = "Movement (frozen in edit mode)" };
        movementMenu.Items.Add(Item("Move randomly", () => manager.SetMoveRandomly(Key, !Movement.Enabled),
            isChecked: Movement.Enabled));
        var follow = Item("Follow manual path", () => manager.SetFollowPath(Key, !Movement.FollowPath),
            isChecked: Movement.FollowPath);
        follow.IsEnabled = Movement.Path is { Count: >= 2 };
        movementMenu.Items.Add(follow);
        movementMenu.Items.Add(Item("Set manual movement path...", () => manager.StartPathDrawing(Key)));
        menu.Items.Add(movementMenu);

        menu.Items.Add(Item("Sharp pixels (pixel art)", () => SetPixelated(!pixelated), isChecked: pixelated));
        menu.Items.Add(Item("Hide", () => manager.Hide(Key)));
        menu.Items.Add(Item("Hide all", manager.HideAll));
        menu.Items.Add(new Separator());

        menu.Items.Add(Item("Open manager window", manager.RequestWindow));
        menu.Items.Add(Item("Add image...", () => manager.AddFromDialog(this, OverlayManager.ParentOf(Key))));
        var removed = new MenuItem { Header = "Show hidden" };
        foreach (string name in manager.HiddenNames())
            removed.Items.Add(Item(name, () => manager.Show(name)));
        if (removed.Items.Count == 0)
            removed.Items.Add(new MenuItem { Header = "(none)", IsEnabled = false });
        else
        {
            removed.Items.Add(new Separator());
            removed.Items.Add(Item("Show all", () => manager.Show(null)));
        }
        menu.Items.Add(removed);
        menu.Items.Add(Item("Open assets folder", manager.OpenAssetsFolder));
        menu.Items.Add(new Separator());

        menu.Items.Add(Item("Fullscreen overlay (all images)", () => manager.SetFullscreenOverlay(!manager.FullscreenOverlay),
            isChecked: manager.FullscreenOverlay));
        menu.Items.Add(Item("Leave edit mode (Ctrl+Alt+O)", () => manager.SetEditMode(false)));
        menu.Items.Add(Item("Quit", manager.Quit));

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

    // --- Quiet moves ------------------------------------------------------------

    // Re-stacks the window (z-order only) without WPF's window-pos handling.
    public static void RestackQuietly(IntPtr hwnd, IntPtr after)
    {
        quietMove = true;
        try
        {
            Native.SetWindowPos(hwnd, after, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }
        finally { quietMove = false; }
    }

    static IntPtr QuietMoveHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (quietMove && msg is WM_WINDOWPOSCHANGING or WM_WINDOWPOSCHANGED or WM_MOVE) handled = true;
        return IntPtr.Zero;
    }

    // --- Win32 interop -------------------------------------------------------

    const int WM_MOVE = 0x0003, WM_WINDOWPOSCHANGING = 0x0046, WM_WINDOWPOSCHANGED = 0x0047;

    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x20;
    const int WS_EX_TOOLWINDOW = 0x80;

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int index, int value);

    void SetExStyle(int flag, bool on)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return; // not created yet; SourceInitialized applies it
        int style = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, on ? style | flag : style & ~flag);
    }
}
