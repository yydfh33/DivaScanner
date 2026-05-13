using System.Text.Json;
using System.Text.Json.Serialization;

namespace DivaScanner.WinForms;

public static class InventoryStore
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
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
        using var fs = File.Create(path);
        JsonSerializer.Serialize(fs, file, s_jsonOptions);
    }

    public static void ToggleIgnoreConflict(string path, string conflictKey, bool ignored)
    {
        var inventory = TryLoad(path);
        if (inventory == null) return;

        if (ignored)
            inventory.IgnoredConflicts.Add(conflictKey);
        else
            inventory.IgnoredConflicts.Remove(conflictKey);

        Save(path, inventory);
    }
}
