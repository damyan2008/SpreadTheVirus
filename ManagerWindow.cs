using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OnScreenGifs;

// The main window: a file tree of the assets folder with previews, show/hide buttons and
// key combinations, and a panel with the settings of the selected image or folder.
// Closing it quits the app.
sealed class ManagerWindow : Window
{
    const int ThumbPx = 80;      // list previews are shown at 36 DIPs; 80 px stays sharp at 200% scaling
    const int PreviewPx = 520;
    const double RowIconSize = 36;
    const double IndentPerLevel = 19;
    const double HotKeyBoxWidth = 128;
    const string DragFormat = "OnScreenGifs.Item";

    static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    const string GlyphShown = "", GlyphHidden = "", GlyphFolder = "";
    static readonly Brush ErrorBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)));
    static readonly Brush DropBrush = Frozen(new SolidColorBrush(Color.FromArgb(70, 0, 120, 215)));
    static readonly Brush PreviewBackground = Frozen(new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B)));

    sealed class Node
    {
        public required string Key { get; init; }
        public required bool IsFolder { get; init; }
        public required int Depth { get; init; }
        public string Id => (IsFolder ? "d:" : "f:") + Key;
        public TreeViewItem Item = null!;
        public Grid Row = null!;
        public FrameworkElement Icon = null!;
        public Image? Thumb;
        public TextBlock Name = null!;
        public TextBlock? Count;
        public Button Eye = null!;
        public TextBox? HotKeyBox;
    }

    sealed record ThumbInfo(DateTime Stamp, BitmapSource Image, int Width, int Height);

    readonly OverlayManager manager;
    readonly TreeView tree;
    readonly ContentControl detailsHost;
    readonly ToggleButton editToggle;
    readonly ToggleButton fullscreenToggle;
    readonly TextBlock statusText;
    readonly ListBox logList;
    readonly TextBlock emptyHint;
    readonly DispatcherTimer statusTimer;
    readonly Dictionary<string, Node> nodes = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ThumbInfo> thumbs = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> thumbsLoading = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim thumbGate = new(2);
    Node? selected;
    Point dragStart;
    Node? dragCandidate;
    Grid? dropHighlight;
    bool updating;

    // Controls of the details panel (only those of the current kind are set).
    Image? previewImage;
    TextBlock? titleText, infoText, stateText, opacityValue, rotationValue, facingText;
    ComboBox? defaultFacingBox;
    CheckBox? moveCheck, followCheck, useAreasCheck;
    AreaManagerWindow? areaWindow;
    StackPanel? monitorPanel;
    TextBlock? monitorNote;
    CheckBox? allMonitorsCheck;
    readonly List<(CheckBox Box, string Device)> monitorChecks = new();
    string monitorLayout = ""; // the monitor checkboxes are rebuilt only when this changes
    Button? pathButton;
    StackPanel? pathPointsPanel;
    readonly List<TextBox> pathPointBoxes = new();
    readonly List<CheckBox> pathPointFlips = new();
    Slider? speedSlider;
    TextBlock? speedValue, moveStateText;
    RadioButton? randomPauseRadio, fixedPauseRadio;
    TextBox? pauseMinBox, pauseMaxBox, pauseFixedBox;
    Button? showHideButton;
    Slider? opacitySlider, rotationSlider;
    TextBox? widthBox, leftBox, topBox;
    CheckBox? sharpCheck;
    readonly List<Button> sizeButtons = new();

    public ManagerWindow(OverlayManager manager)
    {
        this.manager = manager;
        Title = "OnScreenGifs";
        Width = 980;
        Height = 660;
        MinWidth = 640;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;

        // --- Toolbar
        editToggle = new ToggleButton { Content = "Edit mode  (Ctrl+Alt+O)", Padding = new Thickness(10, 4, 10, 4) };
        editToggle.Click += (_, _) => manager.SetEditMode(editToggle.IsChecked == true);
        editToggle.ToolTip = "Edit mode: drag overlays to move them, mouse wheel resizes, Ctrl+wheel changes opacity, Shift+wheel rotates, right-click for a menu.";
        var toolbar = new WrapPanel { Margin = new Thickness(8, 8, 8, 4) };
        toolbar.Children.Add(editToggle);
        fullscreenToggle = new ToggleButton { Content = "Fullscreen overlay", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
        fullscreenToggle.Click += (_, _) => manager.SetFullscreenOverlay(fullscreenToggle.IsChecked == true);
        fullscreenToggle.ToolTip = "For all images. On: keeps them above fullscreen games by re-placing them on top whenever " +
            "another window comes to the front. No injection into games. Works with borderless and most Windows 10/11 " +
            "fullscreen games; true exclusive fullscreen can't be drawn over.\nOff: normal always-on-top.";
        toolbar.Children.Add(fullscreenToggle);
        var areasButton = MakeButton("Areas", OpenAreas);
        areasButton.Margin = new Thickness(6, 0, 6, 4);
        areasButton.ToolTip = "Keep-in and avoid areas for random walks (for all images).";
        toolbar.Children.Add(areasButton);
        toolbar.Children.Add(Gap());
        toolbar.Children.Add(MakeButton("Show all", manager.ShowAll));
        toolbar.Children.Add(MakeButton("Hide all", manager.HideAll));
        toolbar.Children.Add(Gap());
        toolbar.Children.Add(MakeButton("Add images…", () => manager.AddFromDialog(this, TargetFolderOfSelection())));
        toolbar.Children.Add(MakeButton("New folder…", () => NewFolder(TargetFolderOfSelection())));
        toolbar.Children.Add(MakeButton("Open assets folder", manager.OpenAssetsFolder));

        // Update button, at the far right. Only in the published exe: under `dotnet run` there's
        // no exe to replace.
        var toolbarRow = new DockPanel();
        if (Updater.IsPublishedExe)
        {
            var updateButton = MakeButton("Check for updates", () => { });
            updateButton.Margin = new Thickness(6, 8, 8, 4);
            updateButton.VerticalAlignment = VerticalAlignment.Top;
            updateButton.ToolTip = $"This is v{Updater.ShortVersion(Updater.CurrentVersion)}.";
            updateButton.Click += async (_, _) => await OnUpdateClick(updateButton);
            DockPanel.SetDock(updateButton, Dock.Right);
            toolbarRow.Children.Add(updateButton);
        }
        toolbarRow.Children.Add(toolbar);

        // --- Tree
        tree = new TreeView
        {
            AllowDrop = true,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2, 4, 2, 4),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(tree, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(tree, false);
        tree.SelectedItemChanged += (_, _) =>
        {
            selected = (tree.SelectedItem as TreeViewItem)?.Tag as Node;
            BuildDetails();
        };
        tree.SizeChanged += (_, _) => UpdateRowWidths();
        tree.PreviewMouseLeftButtonDown += OnTreeMouseDown;
        tree.PreviewMouseMove += OnTreeMouseMove;
        tree.DragOver += OnTreeDragOver;
        tree.DragLeave += (_, _) => SetDropHighlight(null);
        tree.Drop += OnTreeDrop;
        tree.KeyDown += OnTreeKeyDown;

        emptyHint = new TextBlock
        {
            Text = "The assets folder is empty.\nDrop images or folders here, or click \"Add images…\".",
            TextAlignment = TextAlignment.Center,
            Foreground = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var treeArea = new Grid();
        treeArea.Children.Add(tree);
        treeArea.Children.Add(emptyHint);
        var treeBorder = new Border
        {
            BorderBrush = SystemColors.ActiveBorderBrush,
            BorderThickness = new Thickness(1),
            Child = treeArea,
        };

        // --- Details
        detailsHost = new ContentControl { Margin = new Thickness(14, 4, 14, 8) };
        var detailsScroll = new ScrollViewer
        {
            Content = detailsHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var middle = new Grid { Margin = new Thickness(8, 4, 8, 4) };
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 300 });
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        middle.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 280 });
        var splitter = new GridSplitter { Width = 6, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(detailsScroll, 2);
        middle.Children.Add(treeBorder);
        middle.Children.Add(splitter);
        middle.Children.Add(detailsScroll);

        // --- Status and log
        statusText = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        statusTimer.Tick += (_, _) =>
        {
            statusTimer.Stop();
            statusText.Foreground = SystemColors.ControlTextBrush;
        };
        logList = new ListBox
        {
            Height = 130,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            BorderThickness = new Thickness(0),
        };
        foreach (string line in OverlayManager.LogLines) logList.Items.Add(line);
        var logExpander = new Expander { Header = statusText, Content = logList, Margin = new Thickness(8, 0, 8, 6) };
        logExpander.ToolTip = "Show the log";

        var root = new DockPanel();
        DockPanel.SetDock(toolbarRow, Dock.Top);
        DockPanel.SetDock(logExpander, Dock.Bottom);
        root.Children.Add(toolbarRow);
        root.Children.Add(logExpander);
        root.Children.Add(middle);
        Content = root;

        // --- Wiring
        OverlayManager.Logged += OnLogged;
        manager.TreeChanged += BuildTree;
        manager.StateChanged += RefreshStates;
        manager.AreasChanged += UpdateDetails;
        manager.OverlayChanged += key =>
        {
            if (selected is { IsFolder: false } node && node.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                UpdateDetails();
        };
        manager.SelectRequested += Select;
        manager.WindowRequested += BringToFront;
        Activated += (_, _) => RequestThumbnails(); // pick up images edited in another program
        Closed += (_, _) => OverlayManager.Logged -= OnLogged;

        if (OverlayManager.LogLines.Count > 0) statusText.Text = OverlayManager.LogLines[^1];
        BuildTree();
        RefreshStates();
    }

    void OpenAreas()
    {
        if (areaWindow != null)
        {
            if (areaWindow.WindowState == WindowState.Minimized) areaWindow.WindowState = WindowState.Normal;
            areaWindow.Activate();
            return;
        }
        areaWindow = new AreaManagerWindow(manager, this);
        areaWindow.Closed += (_, _) => areaWindow = null;
        areaWindow.Show();
    }

    // --- Tree ------------------------------------------------------------------

    void BuildTree()
    {
        string? selectedId = selected?.Id;
        updating = true;
        tree.Items.Clear();
        nodes.Clear();
        updating = false;

        var containers = new Dictionary<string, ItemsControl>(StringComparer.OrdinalIgnoreCase) { [""] = tree };
        foreach (string folder in manager.Folders)
        {
            var node = MakeNode(folder, isFolder: true);
            containers.GetValueOrDefault(OverlayManager.ParentOf(folder), tree).Items.Add(node.Item);
            containers[folder] = node.Item;
            node.Item.IsExpanded = !collapsed.Contains(folder);
        }
        foreach (string file in manager.Files)
        {
            var node = MakeNode(file, isFolder: false);
            containers.GetValueOrDefault(OverlayManager.ParentOf(file), tree).Items.Add(node.Item);
        }
        emptyHint.Visibility = nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateRowWidths();
        RefreshStates();
        RequestThumbnails();

        if (selectedId != null && nodes.TryGetValue(selectedId, out var again)) again.Item.IsSelected = true;
        else
        {
            selected = null;
            BuildDetails();
        }
    }

    Node MakeNode(string key, bool isFolder)
    {
        var node = new Node { Key = key, IsFolder = isFolder, Depth = key.Count(c => c == '/') };

        var row = new Grid { Background = Brushes.Transparent, Margin = new Thickness(0, 1, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // The key column keeps its width on every row so the eye buttons line up.
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(HotKeyBoxWidth + 6) });

        if (isFolder)
        {
            node.Icon = new TextBlock
            {
                Text = GlyphFolder,
                FontFamily = IconFont,
                FontSize = 24,
                Width = RowIconSize,
                Height = RowIconSize,
                TextAlignment = TextAlignment.Center,
                Padding = new Thickness(0, 5, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xA5, 0x2B)),
            };
        }
        else
        {
            node.Thumb = new Image { Width = RowIconSize, Height = RowIconSize, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(node.Thumb, BitmapScalingMode.HighQuality);
            node.Icon = node.Thumb;
        }
        node.Icon.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(node.Icon);

        node.Name = new TextBlock
        {
            Text = OverlayManager.NameOf(key),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = key,
        };
        if (isFolder)
        {
            node.Count = new TextBlock { Foreground = Brushes.Gray, FontSize = 11 };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(node.Name);
            stack.Children.Add(node.Count);
            Grid.SetColumn(stack, 1);
            row.Children.Add(stack);
        }
        else
        {
            Grid.SetColumn(node.Name, 1);
            row.Children.Add(node.Name);
        }

        node.Eye = new Button
        {
            FontFamily = IconFont,
            FontSize = 15,
            Width = 32,
            Height = 26,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
        node.Eye.Click += (_, _) => manager.Toggle(key, isFolder);
        Grid.SetColumn(node.Eye, 2);
        row.Children.Add(node.Eye);

        if (OverlayManager.IsTopLevel(key))
        {
            node.HotKeyBox = MakeHotKeyBox(node);
            Grid.SetColumn(node.HotKeyBox, 3);
            row.Children.Add(node.HotKeyBox);
        }

        row.ContextMenu = new ContextMenu();
        row.ContextMenuOpening += (_, _) => FillContextMenu(node, row.ContextMenu);

        node.Row = row;
        node.Item = new TreeViewItem { Header = row, Tag = node, Padding = new Thickness(1, 0, 1, 0) };
        node.Item.Expanded += (_, e) => { if (e.OriginalSource == node.Item) collapsed.Remove(key); };
        node.Item.Collapsed += (_, e) => { if (e.OriginalSource == node.Item) collapsed.Add(key); };
        nodes[node.Id] = node;
        return node;
    }

    // Tree items don't stretch to the tree's width by themselves, so size each row so the
    // buttons and key fields line up on the right.
    void UpdateRowWidths()
    {
        double available = tree.ActualWidth - SystemParameters.VerticalScrollBarWidth - 12;
        foreach (var node in nodes.Values)
            node.Row.Width = Math.Max(180, available - IndentPerLevel * (node.Depth + 1));
    }

    void RefreshStates()
    {
        updating = true;
        editToggle.IsChecked = manager.EditMode;
        fullscreenToggle.IsChecked = manager.FullscreenOverlay;
        updating = false;
        editToggle.Content = manager.EditHotKeyFailed ? "Edit mode" : "Edit mode  (Ctrl+Alt+O)";

        foreach (var node in nodes.Values)
        {
            bool anyShown;
            if (node.IsFolder)
            {
                var inside = manager.FilesUnder(node.Key).ToList();
                int shown = inside.Count(k => !manager.IsHidden(k));
                anyShown = shown > 0;
                node.Count!.Text = inside.Count == 0 ? "empty" : $"{shown} of {inside.Count} showing";
                node.Eye.ToolTip = inside.Count == 0 ? "Empty folder" : anyShown ? "Hide everything in this folder" : "Show everything in this folder";
                node.Eye.IsEnabled = inside.Count > 0;
            }
            else
            {
                anyShown = !manager.IsHidden(node.Key);
                node.Eye.ToolTip = anyShown ? "Hide" : "Show";
            }
            node.Eye.Content = anyShown ? GlyphShown : GlyphHidden;
            node.Eye.Foreground = anyShown ? SystemColors.ControlTextBrush : Brushes.Gray;
            node.Icon.Opacity = anyShown ? 1 : 0.4;
            node.Name.Foreground = anyShown ? SystemColors.ControlTextBrush : Brushes.Gray;
            if (node.HotKeyBox != null) RefreshHotKeyBox(node);
        }
        UpdateDetails();
    }

    void FillContextMenu(Node node, ContextMenu menu)
    {
        menu.Items.Clear();
        bool anyShown = node.IsFolder
            ? manager.FilesUnder(node.Key).Any(k => !manager.IsHidden(k))
            : !manager.IsHidden(node.Key);
        menu.Items.Add(MenuItem(anyShown ? "Hide" : "Show", () => manager.Toggle(node.Key, node.IsFolder)));
        if (node.IsFolder)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItem("Add images here…", () => manager.AddFromDialog(this, node.Key)));
            menu.Items.Add(MenuItem("New folder here…", () => NewFolder(node.Key)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("Rename…  (F2)", () => Rename(node)));
        menu.Items.Add(MenuItem("Delete  (Del)", () => Delete(node)));
        menu.Items.Add(MenuItem("Show in Explorer", () => manager.OpenInExplorer(node.Key)));
    }

    void Select(string key)
    {
        if (!nodes.TryGetValue("f:" + key, out var node)) return;
        for (string parent = OverlayManager.ParentOf(key); parent.Length > 0; parent = OverlayManager.ParentOf(parent))
            if (nodes.TryGetValue("d:" + parent, out var folder)) folder.Item.IsExpanded = true;
        node.Item.IsSelected = true;
        node.Item.BringIntoView();
    }

    void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    string TargetFolderOfSelection() => selected switch
    {
        null => "",
        { IsFolder: true } folder => folder.Key,
        var file => OverlayManager.ParentOf(file.Key),
    };

    void OnTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (selected == null || e.OriginalSource is TextBox) return;
        if (e.Key == Key.F2) { Rename(selected); e.Handled = true; }
        else if (e.Key == Key.Delete) { Delete(selected); e.Handled = true; }
        else if (e.Key == Key.Space) { manager.Toggle(selected.Key, selected.IsFolder); e.Handled = true; }
    }

    // --- Key combination fields ------------------------------------------------

    TextBox MakeHotKeyBox(Node node)
    {
        var box = new TextBox
        {
            Width = HotKeyBoxWidth,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(3, 2, 3, 2),
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            IsUndoEnabled = false,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            ContextMenu = null,
        };
        box.GotKeyboardFocus += (_, _) =>
        {
            manager.SuspendHotKeys(true);
            box.Text = "Press keys…";
            box.Foreground = SystemColors.ControlTextBrush;
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            manager.SuspendHotKeys(false);
            RefreshHotKeyBox(node);
        };
        box.PreviewKeyDown += (_, e) => OnHotKeyKeyDown(node, box, e);
        box.PreviewMouseRightButtonUp += (_, e) =>
        {
            // Right-click removes the combination.
            if (manager.HotKeyOf(node.Key, node.IsFolder) == null) return;
            manager.SetHotKey(node.Key, node.IsFolder, null);
            e.Handled = true;
        };
        return box;
    }

    void OnHotKeyKeyDown(Node node, TextBox box, KeyEventArgs e)
    {
        Key key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key,
        };
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Tab && modifiers == ModifierKeys.None) return; // let Tab move on
        e.Handled = true;

        if (key == Key.Escape && modifiers == ModifierKeys.None) { tree.Focus(); return; }
        if (key is Key.Back or Key.Delete && modifiers == ModifierKeys.None)
        {
            manager.SetHotKey(node.Key, node.IsFolder, null);
            tree.Focus();
            return;
        }
        if (HotKeyCombo.IsModifierKey(key) || key is Key.None or Key.DeadCharProcessed)
        {
            box.Text = HotKeyCombo.FormatModifiers(modifiers) + "…";
            return;
        }

        string? error = manager.SetHotKey(node.Key, node.IsFolder, new HotKeyCombo(modifiers, key));
        if (error != null)
        {
            ShowStatus(error, isError: true);
            box.Text = "Press keys…";
            return;
        }
        tree.Focus();
    }

    void RefreshHotKeyBox(Node node)
    {
        var box = node.HotKeyBox!;
        if (box.IsKeyboardFocused) return;
        string? text = manager.HotKeyOf(node.Key, node.IsFolder);
        bool failed = text != null && manager.HotKeyFailed(node.Key, node.IsFolder);
        box.Text = text ?? "Set key…";
        box.Foreground = text == null ? Brushes.Gray : failed ? ErrorBrush : SystemColors.ControlTextBrush;
        box.BorderBrush = failed ? ErrorBrush : SystemColors.ActiveBorderBrush;
        string what = node.IsFolder ? "everything in this folder" : "this image";
        box.ToolTip = failed
            ? $"Another program already uses {text}, so it doesn't work here. Click and pick another combination."
            : text == null
                ? $"Click, then press a key combination that shows/hides {what}."
                : $"{text} shows/hides {what}.\nClick to change it. Backspace or right-click removes it.";
    }

    // --- Details panel ---------------------------------------------------------

    void BuildDetails()
    {
        if (updating) return;
        previewImage = null;
        titleText = infoText = stateText = opacityValue = rotationValue = facingText = null;
        defaultFacingBox = null;
        moveCheck = followCheck = useAreasCheck = allMonitorsCheck = null;
        monitorPanel = null;
        monitorNote = null;
        monitorChecks.Clear();
        monitorLayout = "";
        pathButton = null;
        speedSlider = null;
        speedValue = moveStateText = null;
        randomPauseRadio = fixedPauseRadio = null;
        pauseMinBox = pauseMaxBox = pauseFixedBox = null;
        showHideButton = null;
        opacitySlider = rotationSlider = null;
        widthBox = leftBox = topBox = null;
        sharpCheck = null;
        sizeButtons.Clear();
        pathPointsPanel = null;
        pathPointBoxes.Clear();
        pathPointFlips.Clear();

        var panel = new StackPanel();
        if (selected is { IsFolder: false } file) BuildFileDetails(panel, file);
        else BuildFolderDetails(panel, selected);
        detailsHost.Content = panel;
        UpdateDetails();
        if (selected is { IsFolder: false } f) LoadPreview(f.Key);
    }

    void BuildFileDetails(StackPanel panel, Node node)
    {
        string key = node.Key;
        previewImage = new Image { Stretch = Stretch.Uniform, MaxHeight = 240 };
        RenderOptions.SetBitmapScalingMode(previewImage, BitmapScalingMode.HighQuality);
        panel.Children.Add(new Border
        {
            Background = PreviewBackground,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6),
            MinHeight = 120,
            Child = previewImage,
        });

        titleText = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        infoText = new TextBlock { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
        stateText = new TextBlock { Margin = new Thickness(0, 2, 0, 8), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(titleText);
        panel.Children.Add(infoText);
        panel.Children.Add(stateText);

        showHideButton = MakeButton("Hide", () => manager.Toggle(key, false));
        showHideButton.HorizontalAlignment = HorizontalAlignment.Left;
        showHideButton.MinWidth = 90;
        panel.Children.Add(showHideButton);

        panel.Children.Add(SectionHeader("Opacity"));
        opacitySlider = new Slider
        {
            Minimum = OverlayWindow.MinImageOpacity * 100,
            Maximum = 100,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            SmallChange = 1,
            LargeChange = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        opacitySlider.ValueChanged += (_, e) =>
        {
            if (!updating) manager.SetOpacity(key, e.NewValue / 100);
        };
        opacityValue = new TextBlock { Width = 42, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(Columns(opacitySlider, opacityValue));

        panel.Children.Add(SectionHeader("Width (px)"));
        widthBox = NumberBox(value => manager.SetWidth(key, value));
        var sizes = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var (label, factor) in new[] { ("Original", 1.0), ("50%", 0.5), ("200%", 2.0), ("300%", 3.0) })
        {
            var button = MakeButton(label, () =>
            {
                if (NativeSize(key) is { } native)
                    manager.SetWidth(key, manager.OriginalWidth(key, native.Width) * factor);
            });
            button.ToolTip = $"{label} of the image's real size (one image pixel per screen pixel)";
            sizeButtons.Add(button);
            sizes.Children.Add(button);
        }
        panel.Children.Add(Columns(widthBox, sizes, stretchFirst: false));

        panel.Children.Add(SectionHeader("Rotation"));
        rotationSlider = new Slider
        {
            Minimum = -180,
            Maximum = 180,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            SmallChange = 1,
            LargeChange = 15,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rotationSlider.ValueChanged += (_, e) =>
        {
            if (!updating) manager.SetRotation(key, e.NewValue);
        };
        rotationValue = new TextBlock { Width = 42, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(Columns(rotationSlider, rotationValue));
        var angles = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        angles.Children.Add(MakeButton("0°", () => manager.SetRotation(key, 0)));
        angles.Children.Add(MakeButton("↺ 90°", () => manager.SetRotation(key, manager.EntryFor(key).Rotation - 90)));
        angles.Children.Add(MakeButton("↻ 90°", () => manager.SetRotation(key, manager.EntryFor(key).Rotation + 90)));
        angles.Children.Add(MakeButton("180°", () => manager.SetRotation(key, 180)));
        panel.Children.Add(angles);

        panel.Children.Add(SectionHeader("Facing"));
        facingText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var flipButton = MakeButton("Flip ⇆", () => manager.Flip(key));
        flipButton.ToolTip = "Mirror the image left-to-right";
        var facingRow = new WrapPanel();
        facingRow.Children.Add(facingText);
        facingRow.Children.Add(flipButton);
        panel.Children.Add(facingRow);
        defaultFacingBox = new ComboBox
        {
            ItemsSource = new[] { FacingDirection.Left, FacingDirection.Right },
            MinWidth = 80,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "The way the image faces in its file",
        };
        defaultFacingBox.SelectionChanged += (_, _) =>
        {
            if (!updating && defaultFacingBox.SelectedItem is FacingDirection direction)
                manager.SetDefaultFacing(key, direction);
        };
        var defaultRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        defaultRow.Children.Add(new TextBlock { Text = "Default facing:  ", VerticalAlignment = VerticalAlignment.Center });
        defaultRow.Children.Add(defaultFacingBox);
        panel.Children.Add(defaultRow);

        panel.Children.Add(SectionHeader("Movement"));
        moveCheck = new CheckBox { Content = "Move randomly", ToolTip = "Walks to random points on the chosen monitors, pausing at each. Frozen while in edit mode." };
        moveCheck.Click += (_, _) => manager.SetMoveRandomly(key, moveCheck.IsChecked == true);
        panel.Children.Add(moveCheck);
        panel.Children.Add(new TextBlock { Text = "Random walks go to:", Foreground = Brushes.Gray, Margin = new Thickness(20, 4, 0, 2) });
        monitorPanel = new StackPanel { Margin = new Thickness(20, 0, 0, 0) };
        panel.Children.Add(monitorPanel);
        monitorNote = new TextBlock { Foreground = Brushes.Gray, Margin = new Thickness(20, 2, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        panel.Children.Add(monitorNote);
        useAreasCheck = new CheckBox
        {
            Content = "Use areas (stay in green, go around red)",
            Margin = new Thickness(20, 4, 0, 0),
            ToolTip = "Random walks obey the active areas (toolbar: Areas).",
        };
        useAreasCheck.Click += (_, _) => manager.SetUseAreas(key, useAreasCheck.IsChecked == true);
        panel.Children.Add(useAreasCheck);
        followCheck = new CheckBox
        {
            Content = "Follow manual path",
            Margin = new Thickness(0, 4, 0, 0),
            ToolTip = "Walks the drawn points one by one, then back, pausing only at both ends. A loop goes round and round without pausing.",
        };
        followCheck.Click += (_, _) => manager.SetFollowPath(key, followCheck.IsChecked == true);
        panel.Children.Add(followCheck);
        pathButton = MakeButton("Set manual movement path", () => manager.StartPathDrawing(key));
        pathButton.HorizontalAlignment = HorizontalAlignment.Left;
        pathButton.Margin = new Thickness(0, 6, 0, 0);
        pathButton.ToolTip = "Starts at the image's current position. Click to add points (hold Ctrl for a straight line), right-click or Enter to finish, " +
            "Backspace to undo, Esc to cancel (keeps the old path). Clicking on the first point closes the path into a loop and finishes.";
        panel.Children.Add(pathButton);
        pathPointsPanel = new StackPanel { Margin = new Thickness(20, 6, 0, 0) };
        panel.Children.Add(pathPointsPanel);
        moveStateText = new TextBlock { Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 4), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(moveStateText);

        speedSlider = new Slider
        {
            Minimum = 10,
            Maximum = 1000,
            TickFrequency = 5,
            IsSnapToTickEnabled = true,
            SmallChange = 5,
            LargeChange = 50,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Speed in screen pixels per second (at 100% scale)",
        };
        speedSlider.ValueChanged += (_, e) =>
        {
            if (!updating) manager.SetMovement(key, m => m.Speed = e.NewValue);
        };
        speedValue = new TextBlock { Width = 60, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var speedRow = Columns(speedSlider, speedValue);
        var speedLabel = new TextBlock { Text = "Speed", Margin = new Thickness(0, 4, 0, 0) };
        panel.Children.Add(speedLabel);
        panel.Children.Add(speedRow);

        panel.Children.Add(new TextBlock { Text = "Pause at each point", Margin = new Thickness(0, 6, 0, 2) });
        randomPauseRadio = new RadioButton { Content = "Random, from ", GroupName = "pauseMode", VerticalAlignment = VerticalAlignment.Center };
        randomPauseRadio.Checked += (_, _) =>
        {
            if (!updating) manager.SetMovement(key, m => m.PauseMode = PauseMode.Random);
        };
        pauseMinBox = NumberBox(value => manager.SetMovement(key, m => m.PauseMinSeconds = value));
        pauseMaxBox = NumberBox(value => manager.SetMovement(key, m => m.PauseMaxSeconds = value));
        pauseMinBox.Width = pauseMaxBox.Width = 50;
        var randomRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        randomRow.Children.Add(randomPauseRadio);
        randomRow.Children.Add(pauseMinBox);
        randomRow.Children.Add(new TextBlock { Text = "  to  ", VerticalAlignment = VerticalAlignment.Center });
        randomRow.Children.Add(pauseMaxBox);
        randomRow.Children.Add(new TextBlock { Text = "  s (new each time)", VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(randomRow);

        fixedPauseRadio = new RadioButton { Content = "Fixed ", GroupName = "pauseMode", VerticalAlignment = VerticalAlignment.Center };
        fixedPauseRadio.Checked += (_, _) =>
        {
            if (!updating) manager.SetMovement(key, m => m.PauseMode = PauseMode.Fixed);
        };
        pauseFixedBox = NumberBox(value => manager.SetMovement(key, m => m.PauseSeconds = value));
        pauseFixedBox.Width = 50;
        var fixedRow = new StackPanel { Orientation = Orientation.Horizontal };
        fixedRow.Children.Add(fixedPauseRadio);
        fixedRow.Children.Add(pauseFixedBox);
        fixedRow.Children.Add(new TextBlock { Text = "  s", VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(fixedRow);

        panel.Children.Add(SectionHeader("Position on screen (left, top)"));
        leftBox = NumberBox(value => manager.SetPosition(key, value, manager.EntryFor(key).Top ?? 0));
        topBox = NumberBox(value => manager.SetPosition(key, manager.EntryFor(key).Left ?? 0, value));
        var position = new StackPanel { Orientation = Orientation.Horizontal };
        position.Children.Add(leftBox);
        position.Children.Add(new TextBlock { Text = "  ,  ", VerticalAlignment = VerticalAlignment.Center });
        position.Children.Add(topBox);
        panel.Children.Add(position);

        sharpCheck = new CheckBox { Content = "Sharp pixels (for pixel art)", Margin = new Thickness(0, 14, 0, 0) };
        sharpCheck.Click += (_, _) => manager.SetPixelated(key, sharpCheck.IsChecked == true);
        panel.Children.Add(sharpCheck);

        if (OverlayManager.IsTopLevel(key))
            panel.Children.Add(Note("Set a key combination for this image in the list on the left."));
        else
            panel.Children.Add(Note("Key combinations can only be set for items directly in the assets folder. " +
                "This image is shown and hidden by its folder's key."));

        panel.Children.Add(ActionRow(
            MakeButton("Rename…", () => Rename(node)),
            MakeButton("Delete", () => Delete(node)),
            MakeButton("Show in Explorer", () => manager.OpenInExplorer(key))));
    }

    // "All monitors" plus one checkbox per monitor (left to right, as arranged in Windows), and
    // one for each chosen monitor that isn't connected now, so it can still be unticked.
    void UpdateMonitorChecks(string key, MovementSettings move)
    {
        if (monitorPanel == null) return;
        var connected = Native.Monitors();
        var chosen = move.Monitors;
        var missing = chosen?.Where(d => !connected.Any(m => m.Device.Equals(d, StringComparison.OrdinalIgnoreCase))).ToList()
            ?? new List<string>();

        string layout = string.Join("|", connected.Select(m =>
            $"{m.Device}:{m.Bounds.Left},{m.Bounds.Top},{m.Bounds.Right},{m.Bounds.Bottom},{m.Primary}")) + "#" + string.Join("|", missing);
        if (layout != monitorLayout)
        {
            monitorLayout = layout;
            monitorPanel.Children.Clear();
            monitorChecks.Clear();

            allMonitorsCheck = new CheckBox { Content = "All monitors" };
            allMonitorsCheck.Click += (_, _) =>
            {
                if (allMonitorsCheck.IsChecked == true) manager.SetRandomMonitors(key, null);
                else manager.SetRandomMonitors(key, new List<string> { MonitorOf(key) ?? connected.FirstOrDefault(m => m.Primary)?.Device ?? "" });
            };
            monitorPanel.Children.Add(allMonitorsCheck);

            foreach (var m in connected)
            {
                int w = m.Bounds.Right - m.Bounds.Left, h = m.Bounds.Bottom - m.Bounds.Top;
                AddMonitorCheck(key, m.Device, $"{m.ShortName}  ({w} × {h}{(m.Primary ? ", main display" : "")})",
                    $"At {m.Bounds.Left}, {m.Bounds.Top} (physical pixels)");
            }
            foreach (var device in missing)
                AddMonitorCheck(key, device, $"{device.Replace(@"\\.\", "")}  (not connected)", "Used again when it is connected");
        }

        allMonitorsCheck!.IsChecked = chosen == null;
        foreach (var (box, device) in monitorChecks)
        {
            box.IsEnabled = chosen != null;
            box.IsChecked = chosen == null || chosen.Contains(device, StringComparer.OrdinalIgnoreCase);
        }
        bool noneConnected = chosen != null && missing.Count == chosen.Count;
        monitorNote!.Text = "None of the chosen monitors is connected, so it walks on all of them.";
        monitorNote.Visibility = noneConnected ? Visibility.Visible : Visibility.Collapsed;
    }

    void AddMonitorCheck(string key, string device, string text, string tip)
    {
        var box = new CheckBox { Content = text, ToolTip = tip, Margin = new Thickness(0, 2, 0, 0) };
        box.Click += (_, _) =>
        {
            var list = manager.EntryFor(key).Movement.Monitors?.ToList() ?? new List<string>();
            list.RemoveAll(d => d.Equals(device, StringComparison.OrdinalIgnoreCase));
            if (box.IsChecked == true) list.Add(device);
            if (list.Count == 0)
            {
                box.IsChecked = true; // at least one stays chosen; tick "All monitors" for all
                return;
            }
            manager.SetRandomMonitors(key, list);
        };
        monitorChecks.Add((box, device));
        monitorPanel!.Children.Add(box);
    }

    // The monitor the image's center is on, or null if it isn't showing.
    string? MonitorOf(string key)
    {
        if (manager.WindowFor(key) is not { } window) return null;
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !Native.GetWindowRect(hwnd, out var r)) return null;
        int x = (r.Left + r.Right) / 2, y = (r.Top + r.Bottom) / 2;
        return Native.Monitors().FirstOrDefault(m => x >= m.Bounds.Left && x < m.Bounds.Right && y >= m.Bounds.Top && y < m.Bounds.Bottom)?.Device;
    }

    void BuildFolderDetails(StackPanel panel, Node? node)
    {
        string key = node?.Key ?? "";
        panel.Children.Add(new TextBlock { Text = GlyphFolder, FontFamily = IconFont, FontSize = 48, Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xA5, 0x2B)) });
        titleText = new TextBlock
        {
            Text = node == null ? "assets" : OverlayManager.NameOf(key),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        infoText = new TextBlock { Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(titleText);
        panel.Children.Add(infoText);

        panel.Children.Add(ActionRow(
            MakeButton("Show all", () => manager.SetHidden(manager.FilesUnder(key), false)),
            MakeButton("Hide all", () => manager.SetHidden(manager.FilesUnder(key), true))));
        panel.Children.Add(ActionRow(
            MakeButton("Add images here…", () => manager.AddFromDialog(this, key)),
            MakeButton("New folder here…", () => NewFolder(key))));

        if (node != null)
        {
            if (OverlayManager.IsTopLevel(key))
                panel.Children.Add(Note("Set a key combination for this folder in the list on the left. " +
                    "Pressing it hides everything in the folder if anything is showing, otherwise shows everything."));
            panel.Children.Add(ActionRow(
                MakeButton("Rename…", () => Rename(node)),
                MakeButton("Delete", () => Delete(node)),
                MakeButton("Show in Explorer", () => manager.OpenInExplorer(key))));
        }
        else
        {
            panel.Children.Add(Note(
                "Select an image or folder on the left to change it.\n\n" +
                "• Drag images onto a folder to move them; drop files from Explorer to add them.\n" +
                "• Click the eye to show or hide; click a key field and press a combination to set a hotkey.\n" +
                "• Ctrl+Alt+O switches edit mode, where you drag overlays around on screen.\n" +
                "• F2 renames, Del sends to the Recycle Bin, Space shows/hides.\n\n" +
                $"Layout is saved in {manager.LayoutFile}"));
            panel.Children.Add(ActionRow(MakeButton("Open assets folder", manager.OpenAssetsFolder)));
        }
    }

    void UpdateDetails()
    {
        if (titleText == null) return;
        updating = true;
        try
        {
            if (selected is { IsFolder: false } node) UpdateFileDetails(node.Key);
            else
            {
                string key = selected?.Key ?? "";
                var inside = manager.FilesUnder(key).ToList();
                int shown = inside.Count(k => !manager.IsHidden(k));
                int subfolders = manager.Folders.Count(f => OverlayManager.ParentOf(f).Equals(key, StringComparison.OrdinalIgnoreCase));
                infoText!.Text = $"{inside.Count} image(s), {shown} showing" + (subfolders > 0 ? $" · {subfolders} subfolder(s)" : "");
            }
        }
        finally
        {
            updating = false;
        }
    }

    void UpdateFileDetails(string key)
    {
        var entry = manager.EntryFor(key);
        var window = manager.WindowFor(key);
        bool hidden = manager.IsHidden(key);
        var native = NativeSize(key);

        titleText!.Text = OverlayManager.NameOf(key);
        string folder = OverlayManager.ParentOf(key);
        string size = native is { } n ? $"{n.Width} × {n.Height} px" : "";
        infoText!.Text = string.Join("  ·  ", new[] { folder.Length > 0 ? $"in {folder}" : "", size, Path.GetExtension(key).TrimStart('.').ToUpperInvariant() }
            .Where(s => s.Length > 0));
        stateText!.Text = hidden ? "Hidden" : window != null ? $"Showing ({window.Describe()})" : "Loading…";
        showHideButton!.Content = hidden ? "Show" : "Hide";

        opacitySlider!.Value = Math.Round(entry.Opacity * 100);
        opacityValue!.Text = $"{entry.Opacity * 100:0}%";
        rotationSlider!.Value = Math.Round(entry.Rotation);
        rotationValue!.Text = $"{entry.Rotation:0.#}°";
        facingText!.Text = $"Facing {entry.CurrentFacing.ToString().ToLowerInvariant()}" + (entry.Flipped ? " (flipped)" : "");
        defaultFacingBox!.SelectedItem = entry.DefaultFacing;

        var move = entry.Movement;
        int pathPoints = move.Path?.Count ?? 0;
        bool following = move.FollowPath && pathPoints >= 2;
        moveCheck!.IsChecked = move.Enabled;
        UpdateMonitorChecks(key, move);
        useAreasCheck!.IsChecked = move.UseAreas;
        int activeAreas = manager.Areas.Count(a => a.Active);
        useAreasCheck.Content = $"Use areas (stay in green, go around red) - {(activeAreas == 0 ? "none active" : $"{activeAreas} active")}";
        followCheck!.IsChecked = move.FollowPath;
        followCheck.IsEnabled = pathPoints >= 2;
        followCheck.Content = pathPoints >= 2 ? $"Follow manual path ({pathPoints} points{(move.Loop ? ", loop" : "")})" : "Follow manual path (no path yet)";
        pathButton!.IsEnabled = window != null;
        UpdatePathPoints(key, move.Path);
        moveStateText!.Text = !move.Enabled && !following ? (window == null ? "Show it to draw a path." : "Stays where you put it.")
            : hidden ? "Hidden: not moving; it carries on when shown."
            : manager.EditMode ? "Frozen while in edit mode."
            : manager.AreaEditMode ? "Paused while in area edit mode."
            : move.TargetX != null
                ? following ? $"Walking to point {move.PathIndex + 1} of {pathPoints}{(move.PathForward ? "" : " (on the way back)")}."
                            : $"Walking to {move.TargetX:0}, {move.TargetY:0}{(move.Route is { Count: > 0 } r ? $" ({r.Count} more turn{(r.Count == 1 ? "" : "s")} around the areas)" : "")}."
            : $"Pausing ({move.PauseRemaining:0.#} s left).";
        speedSlider!.Value = Math.Clamp(move.Speed, speedSlider.Minimum, speedSlider.Maximum);
        speedValue!.Text = $"{move.Speed:0} px/s";
        randomPauseRadio!.IsChecked = move.PauseMode == PauseMode.Random;
        fixedPauseRadio!.IsChecked = move.PauseMode == PauseMode.Fixed;
        SetBox(pauseMinBox!, move.PauseMinSeconds.ToString("0.##", CultureInfo.CurrentCulture));
        SetBox(pauseMaxBox!, move.PauseMaxSeconds.ToString("0.##", CultureInfo.CurrentCulture));
        SetBox(pauseFixedBox!, move.PauseSeconds.ToString("0.##", CultureInfo.CurrentCulture));
        SetBox(widthBox!, entry.Width?.ToString("0", CultureInfo.CurrentCulture) ?? "auto");
        SetBox(leftBox!, entry.Left?.ToString("0", CultureInfo.CurrentCulture) ?? "");
        SetBox(topBox!, entry.Top?.ToString("0", CultureInfo.CurrentCulture) ?? "");
        sharpCheck!.IsChecked = entry.Pixelated;
        foreach (var button in sizeButtons) button.IsEnabled = native != null;
    }

    // One "Point N - Rotate: [ ]°" row per path point. Rows are rebuilt only when the number of
    // points changes, so a box being typed in keeps its focus.
    void UpdatePathPoints(string key, List<PathPoint>? path)
    {
        int count = path?.Count ?? 0;
        if (pathPointBoxes.Count != count)
        {
            pathPointsPanel!.Children.Clear();
            pathPointBoxes.Clear();
            pathPointFlips.Clear();
            for (int i = 0; i < count; i++)
            {
                int index = i;
                var box = NumberBox(value => manager.SetPathPointRotate(key, index, value));
                box.Width = 60;
                box.ToolTip = "Degrees it turns when it reaches this point (negative = the other way). " +
                    "Walking back, reaching the point again undoes the turn. At the first and last point it lasts for the whole trip, until it reaches the other end. On a loop it applies every lap, with nothing undone.";
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 3) };
                row.Children.Add(new TextBlock { Text = $"Point {i + 1}  -  Rotate:  ", VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(box);
                row.Children.Add(new TextBlock { Text = " °", VerticalAlignment = VerticalAlignment.Center });
                var flip = new CheckBox
                {
                    Content = "Flip",
                    Margin = new Thickness(14, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "Mirrors it around its own (tilted) axis when it reaches this point, after the rotation: on a wall that turns it around. " +
                        "Walking back, reaching the point again undoes the flip. At the first and last point it lasts for the whole trip, until it reaches the other end. On a loop it applies every lap, with nothing undone.",
                };
                flip.Click += (_, _) => manager.SetPathPointFlip(key, index, flip.IsChecked == true);
                row.Children.Add(flip);
                pathPointsPanel.Children.Add(row);
                pathPointBoxes.Add(box);
                pathPointFlips.Add(flip);
            }
        }
        for (int i = 0; i < count; i++)
        {
            SetBox(pathPointBoxes[i], path![i].Rotate.ToString("0.#", CultureInfo.CurrentCulture));
            pathPointFlips[i].IsChecked = path[i].Flip;
        }
    }

    static void SetBox(TextBox box, string text)
    {
        if (!box.IsKeyboardFocused) box.Text = text;
    }

    (int Width, int Height)? NativeSize(string key)
    {
        if (manager.WindowFor(key) is { } window) return (window.NativeWidth, window.NativeHeight);
        if (thumbs.TryGetValue(key, out var thumb)) return (thumb.Width, thumb.Height);
        return null;
    }

    // --- Thumbnails ------------------------------------------------------------

    void RequestThumbnails()
    {
        foreach (var node in nodes.Values.Where(n => !n.IsFolder))
        {
            string path = manager.FullPath(node.Key);
            DateTime stamp;
            try { stamp = File.GetLastWriteTimeUtc(path); }
            catch { continue; }
            if (thumbs.TryGetValue(node.Key, out var thumb))
            {
                node.Thumb!.Source = thumb.Image;
                if (thumb.Stamp == stamp) continue;
            }
            LoadThumbnail(node.Key, path, stamp);
        }
    }

    async void LoadThumbnail(string key, string path, DateTime stamp)
    {
        if (!thumbsLoading.Add(key)) return;
        await thumbGate.WaitAsync();
        try
        {
            var (image, width, height) = await Task.Run(() => ImageLoader.LoadThumbnail(path, ThumbPx));
            thumbs[key] = new ThumbInfo(stamp, image, width, height);
            if (nodes.TryGetValue("f:" + key, out var node)) node.Thumb!.Source = image;
            if (selected is { IsFolder: false } sel && sel.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                UpdateDetails();
                if (previewImage is { Source: null }) previewImage.Source = image;
            }
        }
        catch
        {
            // Unreadable or still being copied; the overlay itself reports load errors.
        }
        finally
        {
            thumbGate.Release();
            thumbsLoading.Remove(key);
            if (thumbsLoading.Count == 0) manager.TrimMemorySoon();
        }
    }

    async void LoadPreview(string key)
    {
        if (thumbs.TryGetValue(key, out var thumb)) previewImage!.Source = thumb.Image; // until the big one is ready
        string path = manager.FullPath(key);
        try
        {
            var (image, _, _) = await Task.Run(() => ImageLoader.LoadThumbnail(path, PreviewPx));
            if (selected is { IsFolder: false } sel && sel.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && previewImage != null)
                previewImage.Source = image;
        }
        catch
        {
        }
    }

    // --- File operations -------------------------------------------------------

    void NewFolder(string parentKey)
    {
        string? name = InputDialog.Ask(this, "New folder", "Folder name:", "New folder");
        if (name == null) return;
        if (manager.CreateFolder(parentKey, name) is { } error) ShowError(error);
    }

    void Rename(Node node)
    {
        string name = OverlayManager.NameOf(node.Key);
        int selectLength = node.IsFolder ? name.Length : Path.GetFileNameWithoutExtension(name).Length;
        string? newName = InputDialog.Ask(this, "Rename", $"New name for \"{name}\":", name, selectLength);
        if (newName == null || newName == name) return;
        if (manager.Rename(node.Key, node.IsFolder, newName) is { } error) ShowError(error);
    }

    void Delete(Node node)
    {
        string question = node.IsFolder
            ? $"Move the folder \"{node.Key}\" and the {manager.FilesUnder(node.Key).Count()} image(s) in it to the Recycle Bin?"
            : $"Move \"{node.Key}\" to the Recycle Bin?";
        if (MessageBox.Show(this, question, "Delete", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        if (manager.Delete(node.Key, node.IsFolder) is { } error) ShowError(error);
    }

    void ShowError(string message)
    {
        ShowStatus(message, isError: true);
        MessageBox.Show(this, message, "OnScreenGifs", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // --- Drag and drop ---------------------------------------------------------

    void OnTreeMouseDown(object sender, MouseButtonEventArgs e)
    {
        dragStart = e.GetPosition(tree);
        dragCandidate = IsInside<ButtonBase>(e.OriginalSource) || IsInside<TextBox>(e.OriginalSource)
            ? null
            : NodeFrom(e.OriginalSource);
    }

    void OnTreeMouseMove(object sender, MouseEventArgs e)
    {
        if (dragCandidate == null || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(tree) - dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var node = dragCandidate;
        dragCandidate = null;
        DragDrop.DoDragDrop(tree, new DataObject(DragFormat, node.Id), DragDropEffects.Move);
        SetDropHighlight(null);
    }

    void OnTreeDragOver(object sender, DragEventArgs e)
    {
        var target = NodeFrom(e.OriginalSource);
        string folder = DropFolder(target);
        if (e.Data.GetDataPresent(DragFormat) && nodes.TryGetValue((string)e.Data.GetData(DragFormat), out var dragged))
        {
            bool allowed = !OverlayManager.ParentOf(dragged.Key).Equals(folder, StringComparison.OrdinalIgnoreCase)
                && !(dragged.IsFolder && (folder.Equals(dragged.Key, StringComparison.OrdinalIgnoreCase)
                     || folder.StartsWith(dragged.Key + "/", StringComparison.OrdinalIgnoreCase)));
            e.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effects = DragDropEffects.Copy;
        else e.Effects = DragDropEffects.None;

        SetDropHighlight(e.Effects == DragDropEffects.None ? null
            : folder.Length > 0 && nodes.TryGetValue("d:" + folder, out var f) ? f.Row : null);
        e.Handled = true;
    }

    void OnTreeDrop(object sender, DragEventArgs e)
    {
        SetDropHighlight(null);
        string folder = DropFolder(NodeFrom(e.OriginalSource));
        if (e.Data.GetDataPresent(DragFormat) && nodes.TryGetValue((string)e.Data.GetData(DragFormat), out var dragged))
        {
            if (manager.MoveInto(dragged.Key, dragged.IsFolder, folder) is { } error) ShowError(error);
        }
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            manager.AddFiles(paths, folder);
        }
        e.Handled = true;
    }

    // Dropping on a folder puts it in that folder; on an image, next to that image; on empty
    // space, in the assets folder itself.
    static string DropFolder(Node? target) => target switch
    {
        null => "",
        { IsFolder: true } folder => folder.Key,
        var file => OverlayManager.ParentOf(file.Key),
    };

    void SetDropHighlight(Grid? row)
    {
        if (dropHighlight == row) return;
        if (dropHighlight != null) dropHighlight.Background = Brushes.Transparent;
        dropHighlight = row;
        if (row != null) row.Background = DropBrush;
    }

    static Node? NodeFrom(object source)
    {
        for (var current = source as DependencyObject; current != null; current = TreeParent(current))
            if (current is TreeViewItem { Tag: Node node }) return node;
        return null;
    }

    static bool IsInside<T>(object source) where T : DependencyObject
    {
        for (var current = source as DependencyObject; current != null; current = TreeParent(current))
        {
            if (current is T) return true;
            if (current is TreeViewItem) return false;
        }
        return false;
    }

    static DependencyObject? TreeParent(DependencyObject child) =>
        child is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(child)
            : LogicalTreeHelper.GetParent(child);

    // --- Status ----------------------------------------------------------------

    void OnLogged(string line)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnLogged(line));
            return;
        }
        logList.Items.Add(line);
        while (logList.Items.Count > 300) logList.Items.RemoveAt(0);
        logList.ScrollIntoView(line);
        if (statusText.Foreground != ErrorBrush || !statusTimer.IsEnabled) ShowStatus(line, isError: false);
    }

    void ShowStatus(string message, bool isError)
    {
        statusText.Text = message;
        statusText.Foreground = isError ? ErrorBrush : SystemColors.ControlTextBrush;
        statusTimer.Stop();
        if (isError) statusTimer.Start();
    }

    // --- Updates ---------------------------------------------------------------

    Updater.Release? pendingUpdate; // found by "Check for updates", fetched by "Download update"

    async Task OnUpdateClick(Button button)
    {
        button.IsEnabled = false;
        try
        {
            if (pendingUpdate == null)
            {
                button.Content = "Checking…";
                string current = Updater.ShortVersion(Updater.CurrentVersion);
                var latest = await Updater.GetLatestAsync();
                if (latest != null && latest.Version > Updater.CurrentVersion)
                {
                    pendingUpdate = latest;
                    OverlayManager.Log($"Update available: {latest.Tag} (this is v{current})");
                }
                else
                {
                    OverlayManager.Log($"Checked for updates: v{current} is up to date");
                }
            }
            else
            {
                var release = pendingUpdate;
                OverlayManager.Log($"Downloading {release.Tag}…");
                var progress = new Progress<int>(p => button.Content = $"Downloading… {p}%");
                await Updater.DownloadAndStartAsync(release, progress);
                OverlayManager.Log($"Downloaded {release.Tag}, restarting");
                manager.Quit();
                return;
            }
        }
        catch (Exception ex)
        {
            OverlayManager.Log($"ERROR: Update {(pendingUpdate == null ? "check" : "download")} failed: {ex.Message}");
        }
        button.Content = pendingUpdate == null ? "Check for updates" : "Download update";
        button.IsEnabled = true;
    }

    // --- Small builders --------------------------------------------------------

    static Button MakeButton(string text, Action onClick)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 6, 4) };
        button.Click += (_, _) => onClick();
        return button;
    }

    static MenuItem MenuItem(string header, Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        return item;
    }

    static FrameworkElement Gap() => new Border { Width = 12 };

    static TextBlock SectionHeader(string text) =>
        new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 4) };

    static TextBlock Note(string text) =>
        new() { Text = text, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) };

    static WrapPanel ActionRow(params Button[] buttons)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        foreach (var button in buttons) row.Children.Add(button);
        return row;
    }

    static Grid Columns(FrameworkElement first, FrameworkElement second, bool stretchFirst = true)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = stretchFirst ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = stretchFirst ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(second, 1);
        second.Margin = new Thickness(8, 0, 0, 0);
        grid.Children.Add(first);
        grid.Children.Add(second);
        return grid;
    }

    // A text box for a number, applied on Enter or when it loses focus.
    TextBox NumberBox(Action<double> apply)
    {
        var box = new TextBox { Width = 80, Padding = new Thickness(3, 2, 3, 2), VerticalAlignment = VerticalAlignment.Top };
        void Commit()
        {
            string text = box.Text.Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                apply(value);
            else UpdateDetails();
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Commit();
            box.SelectAll();
            e.Handled = true;
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            Commit();
            UpdateDetails();
        };
        return box;
    }

    static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}

// A small "type a name" dialog.
static class InputDialog
{
    public static string? Ask(Window owner, string title, string prompt, string initial, int selectLength = -1)
    {
        var box = new TextBox { Text = initial, MinWidth = 340, Margin = new Thickness(0, 6, 0, 12), Padding = new Thickness(3, 2, 3, 2) };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 84, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 84 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = prompt });
        panel.Children.Add(box);
        panel.Children.Add(buttons);

        var dialog = new Window
        {
            Title = title,
            Owner = owner,
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) =>
        {
            box.Focus();
            box.Select(0, selectLength < 0 ? box.Text.Length : Math.Min(selectLength, box.Text.Length));
        };
        return dialog.ShowDialog() == true ? box.Text : null;
    }
}
