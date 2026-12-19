using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnScreenGifs;

[JsonConverter(typeof(JsonStringEnumConverter<FacingDirection>))]
enum FacingDirection { Left, Right }

[JsonConverter(typeof(JsonStringEnumConverter<PauseMode>))]
enum PauseMode { Random, Fixed }

// A point of a manual movement path: where the overlay's center goes, in physical screen px.
sealed class PathPoint
{
    public double X { get; set; }
    public double Y { get; set; }
    // Degrees the overlay turns when it reaches this point (clockwise as the image looks unflipped,
    // so the turn mirrors along with it). Walking back, reaching the point again undoes it. At the
    // two ends, where it turns around, the turn lasts for the whole trip until the other end.
    public double Rotate { get; set; }
    // Mirrors the overlay around its own (tilted) axis when it reaches this point, after the turn,
    // with the same undo rules as Rotate. On a wall that turns it around.
    public bool Flip { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AreaKind>))]
enum AreaKind { KeepIn, Avoid }

// A global rectangle on screen, in physical px, that random walks stay inside (KeepIn) or out
// of (Avoid). Only active areas apply, and only to images with UseAreas on.
sealed class Area
{
    public const int MinSize = 16;
    public string Name { get; set; } = "";
    public AreaKind Kind { get; set; }
    public bool Active { get; set; } = true;
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

// "Move randomly" / "Follow manual path" settings and the walk in progress, so it carries on
// after a restart. Only one of the two modes is on at a time.
sealed class MovementSettings
{
    public const double MinSpeed = 5, MaxSpeed = 2000, MaxPause = 3600;

    // Move randomly.
    public bool Enabled { get; set; }
    // The monitors random walks may go to, by device name ("\\.\DISPLAY1"); null = all monitors.
    // If none of them is connected, it uses all.
    public List<string>? Monitors { get; set; }
    // Random walks obey the active areas: stay inside keep-in areas, go around avoid areas.
    public bool UseAreas { get; set; } = true;
    // Random walks around areas: the corners still to go after the current target (physical px).
    public List<PathPoint>? Route { get; set; }
    // Follow the manual path: point by point to the end, then back (pausing only at both ends).
    public bool FollowPath { get; set; }
    public List<PathPoint>? Path { get; set; }
    // A closed path: after the last point it walks on to the first and goes round and round,
    // without pausing. Point turns and flips then apply every lap, with nothing undone.
    public bool Loop { get; set; }
    public int PathIndex { get; set; } = 1;        // the point it is walking to
    public bool PathForward { get; set; } = true;  // false while backtracking
    // The turn and mirror the path's points have applied so far (in the image's own frame), so
    // they can be taken back exactly, even after a value was edited.
    public double PathTurned { get; set; }
    public bool PathFlipped { get; set; }
    // DIPs (screen pixels at 100% scale) per second.
    public double Speed { get; set; } = 150;
    public PauseMode PauseMode { get; set; } = PauseMode.Random;
    public double PauseSeconds { get; set; } = 3;      // Fixed
    public double PauseMinSeconds { get; set; } = 1;   // Random
    public double PauseMaxSeconds { get; set; } = 20;  // Random
    // The point it is walking to (where the overlay's center goes), in physical screen pixels;
    // null while pausing.
    public double? TargetX { get; set; }
    public double? TargetY { get; set; }
    // Seconds left of the current pause.
    public double PauseRemaining { get; set; }
}

sealed class OverlayEntry
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double Opacity { get; set; } = 1.0;
    // Degrees clockwise, in [-180, 180).
    public double Rotation { get; set; }
    public bool Hidden { get; set; }
    public bool Pixelated { get; set; }
    // The way the image faces in its file; set by the user.
    public FacingDirection DefaultFacing { get; set; } = FacingDirection.Left;
    // Mirrored left-to-right on screen.
    public bool Flipped { get; set; }
    public MovementSettings Movement { get; set; } = new();
    // Derived: the way the image faces on screen now. Saved for other tools to read; ignored on load.
    public FacingDirection CurrentFacing => Flipped ? Opposite(DefaultFacing) : DefaultFacing;

    public static FacingDirection Opposite(FacingDirection d) =>
        d == FacingDirection.Left ? FacingDirection.Right : FacingDirection.Left;
    // Show/hide key combination; only used for images directly in the assets folder.
    public string? HotKey { get; set; }
}

sealed class FolderEntry
{
    public string? HotKey { get; set; }
}

// Saves the layout to overlays.json. Keys are paths relative to the assets folder with "/"
// between folders, e.g. "cats/funny.gif".
sealed class SettingsStore
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    sealed class FileFormat
    {
        public Dictionary<string, OverlayEntry> Images { get; set; } = new();
        public Dictionary<string, FolderEntry> Folders { get; set; } = new();
        // Keep the overlays above fullscreen games (applies to all of them).
        public bool FullscreenOverlay { get; set; }
        // Keep-in / avoid areas for random walks (applies to all images).
        public List<Area>? Areas { get; set; }
        // Draw the areas on screen.
        public bool ShowAreas { get; set; }
    }

    readonly string path;
    Dictionary<string, OverlayEntry> images = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, FolderEntry> folders = new(StringComparer.OrdinalIgnoreCase);

    public SettingsStore(string path) => this.path = path;

    public string FilePath => path;

    public bool FullscreenOverlay { get; set; }
    public List<Area> Areas { get; private set; } = new();
    public bool ShowAreas { get; set; }

    public OverlayEntry Get(string key)
    {
        if (!images.TryGetValue(key, out var entry))
            images[key] = entry = new OverlayEntry();
        return entry;
    }

    public FolderEntry GetFolder(string key)
    {
        if (!folders.TryGetValue(key, out var entry))
            folders[key] = entry = new FolderEntry();
        return entry;
    }

    public void Remove(string key, bool isFolder)
    {
        if (!isFolder)
        {
            images.Remove(key);
            return;
        }
        string prefix = key + "/";
        folders.Remove(key);
        foreach (string k in images.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            images.Remove(k);
        foreach (string k in folders.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            folders.Remove(k);
    }

    // Moves the settings along with a renamed or moved file or folder.
    public void Rename(string oldKey, string newKey, bool isFolder)
    {
        if (!isFolder)
        {
            if (images.Remove(oldKey, out var entry)) images[newKey] = entry;
            return;
        }
        if (folders.Remove(oldKey, out var folder)) folders[newKey] = folder;
        string prefix = oldKey + "/";
        foreach (var (k, v) in images.Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            images.Remove(k);
            images[newKey + "/" + k[prefix.Length..]] = v;
        }
        foreach (var (k, v) in folders.Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            folders.Remove(k);
            folders[newKey + "/" + k[prefix.Length..]] = v;
        }
    }

    public void Load()
    {
        if (!File.Exists(path)) return;
        try
        {
            string json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(nameof(FileFormat.Images), out _))
            {
                var loaded = JsonSerializer.Deserialize<FileFormat>(json);
                if (loaded == null) return;
                images = new(loaded.Images, StringComparer.OrdinalIgnoreCase);
                folders = new(loaded.Folders, StringComparer.OrdinalIgnoreCase);
                FullscreenOverlay = loaded.FullscreenOverlay;
                Areas = loaded.Areas?.Where(a => a != null).ToList() ?? new();
                ShowAreas = loaded.ShowAreas;
            }
            else
            {
                // Older versions saved just { "file.gif": {...} }.
                var loaded = JsonSerializer.Deserialize<Dictionary<string, OverlayEntry>>(json);
                if (loaded != null) images = new(loaded, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            OverlayManager.Log($"Could not read {path}: {ex.Message}. Starting with a fresh layout.");
        }
    }

    public void Save()
    {
        try
        {
            var data = new FileFormat
            {
                FullscreenOverlay = FullscreenOverlay,
                Areas = Areas.Count > 0 ? Areas : null,
                ShowAreas = ShowAreas,
                Images = images.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(kv => kv.Key, kv => kv.Value),
                Folders = folders.Where(kv => kv.Value.HotKey != null).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(kv => kv.Key, kv => kv.Value),
            };
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            OverlayManager.Log($"Could not save {path}: {ex.Message}");
        }
    }
}
