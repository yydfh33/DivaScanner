using System.Text.Json;
using System.Text.Json.Serialization;

namespace DivaScanner.WinForms;

public static class InventoryStore
{
    // Not indented: this file holds one entry per database file with four ID arrays
    // each, and pretty-printing it costs far more time and disk than it is worth.
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public static InventoryFile? TryLoad(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize<InventoryFile>(fs, s_jsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void Save(string path, InventoryFile file)
    {
        file.GeneratedAtUtc = DateTime.UtcNow;

        // Write to a temp file and swap it in, so an interrupted save cannot
        // leave a truncated inventory behind
        var temp = path + ".tmp";
        using (var fs = File.Create(temp))
            JsonSerializer.Serialize(fs, file, s_jsonOptions);

        File.Move(temp, path, overwrite: true);
    }

    public static void ToggleIgnoreConflict(string path, string conflictKey, bool ignored)
    {
        ToggleIgnoreConflicts(path, new[] { conflictKey }, ignored);
    }

    /// <summary>
    /// Replace just the ignore list, keeping the scanned entries as they are on disk.
    /// Used when the caller already knows the full set and only needs it persisted.
    /// </summary>
    public static void SaveIgnoredConflicts(string path, HashSet<string> ignoredConflicts)
    {
        lock (s_saveLock)
        {
            var inventory = TryLoad(path);
            if (inventory == null) return;

            inventory.IgnoredConflicts = ignoredConflicts;
            Save(path, inventory);
        }
    }

    // Background saves can overlap; serialise them so the file is never half-written
    private static readonly object s_saveLock = new();

    /// <summary>
    /// Apply many ignore changes with a single load and save, instead of
    /// re-reading and re-writing the whole inventory once per key.
    /// </summary>
    public static void ToggleIgnoreConflicts(string path, IEnumerable<string> conflictKeys, bool ignored)
    {
        var inventory = TryLoad(path);
        if (inventory == null) return;

        foreach (var key in conflictKeys)
        {
            if (ignored)
                inventory.IgnoredConflicts.Add(key);
            else
                inventory.IgnoredConflicts.Remove(key);
        }

        Save(path, inventory);
    }
}
