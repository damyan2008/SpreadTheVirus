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
// Edit mode: drag to move, wheel to resize, Ctrl+wheel for opacity, right-click for a menu.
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
    readonly TextBlock label;
    readonly DispatcherTimer redecodeTimer;
    ImageData data;
    AnimationPlayer player;
    double aspect = 1;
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

    // Width that shows one image pixel per screen pixel.
    public double OriginalWidth => data.NativeWidth / VisualTreeHelper.GetDpi(this).DpiScaleX;

    // On-screen width in physical pixels (DIPs × monitor scale).
    public double DisplayWidthPx => Width * VisualTreeHelper.GetDpi(this).DpiScaleX;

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
        frame = new Border
        {
            BorderBrush = FrameBrush,
            BorderThickness = new Thickness(2),
            Child = label,
            IsHitTestVisible = false,
        };
        var grid = new Grid();
        grid.Children.Add(image);
        grid.Children.Add(frame);
        Content = grid;

        ApplyScalingMode();
        aspect = (double)data.NativeWidth / Math.Max(1, data.NativeHeight);
        player = new AnimationPlayer(image, data);

        Width = Math.Clamp(entry.Width ?? Math.Min(data.NativeWidth, 400), SmallestWidth, LargestWidth);
        Height = Width / aspect;
        Left = entry.Left ?? 100;
        Top = entry.Top ?? 100;
        image.Opacity = Math.Clamp(entry.Opacity, MinImageOpacity, 1);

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
        };
        Loaded += (_, _) => ScheduleRedecodeCheck(); // the real monitor DPI is known only now
        IsVisibleChanged += (_, _) => player.Paused = !IsVisible;
        Closed += (_, _) =>
        {
            redecodeTimer.Stop();
            player.Dispose();
            this.data.Dispose();
        };
        LocationChanged += (_, _) => manager.NotifyOverlayChanged(this);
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
    }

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
            double centerY = Top + Height / 2;
            aspect = newAspect;
            Height = Width / aspect;
            Top = centerY - Height / 2;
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
        entry.Width = Math.Round(Width, 1);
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
        // In edit mode an almost-invisible background makes the whole rectangle grabbable,
        // including fully transparent pixels of the image.
        Background = editMode ? HitTestBackground : Brushes.Transparent;
        frame.Visibility = editMode ? Visibility.Visible : Visibility.Collapsed;
        Cursor = editMode ? Cursors.SizeAll : null;
        UpdateLabel();
    }

    void UpdateLabel() =>
        label.Text = $"{Key}   {Width:0} px   {image.Opacity * 100:0}%   ({data.Describe()})";

    public void MoveTo(double left, double top)
    {
        Left = left;
        Top = top;
        manager.SaveSoon();
    }

    public void ResizeTo(double newWidth)
    {
        newWidth = Math.Clamp(newWidth, SmallestWidth, LargestWidth);
        double newHeight = newWidth / aspect;
        Left += (Width - newWidth) / 2; // grow/shrink around the center
        Top += (Height - newHeight) / 2;
        Width = newWidth;
        Height = newHeight;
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
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            SetImageOpacity(image.Opacity + 0.05 * direction);
        else
            ResizeTo(Width * (direction > 0 ? 1.1 : 1 / 1.1));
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

    // --- Win32 interop -------------------------------------------------------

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
