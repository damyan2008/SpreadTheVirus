using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace OnScreenGifs;

// Keeps one OverlayWindow per visible image in the assets folder, watches the folder for
// changes, owns the edit-mode hotkey, and saves the layout.
sealed class OverlayManager
{
    const int MaxLoadAttempts = 8;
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
    GlobalHotKey? hotKey;
    bool editMode;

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
    }

    public void Start()
    {
        settings.Load();

        Console.WriteLine("OnScreenGifs");
        Console.WriteLine($"  Assets folder: {assetsDir}");
        Console.WriteLine($"  Layout file:   {settings.FilePath}");
        Console.WriteLine();

        Rescan();

        watcher = new FileSystemWatcher(assetsDir)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            IncludeSubdirectories = false,
        };
        FileSystemEventHandler changed = (_, _) => ScheduleRescan();
        watcher.Created += changed;
        watcher.Changed += changed;
        watcher.Deleted += changed;
        watcher.Renamed += (_, _) => ScheduleRescan();
        watcher.EnableRaisingEvents = true;

        hotKey = new GlobalHotKey(GlobalHotKey.MOD_CONTROL | GlobalHotKey.MOD_ALT, 0x4F /* O */,
            () => SetEditMode(!editMode));
        if (!hotKey.IsRegistered)
            Console.WriteLine("WARNING: Ctrl+Alt+O is already taken by another program. Use the 'edit' command instead.");

        PrintHelp();
        StartConsoleInput();
    }

    public void Stop()
    {
        SaveNow();
        hotKey?.Dispose();
        watcher?.Dispose();
    }

    // --- Commands ------------------------------------------------------------

    public void SetEditMode(bool on)
    {
        editMode = on;
        foreach (var window in windows.Values) window.SetEditMode(on);
        Console.WriteLine(on
            ? "Edit mode ON: drag = move, wheel = resize, Ctrl+wheel = opacity, right-click = menu."
            : "Edit mode OFF: overlays are click-through.");
        if (!on) SaveNow();
    }

    public void Hide(string fileName)
    {
        settings.Get(fileName).Hidden = true;
        if (windows.Remove(fileName, out var window))
        {
            window.WriteTo(settings.Get(fileName));
            window.Close();
        }
        Console.WriteLine($"Hidden: {fileName}");
        SaveNow();
    }

    // Hides every image in the folder, including any still loading.
    public void HideAll()
    {
        foreach (string path in Directory.EnumerateFiles(assetsDir).Where(ImageLoader.IsSupported))
            settings.Get(Path.GetFileName(path)).Hidden = true;
        foreach (var (name, window) in windows)
        {
            window.WriteTo(settings.Get(name));
            window.Close();
        }
        windows.Clear();
        Console.WriteLine("Hid all images. Type 'show all' here to bring them back.");
        SaveNow();
    }

    // name == null shows every removed image.
    public void Show(string? fileName)
    {
        foreach (var (name, entry) in settings.All)
            if (fileName == null || name.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                entry.Hidden = false;
        Rescan();
    }

    public IEnumerable<string> HiddenNames() =>
        settings.All
            .Where(kv => kv.Value.Hidden && File.Exists(Path.Combine(assetsDir, kv.Key)))
            .Select(kv => kv.Key)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

    public void AddFromDialog(Window owner)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add images to the overlay",
            Filter = ImageLoader.DialogFilter,
            Multiselect = true,
        };
        if (dialog.ShowDialog(owner) != true) return;

        foreach (string source in dialog.FileNames)
        {
            string name = Path.GetFileName(source);
            bool alreadyInAssets = string.Equals(Path.GetFullPath(Path.GetDirectoryName(source)!),
                Path.GetFullPath(assetsDir), StringComparison.OrdinalIgnoreCase);
            if (!alreadyInAssets)
            {
                string target = UniquePath(name);
                name = Path.GetFileName(target);
                try { File.Copy(source, target); }
                catch (Exception ex) { Console.WriteLine($"Could not copy {source}: {ex.Message}"); continue; }
            }
            settings.Get(name).Hidden = false;
            Console.WriteLine($"Added: {name}");
        }
        Rescan();
    }

    public void OpenAssetsFolder() => Process.Start("explorer.exe", assetsDir);

    public void Quit()
    {
        SaveNow();
        Application.Current.Shutdown();
    }

    public void SaveSoon()
    {
        saveTimer.Stop();
        saveTimer.Start();
    }

    void SaveNow()
    {
        saveTimer.Stop();
        foreach (var (name, window) in windows) window.WriteTo(settings.Get(name));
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
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool retry = false;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(assetsDir)
                .Where(ImageLoader.IsSupported)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Cannot read {assetsDir}: {ex.Message}");
            return;
        }

        foreach (string path in files)
        {
            string name = Path.GetFileName(path);
            present.Add(name);
            var entry = settings.Get(name);
            if (entry.Hidden) continue;

            DateTime stamp;
            try { stamp = File.GetLastWriteTimeUtc(path); }
            catch { retry = true; continue; }

            windows.TryGetValue(name, out var existing);
            if (existing != null && existing.Stamp == stamp) continue;
            if (loading.Contains(name)) continue;

            if (existing == null && (entry.Left == null || entry.Top == null))
            {
                // Cascade new images from the top-left so they don't stack exactly.
                int slot = (windows.Count + loading.Count) % 10;
                entry.Left = 80 + 40 * slot;
                entry.Top = 80 + 40 * slot;
            }
            StartLoad(name, path, stamp, existing);
        }

        foreach (string name in windows.Keys.Where(n => !present.Contains(n) || settings.Get(n).Hidden).ToList())
        {
            windows[name].Close();
            windows.Remove(name);
            if (!present.Contains(name)) Console.WriteLine($"File gone, closed: {name}");
        }

        if (retry) rescanTimer.Start();
        SaveSoon();
    }

    // Decodes on a background thread so big GIFs never freeze the other overlays,
    // then shows the result on the UI thread.
    void StartLoad(string name, string path, DateTime stamp, OverlayWindow? existing, bool redecode = false)
    {
        var entry = settings.Get(name);
        var options = OptionsFor(entry, existing);
        loading.Add(name);
        reservedBytes += options.CacheBudgetBytes;

        Task.Run(() => ImageLoader.Load(path, options)).ContinueWith(task =>
        {
            loading.Remove(name);
            reservedBytes -= options.CacheBudgetBytes;

            if (task.Exception is { } error)
            {
                string message = error.GetBaseException().Message;
                if (redecode)
                {
                    Console.WriteLine($"Could not re-decode {name}: {message}");
                    return;
                }
                // Often the file is still being copied; try again a few times.
                int attempts = failedLoads.GetValueOrDefault(name) + 1;
                failedLoads[name] = attempts;
                if (attempts < MaxLoadAttempts) ScheduleRescan();
                else Console.WriteLine($"Could not load {name}: {message}");
                return;
            }

            failedLoads.Remove(name);
            var data = task.Result;
            windows.TryGetValue(name, out var window);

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
                Console.WriteLine(redecode
                    ? $"Re-decoded for new size: {name} ({data.Describe()})"
                    : $"Reloaded: {name} ({data.Describe()})");
            }
            else
            {
                window = new OverlayWindow(this, path, data, stamp, entry, editMode);
                windows[name] = window;
                window.Show();
                Console.WriteLine($"Showing: {name} ({data.Describe()})");
            }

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
    void TrimMemorySoon()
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
        if (!windows.TryGetValue(window.FileName, out var current) || current != window) return;
        if (loading.Contains(window.FileName)) return;
        window.WriteTo(settings.Get(window.FileName));
        StartLoad(window.FileName, window.FilePath, window.Stamp, window, redecode: true);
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

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetDpiForSystem();

    string UniquePath(string fileName)
    {
        string path = Path.Combine(assetsDir, fileName);
        string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
        for (int i = 2; File.Exists(path); i++)
            path = Path.Combine(assetsDir, $"{stem} ({i}){ext}");
        return path;
    }

    // --- Console -------------------------------------------------------------

    static void PrintHelp()
    {
        Console.WriteLine("Ctrl+Alt+O toggles edit mode. Console commands:");
        Console.WriteLine("  edit            toggle edit mode");
        Console.WriteLine("  list            list images and whether they are shown");
        Console.WriteLine("  show <name|all> bring back hidden images");
        Console.WriteLine("  hide <name|all> hide images");
        Console.WriteLine("  quit            save and exit (Ctrl+C works too)");
        Console.WriteLine();
    }

    void StartConsoleInput()
    {
        var dispatcher = Application.Current.Dispatcher;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            dispatcher.BeginInvoke(Quit);
        };

        var thread = new Thread(() =>
        {
            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                string input = line.Trim();
                if (input.Length > 0) dispatcher.BeginInvoke(() => RunCommand(input));
            }
        }) { IsBackground = true, Name = "ConsoleInput" };
        thread.Start();
    }

    void RunCommand(string input)
    {
        int space = input.IndexOf(' ');
        string command = (space < 0 ? input : input[..space]).ToLowerInvariant();
        string argument = space < 0 ? "" : input[(space + 1)..].Trim().Trim('"');

        switch (command)
        {
            case "edit":
                SetEditMode(!editMode);
                break;
            case "list":
                foreach (string path in Directory.EnumerateFiles(assetsDir).Where(ImageLoader.IsSupported))
                {
                    string name = Path.GetFileName(path);
                    Console.WriteLine(windows.TryGetValue(name, out var w)
                        ? $"  [shown ] {name} ({w.Describe()})"
                        : $"  [hidden] {name}");
                }
                break;
            case "show" when argument.Length > 0:
                Show(argument.Equals("all", StringComparison.OrdinalIgnoreCase) ? null : argument);
                break;
            case "hide" when argument.Length > 0:
                if (argument.Equals("all", StringComparison.OrdinalIgnoreCase)) HideAll();
                else Hide(argument);
                break;
            case "quit" or "exit":
                Quit();
                break;
            default:
                PrintHelp();
                break;
        }
    }
}
