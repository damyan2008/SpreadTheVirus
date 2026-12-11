using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace OnScreenGifs;

sealed class OverlayEntry
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double Opacity { get; set; } = 1.0;
    public bool Hidden { get; set; }
    public bool Pixelated { get; set; }
}

// Saves each overlay's layout to overlays.json, keyed by file name.
sealed class SettingsStore
{
    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    readonly string path;
    Dictionary<string, OverlayEntry> entries = new(StringComparer.OrdinalIgnoreCase);

    public SettingsStore(string path) => this.path = path;

    public string FilePath => path;

    public IEnumerable<KeyValuePair<string, OverlayEntry>> All => entries;

    public OverlayEntry Get(string fileName)
    {
        if (!entries.TryGetValue(fileName, out var entry))
            entries[fileName] = entry = new OverlayEntry();
        return entry;
    }

    public void Load()
    {
        if (!File.Exists(path)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, OverlayEntry>>(File.ReadAllText(path));
            if (loaded != null)
                entries = new Dictionary<string, OverlayEntry>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not read {path}: {ex.Message}. Starting with a fresh layout.");
        }
    }

    public void Save()
    {
        try
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not save {path}: {ex.Message}");
        }
    }
}
