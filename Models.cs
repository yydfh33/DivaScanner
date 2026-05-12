using System.Text.Json.Serialization;

namespace DivaScanner.WinForms;

public enum DbKind
{
    Unknown,
    ObjectDatabase,
    TextureDatabase,
    SpriteDatabase
}

public enum DbIdType
{
    ObjectSet,
    Object,
    Texture,
    Sprite
}

public sealed class InventoryFile
{
    public int SchemaVersion { get; set; } = 1;
    public string ModsRoot { get; set; } = string.Empty;
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public List<InventoryEntry> Entries { get; set; } = new();
    public HashSet<string> IgnoredConflicts { get; set; } = new();
}

public sealed class InventoryEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public long LastWriteTimeUtcTicks { get; set; }
    public long Size { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DbKind DbKind { get; set; }
    public DbIdSets Ids { get; set; } = new();
    public string? ParseError { get; set; }
    public bool IsEnabled { get; set; } = true; // Track mod enabled state from config.toml
}

public sealed class DbIdSets
{
    public List<int> ObjectSetIds { get; set; } = new();
    public List<int> ObjectIds { get; set; } = new();
    public List<int> TextureIds { get; set; } = new();
    public List<int> SpriteIds { get; set; } = new();
}

public sealed class IdUsage
{
    public DbIdType Type { get; set; }
    public int Id { get; set; }
    public string ModName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
}

public sealed class ConflictParty
{
    public string ModName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
}

public sealed class ConflictItem
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DbIdType Type { get; set; }
    public int Id { get; set; }
    public List<ConflictParty> Parties { get; set; } = new();
}

public sealed class ConflictDetail
{
    public int Id { get; set; }
    public string OpponentModPath { get; set; } = string.Empty;
    public DbIdType Type { get; set; }
}

public sealed class ScanResult
{
    public required InventoryFile Inventory { get; init; }
    public required List<ConflictItem> Conflicts { get; init; }

    // Aggregated conflict storage: Mod -> List<ConflictDetail>
    public Dictionary<string, List<ConflictDetail>> ConflictMap { get; init; } = new();
}

public sealed class ModConflictEntry
{
    public string ModName { get; set; } = string.Empty;
    public List<ConflictDetail> Conflicts { get; set; } = new();
    public bool IsIgnored { get; set; }
    public int TotalConflictCount { get; set; }
}
