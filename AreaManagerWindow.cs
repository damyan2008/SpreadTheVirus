using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace OnScreenGifs;

// The "Areas" window: add, remove, switch on/off and edit the global keep-in / avoid areas,
// show them on screen, and switch area edit mode (move and resize them on screen).
sealed class AreaManagerWindow : Window
{
    static readonly Brush GreenBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x2E, 0xCC, 0x40)));
    static readonly Brush RedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x41, 0x36)));

    sealed class Row
    {
        public required Area Area;
        public CheckBox Active = null!;
        public Border Swatch = null!;
        public TextBox Name = null!;
        public ComboBox Kind = null!;
        public TextBox X = null!, Y = null!, W = null!, H = null!;
    }

    readonly OverlayManager manager;
    readonly ToggleButton showToggle, editToggle;
    readonly StackPanel rowsPanel;
    readonly TextBlock emptyText;
    readonly List<Row> rows = new();
    bool updating;

    public AreaManagerWindow(OverlayManager manager, Window owner)
    {
        this.manager = manager;
        Owner = owner;
        Title = "Areas - OnScreenGifs";
        Width = 760;
        Height = 460;
        MinWidth = 600;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;

        var toolbar = new WrapPanel { Margin = new Thickness(8, 8, 8, 4) };
        toolbar.Children.Add(MakeButton("Add keep-in area", () => manager.StartAreaDrawing(AreaKind.KeepIn),
            "Drag a rectangle on screen. Esc = cancel"));
        toolbar.Children.Add(MakeButton("Add avoid area", () => manager.StartAreaDrawing(AreaKind.Avoid),
            "Drag a rectangle on screen. Esc = cancel"));
        toolbar.Children.Add(new Border { Width = 12 });
        showToggle = new ToggleButton { Content = "Show areas", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 6, 4) };
        showToggle.ToolTip = "Green = keep in, red = avoid, dashed = off";
        showToggle.Click += (_, _) => manager.SetShowAreas(showToggle.IsChecked == true);
        toolbar.Children.Add(showToggle);
        editToggle = new ToggleButton { Content = "Area edit mode", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 6, 4) };
        editToggle.ToolTip = "Pauses movement. Drag = move, edges = resize, right-click = menu, hold Ctrl = click through";
        editToggle.Click += (_, _) => manager.SetAreaEditMode(editToggle.IsChecked == true);
        toolbar.Children.Add(editToggle);

        // Column headers, then one row per area.
        var header = RowGrid();
        AddCell(header, 0, Header("On"));
        AddCell(header, 2, Header("Name"));
        AddCell(header, 3, Header("Type"));
        AddCell(header, 4, Header("X"));
        AddCell(header, 5, Header("Y"));
        AddCell(header, 6, Header("Width"));
        AddCell(header, 7, Header("Height"));
        header.Margin = new Thickness(10, 6, 10, 2);

        rowsPanel = new StackPanel { Margin = new Thickness(10, 0, 10, 0) };
        emptyText = new TextBlock
        {
            Text = "No areas yet.",
            Foreground = Brushes.Gray,
            Margin = new Thickness(10, 10, 10, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        var list = new StackPanel();
        list.Children.Add(rowsPanel);
        list.Children.Add(emptyText);
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var note = new TextBlock
        {
            Foreground = Brushes.Gray,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(10, 6, 10, 10),
            Text = $"Green: stay inside · Red: go around · Same type < {AreaMap.MergeGap} px apart = joined\n" +
                   "Random walks only, per image: \"Use areas\" · Screen pixels",
        };

        var root = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(note, Dock.Bottom);
        root.Children.Add(toolbar);
        root.Children.Add(header);
        root.Children.Add(note);
        root.Children.Add(scroll);
        Content = root;

        manager.AreasChanged += Refresh;
        manager.StateChanged += Refresh;
        Closed += (_, _) =>
        {
            manager.AreasChanged -= Refresh;
            manager.StateChanged -= Refresh;
        };
        Refresh();
    }

    void Refresh()
    {
        updating = true;
        try
        {
            showToggle.IsChecked = manager.ShowAreas;
            editToggle.IsChecked = manager.AreaEditMode;

            var areas = manager.Areas;
            if (rows.Count != areas.Count || rows.Where((r, i) => r.Area != areas[i]).Any())
            {
                rowsPanel.Children.Clear();
                rows.Clear();
                foreach (var area in areas) AddRow(area);
            }
            emptyText.Visibility = areas.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var row in rows)
            {
                var a = row.Area;
                row.Active.IsChecked = a.Active;
                row.Swatch.Background = a.Kind == AreaKind.KeepIn ? GreenBrush : RedBrush;
                row.Swatch.Opacity = a.Active ? 1 : 0.35;
                row.Kind.SelectedIndex = a.Kind == AreaKind.KeepIn ? 0 : 1;
                SetBox(row.Name, a.Name);
                SetBox(row.X, a.X.ToString(CultureInfo.CurrentCulture));
                SetBox(row.Y, a.Y.ToString(CultureInfo.CurrentCulture));
                SetBox(row.W, a.Width.ToString(CultureInfo.CurrentCulture));
                SetBox(row.H, a.Height.ToString(CultureInfo.CurrentCulture));
            }
        }
        finally
        {
            updating = false;
        }
    }

    void AddRow(Area area)
    {
        var row = new Row { Area = area };
        var grid = RowGrid();
        grid.Margin = new Thickness(0, 2, 0, 2);

        row.Active = new CheckBox { VerticalAlignment = VerticalAlignment.Center, ToolTip = "Applies to images" };
        row.Active.Click += (_, _) => manager.ChangeArea(area, a => a.Active = row.Active.IsChecked == true);
        AddCell(grid, 0, row.Active);

        row.Swatch = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
        AddCell(grid, 1, row.Swatch);

        row.Name = new TextBox { Padding = new Thickness(3, 2, 3, 2), Margin = new Thickness(0, 0, 6, 0) };
        Commit(row.Name, text => manager.ChangeArea(area, a => a.Name = text));
        AddCell(grid, 2, row.Name);

        row.Kind = new ComboBox { Margin = new Thickness(0, 0, 6, 0) };
        row.Kind.Items.Add("Keep in");
        row.Kind.Items.Add("Avoid");
        row.Kind.SelectionChanged += (_, _) =>
        {
            if (updating || row.Kind.SelectedIndex < 0) return;
            var kind = row.Kind.SelectedIndex == 0 ? AreaKind.KeepIn : AreaKind.Avoid;
            if (kind != area.Kind) manager.ChangeArea(area, a => a.Kind = kind);
        };
        AddCell(grid, 3, row.Kind);

        row.X = NumberBox(v => manager.ChangeArea(area, a => a.X = v));
        row.Y = NumberBox(v => manager.ChangeArea(area, a => a.Y = v));
        row.W = NumberBox(v => manager.ChangeArea(area, a => a.Width = v));
        row.H = NumberBox(v => manager.ChangeArea(area, a => a.Height = v));
        AddCell(grid, 4, row.X);
        AddCell(grid, 5, row.Y);
        AddCell(grid, 6, row.W);
        AddCell(grid, 7, row.H);

        var delete = MakeButton("Delete", () => manager.RemoveArea(area), "Remove");
        delete.Margin = new Thickness(0);
        AddCell(grid, 8, delete);

        rows.Add(row);
        rowsPanel.Children.Add(grid);
    }

    static Grid RowGrid()
    {
        var grid = new Grid();
        foreach (var width in new[] { 28.0, 22, -1, 96, 66, 66, 66, 66, 70 })
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = width < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width),
            });
        return grid;
    }

    static void AddCell(Grid grid, int column, UIElement element)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    static TextBlock Header(string text) => new() { Text = text, Foreground = Brushes.Gray };

    // Doesn't overwrite a box the user is typing in.
    static void SetBox(TextBox box, string text)
    {
        if (box.IsKeyboardFocusWithin || box.Text == text) return;
        box.Text = text;
    }

    // Applies on Enter or when the box loses focus.
    void Commit(TextBox box, Action<string> apply)
    {
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            apply(box.Text);
            box.SelectAll();
            e.Handled = true;
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            if (!updating) apply(box.Text);
            Refresh();
        };
    }

    TextBox NumberBox(Action<int> apply)
    {
        var box = new TextBox { Padding = new Thickness(3, 2, 3, 2), Margin = new Thickness(0, 0, 6, 0) };
        Commit(box, text =>
        {
            text = text.Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                apply((int)Math.Round(Math.Clamp(value, -100_000, 100_000)));
        });
        return box;
    }

    static Button MakeButton(string text, Action onClick, string tip)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 6, 4), ToolTip = tip };
        button.Click += (_, _) => onClick();
        return button;
    }

    static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
