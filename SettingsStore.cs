using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnScreenGifs;

sealed class OverlayEntry
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double Opacity { get; set; } = 1.0;
    public bool Hidden { get; set; }
    public bool Pixelated { get; set; }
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
    }

    readonly string path;
    Dictionary<string, OverlayEntry> images = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, FolderEntry> folders = new(StringComparer.OrdinalIgnoreCase);

    public SettingsStore(string path) => this.path = path;

    public string FilePath => path;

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
