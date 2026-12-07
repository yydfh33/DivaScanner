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
        lock (s_saveLock)
        {
            file.GeneratedAtUtc = DateTime.UtcNow;

            // Write to a temp file and swap it in, so an interrupted save cannot
            // leave a truncated inventory behind
            var temp = path + ".tmp";
            using (var fs = File.Create(temp))
                JsonSerializer.Serialize(fs, file, s_jsonOptions);

            File.Move(temp, path, overwrite: true);
        }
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

    /// <summary>
    /// Write the protected set back without disturbing the rest of the inventory, which a
    /// scan may have rewritten since this one was loaded.
    /// </summary>
    public static void SaveProtectedMods(string path, HashSet<string> protectedMods)
    {
        lock (s_saveLock)
        {
            var inventory = TryLoad(path);
            if (inventory == null) return;

            inventory.ProtectedMods = protectedMods;
            Save(path, inventory);
        }
    }

    /// <summary>
    /// Write back what the user settled about pairs of mods, leaving the rest of the inventory as
    /// a scan may have just rewritten it.
    /// </summary>
    public static void SaveRelationDecisions(string path, Dictionary<string, string> decisions)
    {
        lock (s_saveLock)
        {
            var inventory = TryLoad(path);
            if (inventory == null) return;

            inventory.ModRelationDecisions = decisions;
            Save(path, inventory);
        }
    }

    /// <summary>
    /// Take out every decision that names <paramref name="mod"/>, reading and writing the file
    /// rather than a copy held in memory. Returns the keys that were taken out.
    ///
    /// Restoring a mod is what taking a decision back means, so the record has to go with the
    /// files. Done against an in-memory copy it only worked when that copy happened to hold the
    /// decision; when it did not, the pair stayed settled on disk and the review window never
    /// offered it again. The file is the one place the decision lives, so it is the one place
    /// this reads.
    /// </summary>
    public static List<string> ForgetRelationDecisionsAbout(string path, string mod)
    {
        lock (s_saveLock)
        {
            var inventory = TryLoad(path);
            if (inventory == null) return new List<string>();

            var gone = inventory.ModRelationDecisions.Keys
                .Where(key => ModRelation.KeyNames(key, mod))
                .ToList();
            if (gone.Count == 0) return gone;

            foreach (var key in gone) inventory.ModRelationDecisions.Remove(key);
            Save(path, inventory);
            return gone;
        }
    }

    /// <summary>
    /// Write back where each mod this tool switched off used to sit in the load order, leaving the
    /// rest of the inventory as a scan may have just rewritten it.
    /// </summary>
    public static void SaveDisabledByTool(string path, Dictionary<string, int> places)
    {
        lock (s_saveLock)
        {
            var inventory = TryLoad(path);
            if (inventory == null) return;

            inventory.DisabledByToolAt = places;
            Save(path, inventory);
        }
    }

    // Background saves and scan writes can overlap; serialise every write through Save.
    private static readonly object s_saveLock = new();
}
