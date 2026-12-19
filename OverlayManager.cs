using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace OnScreenGifs;

// Keeps one OverlayWindow per visible image in the assets folder (and its subfolders), watches
// the folder for changes, owns the hotkeys, and saves the layout.
//
// Images and folders are identified by a "key": their path relative to the assets folder with
// "/" between folders, e.g. "cats/funny.gif". The assets folder itself is the key "".
sealed class OverlayManager
{
    const int MaxLoadAttempts = 8;
    const int MaxLogLines = 300;
    // Hybrid GIF playback: a GIF whose frames fit these limits is fully pre-decoded (almost no
    // CPU during playback). Bigger GIFs are decoded one frame ahead in the background, which
    // uses little memory but some CPU. Raise these to trade memory for CPU, lower them for the reverse.
    const long PerGifCacheBytes = 128L * 1024 * 1024;
    const long TotalCacheBytes = 384L * 1024 * 1024;

    readonly string assetsDir;
    readonly SettingsStore settings;
    readonly Dictionary<string, OverlayWindow> windows = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> failedLoads = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> loading = new(StringComparer.OrdinalIgnoreCase);
    long reservedBytes; // cache budget promised to loads still running
    readonly DispatcherTimer rescanTimer;
    readonly DispatcherTimer saveTimer;
    readonly DispatcherTimer trimTimer;
    FileSystemWatcher? watcher;
    HotKeyHost? hotKeys;
    readonly List<int> hotKeyIds = new();
    readonly HashSet<string> failedHotKeys = new(StringComparer.OrdinalIgnoreCase);
    bool hotKeysSuspended;
    bool editHotKeyFailed;
    bool editMode;
    bool areaEditMode;
    readonly AreaLayer areaLayer;
    List<string> files = new();
    List<string> folders = new();

    // --- Log -----------------------------------------------------------------

    static readonly List<string> logLines = new();
    public static event Action<string>? Logged;
    public static IReadOnlyList<string> LogLines => logLines;

    public static void Log(string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss}  {message}";
        Debug.WriteLine(line);
        logLines.Add(line);
        if (logLines.Count > MaxLogLines) logLines.RemoveAt(0);
        Logged?.Invoke(line);
    }

    // --- Events for the manager window -------------------------------------

    public event Action? TreeChanged;              // files or folders were added, removed or renamed
    public event Action? StateChanged;             // shown/hidden, hotkeys or edit mode changed
    public event Action<string>? OverlayChanged;   // an overlay was moved, resized, etc.
    public event Action<string>? SelectRequested;  // an overlay was clicked in edit mode
    public event Action? WindowRequested;          // "Open manager" in an overlay's menu
    public event Action? AreasChanged;             // areas added, removed or changed; area modes

    public OverlayManager(string assetsDir)
    {
        this.assetsDir = assetsDir;
        settings = new SettingsStore(Path.Combine(Path.GetDirectoryName(assetsDir) ?? assetsDir, "overlays.json"));
        rescanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        rescanTimer.Tick += (_, _) => Rescan();
        saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        saveTimer.Tick += (_, _) => SaveNow();
        trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        trimTimer.Tick += (_, _) =>
        {
            trimTimer.Stop();
            if (loading.Count == 0) TrimMemory();
        };
        areaLayer = new AreaLayer(this);
    }

    public string AssetsDir => assetsDir;
    public string LayoutFile => settings.FilePath;
    public IReadOnlyList<string> Files => files;
    public IReadOnlyList<string> Folders => folders;
    public bool EditMode => editMode;
    public bool EditHotKeyFailed => editHotKeyFailed;
    public bool FullscreenOverlay => settings.FullscreenOverlay;

    // Global: keep all overlays above fullscreen games. Off = plain always-on-top, as before.
    public void SetFullscreenOverlay(bool on)
    {
        settings.FullscreenOverlay = on;
        TopmostKeeper.SetEnabled(on);
        Log(on
            ? "Fullscreen overlay ON: overlays are kept above fullscreen games (borderless / most Win10-11 fullscreen; not true exclusive fullscreen)."
            : "Fullscreen overlay OFF: normal always-on-top.");
        SaveNow();
        StateChanged?.Invoke();
    }

    public void Start()
    {
        settings.Load();
        Log($"Assets folder: {assetsDir}");
        Log($"Layout file: {settings.FilePath}");

        hotKeys = new HotKeyHost();
        Rescan();

        watcher = new FileSystemWatcher(assetsDir)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            IncludeSubdirectories = true,
        };
        FileSystemEventHandler changed = (_, _) => ScheduleRescan();
        watcher.Created += changed;
        watcher.Changed += changed;
        watcher.Deleted += changed;
        watcher.Renamed += (_, _) => ScheduleRescan();
        watcher.EnableRaisingEvents = true;

        TopmostKeeper.SetEnabled(settings.FullscreenOverlay);
        areaLayer.Refresh();
        RegisterHotKeys();
        if (editHotKeyFailed)
            Log("WARNING: Ctrl+Alt+O is already taken by another program. Use the Edit mode button instead.");
    }

    public void Stop()
    {
        SaveNow();
        TopmostKeeper.SetEnabled(false);
        AreaDrawer.CancelActive();
        areaLayer.CloseAll();
        hotKeys?.Dispose();
        watcher?.Dispose();
    }

    // --- Keys and paths ------------------------------------------------------

    public string FullPath(string key) =>
        key.Length == 0 ? assetsDir : Path.Combine(assetsDir, key.Replace('/', Path.DirectorySeparatorChar));

    string KeyOf(string fullPath) => Path.GetRelativePath(assetsDir, fullPath).Replace(Path.DirectorySeparatorChar, '/');

    public static string NameOf(string key) => key[(key.LastIndexOf('/') + 1)..];
    public static string ParentOf(string key) => key.LastIndexOf('/') is var i and >= 0 ? key[..i] : "";
    public static bool IsTopLevel(string key) => key.Length > 0 && !key.Contains('/');

    static bool IsUnder(string key, string folderKey) =>
        folderKey.Length == 0 || key.StartsWith(folderKey + "/", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<string> FilesUnder(string folderKey) => files.Where(f => IsUnder(f, folderKey));

    // --- Show / hide ---------------------------------------------------------

    public bool IsHidden(string key) => settings.Get(key).Hidden;
    public bool IsShowing(string key) => windows.ContainsKey(key);
    public OverlayWindow? WindowFor(string key) => windows.GetValueOrDefault(key);

    public void SetHidden(IEnumerable<string> keys, bool hidden)
    {
        int count = 0;
        foreach (string key in keys.ToList())
        {
            var entry = settings.Get(key);
            if (entry.Hidden == hidden) continue;
            entry.Hidden = hidden;
            count++;
            if (hidden && windows.Remove(key, out var window))
            {
                window.WriteTo(entry);
                window.Close();
            }
        }
        if (count == 0) return;
        Log(hidden ? $"Hid {count} image(s)." : $"Showing {count} image(s).");
        if (!hidden) Rescan();
        StateChanged?.Invoke();
        SaveNow();
    }

    public void Hide(string key) => SetHidden(new[] { key }, true);
    public void HideAll() => SetHidden(files, true);
    public void Show(string? key) => SetHidden(key == null ? files : new[] { key }, false);
    public void ShowAll() => Show(null);

    // A folder hides everything in it if any of it is showing; otherwise it shows everything.
    public void Toggle(string key, bool isFolder)
    {
        var targets = isFolder ? FilesUnder(key).ToList() : new List<string> { key };
        if (targets.Count == 0) return;
        bool anyShown = targets.Any(k => !IsHidden(k));
        SetHidden(targets, anyShown);
    }

    public IEnumerable<string> HiddenNames() => files.Where(IsHidden);

    // --- Per-image settings --------------------------------------------------

    // The saved settings, brought up to date with the overlay if it is showing.
    public OverlayEntry EntryFor(string key)
    {
        var entry = settings.Get(key);
        if (windows.TryGetValue(key, out var window)) window.WriteTo(entry);
        return entry;
    }

    public void SetOpacity(string key, double opacity)
    {
        if (windows.TryGetValue(key, out var window)) window.SetImageOpacity(opacity);
        else settings.Get(key).Opacity = Math.Clamp(Math.Round(opacity, 2), OverlayWindow.MinImageOpacity, 1);
        AfterEdit(key);
    }

    public void SetWidth(string key, double width)
    {
        if (windows.TryGetValue(key, out var window)) window.ResizeTo(width);
        else settings.Get(key).Width = Math.Clamp(Math.Round(width, 1), OverlayWindow.SmallestWidth, OverlayWindow.LargestWidth);
        AfterEdit(key);
    }

    public void SetRotation(string key, double degrees)
    {
        if (windows.TryGetValue(key, out var window)) window.SetRotation(degrees);
        else settings.Get(key).Rotation = OverlayWindow.NormalizeAngle(Math.Round(degrees, 1));
        AfterEdit(key);
    }

    public void Flip(string key)
    {
        if (windows.TryGetValue(key, out var window)) window.Flip();
        else
        {
            var entry = settings.Get(key);
            entry.Flipped = !entry.Flipped;
            entry.Rotation = OverlayWindow.NormalizeAngle(-entry.Rotation);
        }
        AfterEdit(key);
    }

    // Changes "Move randomly" settings; works whether the image is showing or hidden.
    public void SetMovement(string key, Action<MovementSettings> change, bool restart = false)
    {
        var movement = settings.Get(key).Movement;
        change(movement);
        movement.Speed = Math.Clamp(Math.Round(movement.Speed), MovementSettings.MinSpeed, MovementSettings.MaxSpeed);
        movement.PauseSeconds = Math.Clamp(movement.PauseSeconds, 0, MovementSettings.MaxPause);
        movement.PauseMinSeconds = Math.Clamp(movement.PauseMinSeconds, 0, MovementSettings.MaxPause);
        movement.PauseMaxSeconds = Math.Clamp(movement.PauseMaxSeconds, 0, MovementSettings.MaxPause);
        if (windows.TryGetValue(key, out var window)) window.MovementChanged(restart);
        else if (restart)
        {
            movement.TargetX = movement.TargetY = null;
            movement.Route = null;
            movement.PauseRemaining = 0;
        }
        AfterEdit(key);
    }

    // Move randomly and Follow manual path exclude each other.
    public void SetMoveRandomly(string key, bool on)
    {
        SetMovement(key, m =>
        {
            m.Enabled = on;
            if (on) m.FollowPath = false;
        }, restart: true);
        Log(on ? $"Moving randomly: {key}" : $"Stopped moving: {key}");
    }

    // Which monitors random walks go to: null or empty = all. A walk in progress starts over,
    // so it doesn't finish its way to a monitor that was just taken off.
    public void SetRandomMonitors(string key, List<string>? devices)
    {
        var chosen = devices is { Count: > 0 } ? new List<string>(devices) : null;
        bool random = settings.Get(key).Movement.Enabled;
        SetMovement(key, m => m.Monitors = chosen, restart: random);
        Log(chosen == null ? $"{key} walks on all monitors."
            : $"{key} walks on {string.Join(", ", chosen.Select(d => d.Replace(@"\\.\", "")))}.");
    }

    // Whether this image's random walks obey the active areas.
    public void SetUseAreas(string key, bool on)
    {
        bool random = settings.Get(key).Movement.Enabled;
        SetMovement(key, m => m.UseAreas = on, restart: random);
        Log(on ? $"{key} follows the areas." : $"{key} ignores the areas.");
    }

    public void SetFollowPath(string key, bool on)
    {
        if (on && settings.Get(key).Movement.Path is not { Count: >= 2 })
        {
            Log($"{key} has no path yet: use \"Set manual movement path\" first.");
            return;
        }
        SetMovement(key, m =>
        {
            m.FollowPath = on;
            if (on) m.Enabled = false;
        }, restart: true);
        Log(on ? $"Following its path: {key}" : $"Stopped following its path: {key}");
    }

    // The degrees a path point turns the overlay by; takes effect the next time it reaches a point.
    public void SetPathPointRotate(string key, int index, double degrees)
    {
        if (settings.Get(key).Movement.Path is not { } path || index < 0 || index >= path.Count) return;
        SetMovement(key, _ => path[index].Rotate = Math.Clamp(Math.Round(degrees, 1), -3600, 3600));
    }

    // Whether a path point flips the overlay; takes effect the next time it reaches a point.
    public void SetPathPointFlip(string key, int index, bool on)
    {
        if (settings.Get(key).Movement.Path is not { } path || index < 0 || index >= path.Count) return;
        SetMovement(key, _ => path[index].Flip = on);
    }

    // Stops the overlay where it is and lets the user click a new path from there.
    // The old path is replaced only when the new one is finished; Esc keeps it.
    public void StartPathDrawing(string key)
    {
        if (!windows.TryGetValue(key, out var window))
        {
            Log($"Show {key} first: a path starts at its current position.");
            return;
        }
        var movement = settings.Get(key).Movement;
        bool wasRandom = movement.Enabled, wasFollowing = movement.FollowPath;
        SetMovement(key, m => m.Enabled = m.FollowPath = false, restart: true);

        PathEditor.Start(window, (points, loop) =>
        {
            if (points == null)
            {
                Log($"Path drawing cancelled: {key}");
                SetMovement(key, m =>
                {
                    m.Enabled = wasRandom;
                    m.FollowPath = wasFollowing;
                }, restart: true);
                return;
            }
            window.ResetPathPose(); // take off the old path's turns and flips
            SetMovement(key, m =>
            {
                m.Path = points;
                m.Loop = loop;
                m.PathIndex = 1;
                m.PathForward = true;
                m.FollowPath = true;
                m.Enabled = false;
            }, restart: true);
            Log($"New {(loop ? "loop" : "path")} for {key}: {points.Count} points{(editMode ? " (it starts when edit mode is off)" : "")}.");
        });
    }

    public void SetDefaultFacing(string key, FacingDirection direction)
    {
        if (windows.TryGetValue(key, out var window)) window.SetDefaultFacing(direction);
        else settings.Get(key).DefaultFacing = direction;
        AfterEdit(key);
    }

    public void SetPosition(string key, double left, double top)
    {
        if (windows.TryGetValue(key, out var window)) window.MoveTo(left, top);
        else
        {
            var entry = settings.Get(key);
            entry.Left = Math.Round(left, 1);
            entry.Top = Math.Round(top, 1);
        }
        AfterEdit(key);
    }

    public void SetPixelated(string key, bool on)
    {
        if (windows.TryGetValue(key, out var window)) window.SetPixelated(on);
        else settings.Get(key).Pixelated = on;
        AfterEdit(key);
    }

    // Width that shows one image pixel per screen pixel.
    public double OriginalWidth(string key, int nativeWidth) =>
        windows.TryGetValue(key, out var window) ? window.OriginalWidth : nativeWidth / SystemDpiScale;

    void AfterEdit(string key)
    {
        SaveSoon();
        OverlayChanged?.Invoke(key);
    }

    // Called by overlays.
    public void NotifyOverlayChanged(OverlayWindow window) => OverlayChanged?.Invoke(window.Key);
    public void RequestSelect(string key) => SelectRequested?.Invoke(key);
    public void RequestWindow() => WindowRequested?.Invoke();

    // --- Edit mode -----------------------------------------------------------

    public void SetEditMode(bool on)
    {
        if (editMode == on) return;
        if (on) SetAreaEditMode(false); // one edit mode at a time: both grab the mouse on screen
        editMode = on;
        foreach (var window in windows.Values) window.SetEditMode(on);
        Log(on
            ? "Edit mode ON: drag = move, wheel = resize, Ctrl+wheel = opacity, Shift+wheel = rotate, right-click = menu."
            : "Edit mode OFF: overlays are click-through.");
        if (!on) SaveNow();
        StateChanged?.Invoke();
    }

    // --- Areas ---------------------------------------------------------------

    public IReadOnlyList<Area> Areas => settings.Areas;
    public bool AreaEditMode => areaEditMode;
    public bool ShowAreas => settings.ShowAreas;
    // Random walks of images with UseAreas on go by the areas.
    public bool AreasApply => AreaMap.AnyActive(settings.Areas);

    // Lets the user drag a rectangle on screen, then adds it as a new area.
    public void StartAreaDrawing(AreaKind kind)
    {
        AreaDrawer.Start(kind, rect =>
        {
            if (rect is not { } r)
            {
                Log("Area drawing cancelled.");
                return;
            }
            var (x, y, w, h) = r;
            string prefix = kind == AreaKind.KeepIn ? "Keep in" : "Avoid";
            int number = 1;
            while (settings.Areas.Any(a => a.Name == $"{prefix} {number}")) number++;
            var area = new Area { Name = $"{prefix} {number}", Kind = kind, X = x, Y = y, Width = w, Height = h };
            settings.Areas.Add(area);
            Log($"Added area \"{area.Name}\": {w} × {h} px at {x}, {y}.");
            AfterAreasEdit();
            SaveNow();
        });
    }

    public void RemoveArea(Area area)
    {
        if (!settings.Areas.Remove(area)) return;
        Log($"Removed area \"{area.Name}\".");
        AfterAreasEdit();
        SaveNow();
    }

    // Any change to an area (position, size, kind, active, name) goes through here.
    public void ChangeArea(Area area, Action<Area> change)
    {
        if (!settings.Areas.Contains(area)) return;
        var before = (area.Name, area.Kind, area.Active, area.X, area.Y, area.Width, area.Height);
        change(area);
        area.Width = Math.Max(Area.MinSize, area.Width);
        area.Height = Math.Max(Area.MinSize, area.Height);
        area.Name = area.Name.Trim();
        if (before == (area.Name, area.Kind, area.Active, area.X, area.Y, area.Width, area.Height)) return;
        AfterAreasEdit();
    }

    public void SetShowAreas(bool on)
    {
        settings.ShowAreas = on;
        areaLayer.Refresh();
        SaveNow();
        AreasChanged?.Invoke();
    }

    // Area edit mode: areas can be moved and resized on screen, and all movement is paused.
    public void SetAreaEditMode(bool on)
    {
        if (areaEditMode == on) return;
        if (on)
        {
            AreaDrawer.CancelActive();
            SetEditMode(false);
        }
        areaEditMode = on;
        foreach (var window in windows.Values) window.UpdateFrozen();
        areaLayer.Refresh();
        if (!on) ReplanWalks();
        Log(on ? "Area edit mode ON: all movement paused. Drag an area to move it, drag its edges or corners to resize, right-click for a menu, hold Ctrl to click through."
               : "Area edit mode OFF.");
        SaveNow();
        StateChanged?.Invoke();
        AreasChanged?.Invoke();
    }

    void AfterAreasEdit()
    {
        AreaMap.Invalidate();
        areaLayer.Refresh();
        if (!areaEditMode) ReplanWalks(); // in area edit mode: once, when it ends
        SaveSoon();
        AreasChanged?.Invoke();
    }

    // Walks in progress were planned around the old areas: plan them again.
    void ReplanWalks()
    {
        foreach (var window in windows.Values) window.ReplanAroundAreas();
    }

    // --- Hotkeys -------------------------------------------------------------

    public string? HotKeyOf(string key, bool isFolder) =>
        isFolder ? settings.GetFolder(key).HotKey : settings.Get(key).HotKey;

    public bool HotKeyFailed(string key, bool isFolder) => failedHotKeys.Contains((isFolder ? "d:" : "f:") + key);

    // Returns an error message, or null when the combination was saved.
    public string? SetHotKey(string key, bool isFolder, HotKeyCombo? combo)
    {
        if (combo is { } c)
        {
            if (!c.IsAllowed)
                return "Use Ctrl, Alt or Win with the key (or an F-key on its own), so normal typing still works.";
            if (c == HotKeyCombo.EditMode)
                return $"{c} already toggles edit mode.";
            foreach (var (otherKey, otherIsFolder, otherCombo) in AssignedHotKeys())
                if (otherCombo == c && !(otherKey.Equals(key, StringComparison.OrdinalIgnoreCase) && otherIsFolder == isFolder))
                    return $"{c} is already used by \"{otherKey}\".";
        }

        string? text = combo?.ToString();
        if (isFolder) settings.GetFolder(key).HotKey = text;
        else settings.Get(key).HotKey = text;
        Log(text == null ? $"Removed the key for {key}." : $"{text} now shows/hides {key}.");
        RegisterHotKeys();
        SaveNow();
        return null;
    }

    // Only images and folders directly in the assets folder have key combinations.
    IEnumerable<(string Key, bool IsFolder, HotKeyCombo Combo)> AssignedHotKeys()
    {
        foreach (string folder in folders.Where(IsTopLevel))
            if (HotKeyCombo.Parse(settings.GetFolder(folder).HotKey) is { } combo)
                yield return (folder, true, combo);
        foreach (string file in files.Where(IsTopLevel))
            if (HotKeyCombo.Parse(settings.Get(file).HotKey) is { } combo)
                yield return (file, false, combo);
    }

    // While a key field in the manager window is waiting for a combination, the hotkeys are
    // switched off so pressing one records it instead of triggering it.
    public void SuspendHotKeys(bool suspend)
    {
        if (hotKeysSuspended == suspend) return;
        hotKeysSuspended = suspend;
        RegisterHotKeys();
    }

    void RegisterHotKeys()
    {
        if (hotKeys == null) return;
        foreach (int id in hotKeyIds) hotKeys.Unregister(id);
        hotKeyIds.Clear();
        failedHotKeys.Clear();
        if (hotKeysSuspended)
        {
            StateChanged?.Invoke();
            return;
        }

        int editId = hotKeys.Register(HotKeyCombo.EditMode, () => SetEditMode(!editMode));
        editHotKeyFailed = editId == 0;
        if (editId != 0) hotKeyIds.Add(editId);

        foreach (var (key, isFolder, combo) in AssignedHotKeys())
        {
            int id = hotKeys.Register(combo, () => Toggle(key, isFolder));
            if (id != 0) hotKeyIds.Add(id);
            else failedHotKeys.Add((isFolder ? "d:" : "f:") + key);
        }
        StateChanged?.Invoke();
    }

    // --- Files and folders ---------------------------------------------------

    public void AddFromDialog(Window owner, string folderKey = "")
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add images",
            Filter = ImageLoader.DialogFilter,
            Multiselect = true,
        };
        if (dialog.ShowDialog(owner) == true) AddFiles(dialog.FileNames, folderKey);
    }

    // Copies images (and folders of images) into a folder of the assets folder.
    public void AddFiles(IEnumerable<string> sources, string folderKey)
    {
        string targetDir = FullPath(folderKey);
        foreach (string source in sources)
        {
            try
            {
                if (Directory.Exists(source)) CopyFolder(source, targetDir);
                else if (ImageLoader.IsSupported(source)) CopyImage(source, targetDir);
            }
            catch (Exception ex)
            {
                Log($"Could not add {source}: {ex.Message}");
            }
        }
        Rescan();
    }

    void CopyImage(string source, string targetDir)
    {
        string sourceFull = Path.GetFullPath(source);
        if (string.Equals(Path.GetDirectoryName(sourceFull), Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase))
        {
            settings.Get(KeyOf(sourceFull)).Hidden = false; // already there
            return;
        }
        string target = UniquePath(targetDir, Path.GetFileName(source), isFolder: false);
        File.Copy(source, target);
        settings.Get(KeyOf(target)).Hidden = false;
        Log($"Added: {KeyOf(target)}");
    }

    void CopyFolder(string source, string targetDir)
    {
        string sourceFull = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar);
        if (IsInside(Path.GetFullPath(targetDir), sourceFull))
        {
            Log($"Can't copy {source} into itself.");
            return;
        }
        string target = UniquePath(targetDir, Path.GetFileName(sourceFull), isFolder: true);
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source).Where(ImageLoader.IsSupported))
            CopyImage(file, target);
        foreach (string dir in Directory.EnumerateDirectories(source))
            CopyFolder(dir, target);
    }

    public string? CreateFolder(string parentKey, string name)
    {
        if (ValidateName(name) is { } error) return error;
        string path = Path.Combine(FullPath(parentKey), name.Trim());
        if (Directory.Exists(path) || File.Exists(path)) return $"\"{name}\" already exists.";
        try { Directory.CreateDirectory(path); }
        catch (Exception ex) { return ex.Message; }
        Log($"Created folder: {KeyOf(path)}");
        Rescan();
        return null;
    }

    public string? Rename(string key, bool isFolder, string newName)
    {
        newName = newName.Trim();
        if (ValidateName(newName) is { } error) return error;
        if (!isFolder && !ImageLoader.IsSupported(newName)) newName += Path.GetExtension(key);
        string parent = ParentOf(key);
        return MoveItem(key, isFolder, parent.Length == 0 ? newName : parent + "/" + newName);
    }

    // Moves a file or folder into another folder ("" = the assets folder itself).
    public string? MoveInto(string key, bool isFolder, string folderKey)
    {
        if (ParentOf(key).Equals(folderKey, StringComparison.OrdinalIgnoreCase)) return null;
        if (isFolder && (folderKey.Equals(key, StringComparison.OrdinalIgnoreCase) || IsUnder(folderKey, key)))
            return "A folder can't be moved into itself.";
        string name = NameOf(key);
        return MoveItem(key, isFolder, folderKey.Length == 0 ? name : folderKey + "/" + name);
    }

    string? MoveItem(string oldKey, bool isFolder, string newKey)
    {
        string from = FullPath(oldKey), to = FullPath(newKey);
        bool caseOnly = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
        if (from == to) return null;
        if (!caseOnly && (File.Exists(to) || Directory.Exists(to))) return $"\"{newKey}\" already exists.";

        // Close the affected overlays; they reopen under the new name with the same settings.
        var affected = isFolder ? FilesUnder(oldKey).ToList() : new List<string> { oldKey };
        foreach (string key in affected)
            if (windows.Remove(key, out var window))
            {
                window.WriteTo(settings.Get(key));
                window.Close();
            }

        try
        {
            if (isFolder)
            {
                if (caseOnly)
                {
                    // Windows ignores case, so go through a temporary name.
                    string temp = from + ".renaming";
                    Directory.Move(from, temp);
                    Directory.Move(temp, to);
                }
                else Directory.Move(from, to);
            }
            else File.Move(from, to);
        }
        catch (Exception ex)
        {
            Rescan();
            return ex.Message;
        }

        settings.Rename(oldKey, newKey, isFolder);
        Log($"Moved {oldKey} to {newKey}");
        Rescan();
        RegisterHotKeys();
        SaveNow();
        return null;
    }

    // Sends a file or folder to the Recycle Bin.
    public string? Delete(string key, bool isFolder)
    {
        foreach (string file in isFolder ? FilesUnder(key).ToList() : new List<string> { key })
            if (windows.Remove(file, out var window)) window.Close();

        string path = FullPath(key);
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        int result = SHFileOperation(ref op);
        if (result != 0 || op.fAnyOperationsAborted)
        {
            Rescan();
            return $"Could not delete {key} (error {result}). Another program may have it open.";
        }
        settings.Remove(key, isFolder);
        Log($"Moved to the Recycle Bin: {key}");
        Rescan();
        RegisterHotKeys();
        SaveNow();
        return null;
    }

    public void OpenInExplorer(string key)
    {
        string path = FullPath(key);
        if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
        else Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    public void OpenAssetsFolder() => OpenInExplorer("");

    public void Quit()
    {
        SaveNow();
        Application.Current.Shutdown();
    }

    static string? ValidateName(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return "The name can't be empty.";
        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "The name can't contain any of these: \\ / : * ? \" < > |";
        return null;
    }

    static bool IsInside(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    static string UniquePath(string dir, string name, bool isFolder)
    {
        string path = Path.Combine(dir, name);
        string stem = isFolder ? name : Path.GetFileNameWithoutExtension(name);
        string ext = isFolder ? "" : Path.GetExtension(name);
        for (int i = 2; File.Exists(path) || Directory.Exists(path); i++)
            path = Path.Combine(dir, $"{stem} ({i}){ext}");
        return path;
    }

    // --- Saving --------------------------------------------------------------

    public void SaveSoon()
    {
        saveTimer.Stop();
        saveTimer.Start();
    }

    void SaveNow()
    {
        saveTimer.Stop();
        foreach (var (key, window) in windows) window.WriteTo(settings.Get(key));
        settings.Save();
    }

    // --- Folder sync ---------------------------------------------------------

    void ScheduleRescan() =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            rescanTimer.Stop();
            rescanTimer.Start();
        });

    void Rescan()
    {
        rescanTimer.Stop();
        bool retry = false;

        List<string> newFiles, newFolders;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            };
            newFolders = Directory.EnumerateDirectories(assetsDir, "*", options).Select(KeyOf)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            newFiles = Directory.EnumerateFiles(assetsDir, "*", options).Where(ImageLoader.IsSupported).Select(KeyOf)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            Log($"Cannot read {assetsDir}: {ex.Message}");
            return;
        }

        bool treeChanged = !newFiles.SequenceEqual(files, StringComparer.Ordinal)
            || !newFolders.SequenceEqual(folders, StringComparer.Ordinal);
        files = newFiles;
        folders = newFolders;
        var present = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);

        foreach (string key in files)
        {
            var entry = settings.Get(key);
            if (entry.Hidden) continue;
            string path = FullPath(key);

            DateTime stamp;
            try { stamp = File.GetLastWriteTimeUtc(path); }
            catch { retry = true; continue; }

            windows.TryGetValue(key, out var existing);
            if (existing != null && existing.Stamp == stamp) continue;
            if (loading.Contains(key)) continue;

            if (existing == null && (entry.Left == null || entry.Top == null))
            {
                // Cascade new images from the top-left so they don't stack exactly.
                int slot = (windows.Count + loading.Count) % 10;
                entry.Left = 80 + 40 * slot;
                entry.Top = 80 + 40 * slot;
            }
            StartLoad(key, path, stamp, existing);
        }

        foreach (string key in windows.Keys.Where(k => !present.Contains(k) || settings.Get(k).Hidden).ToList())
        {
            windows[key].Close();
            windows.Remove(key);
            if (!present.Contains(key)) Log($"File gone, closed: {key}");
        }

        if (retry) rescanTimer.Start();
        if (treeChanged)
        {
            TreeChanged?.Invoke();
            RegisterHotKeys(); // top-level items may have appeared or gone
        }
        SaveSoon();
    }

    // Decodes on a background thread so big GIFs never freeze the other overlays,
    // then shows the result on the UI thread.
    void StartLoad(string key, string path, DateTime stamp, OverlayWindow? existing, bool redecode = false)
    {
        var entry = settings.Get(key);
        var options = OptionsFor(entry, existing);
        loading.Add(key);
        reservedBytes += options.CacheBudgetBytes;

        Task.Run(() => ImageLoader.Load(path, options)).ContinueWith(task =>
        {
            loading.Remove(key);
            reservedBytes -= options.CacheBudgetBytes;

            if (task.Exception is { } error)
            {
                string message = error.GetBaseException().Message;
                if (redecode)
                {
                    Log($"Could not re-decode {key}: {message}");
                    return;
                }
                // Often the file is still being copied; try again a few times.
                int attempts = failedLoads.GetValueOrDefault(key) + 1;
                failedLoads[key] = attempts;
                if (attempts < MaxLoadAttempts) ScheduleRescan();
                else Log($"Could not load {key}: {message}");
                return;
            }

            failedLoads.Remove(key);
            var data = task.Result;
            windows.TryGetValue(key, out var window);

            // Things may have changed while it was loading.
            if (entry.Hidden || !File.Exists(path) || (existing != null && window != existing))
            {
                data.Dispose();
                ScheduleRescan();
                return;
            }

            if (window != null)
            {
                window.Reload(data, stamp);
                Log(redecode
                    ? $"Re-decoded for new size: {key} ({data.Describe()})"
                    : $"Reloaded: {key} ({data.Describe()})");
            }
            else
            {
                window = new OverlayWindow(this, key, path, data, stamp, entry, editMode);
                windows[key] = window;
                window.Show();
                Log($"Showing: {key} ({data.Describe()})");
            }
            OverlayChanged?.Invoke(key);

            try
            {
                if (File.GetLastWriteTimeUtc(path) != stamp) ScheduleRescan(); // changed again meanwhile
            }
            catch (IOException) { }
            SaveSoon();
            if (loading.Count == 0) TrimMemorySoon();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // Loading big GIFs leaves large temporary buffers behind (decode canvases, scaler scratch,
    // replaced frame sets). Once loading settles, return that memory to Windows in one go.
    public void TrimMemorySoon()
    {
        trimTimer.Stop();
        trimTimer.Start();
    }

    static void TrimMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    // Called when a window's on-screen size changed enough that its frames should be decoded
    // at a different resolution.
    public void Redecode(OverlayWindow window)
    {
        if (!windows.TryGetValue(window.Key, out var current) || current != window) return;
        if (loading.Contains(window.Key)) return;
        window.WriteTo(settings.Get(window.Key));
        StartLoad(window.Key, window.FilePath, window.Stamp, window, redecode: true);
    }

    LoadOptions OptionsFor(OverlayEntry entry, OverlayWindow? self)
    {
        long usedByOthers = windows.Values.Where(w => w != self).Sum(w => w.CachedBytes) + reservedBytes;
        double displayPx = self?.DisplayWidthPx ?? (entry.Width ?? 400) * SystemDpiScale;
        return new LoadOptions
        {
            DisplayWidthPx = displayPx,
            Pixelated = self?.Pixelated ?? entry.Pixelated,
            CacheBudgetBytes = Math.Max(0, Math.Min(PerGifCacheBytes, TotalCacheBytes - usedByOthers)),
        };
    }

    static double SystemDpiScale => GetDpiForSystem() / 96.0;

    [DllImport("user32.dll")]
    static extern uint GetDpiForSystem();

    // --- Recycle Bin ---------------------------------------------------------

    const uint FO_DELETE = 3;
    const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref SHFILEOPSTRUCT op);
}
