using System.Text.Json.Serialization;

namespace DivaScanner.WinForms;

public enum DbKind
{
    Unknown,
    ObjectDatabase,
    TextureDatabase,
    SpriteDatabase,
    AetDatabase
}

public enum DbIdType
{
    ObjectSet,
    Object,
    Texture,
    Sprite,
    Aet
}

public sealed class InventoryFile
{
    /// <summary>
    /// Bump whenever the parser can produce different results for an unchanged file.
    /// A scan discards cached entries from any other version and re-parses everything;
    /// without this, the type fix in 8970146 never reaches files the user has not touched.
    /// </summary>
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string ModsRoot { get; set; } = string.Empty;
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public List<InventoryEntry> Entries { get; set; } = new();
    public HashSet<string> IgnoredConflicts { get; set; } = new();
    /// <summary>
    /// Base game IDs per type, needed to avoid allocating IDs that collide with vanilla data.
    /// Not persisted to JSON; populated fresh on each scan.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<DbIdType, HashSet<int>> BaseGameIds { get; set; } = new();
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
    public List<int> AetIds { get; set; } = new();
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
    public string SelfRelativePath { get; set; } = string.Empty;
    /// <summary>Every other party claiming this ID.</summary>
    public List<ConflictParty> Opponents { get; set; } = new();

    /// <summary>First opponent's name, for the common single-opponent display.</summary>
    public string OpponentModName => Opponents.Count > 0 ? Opponents[0].ModName : string.Empty;
    public string OpponentModPath => Opponents.Count > 0 ? Opponents[0].RelativePath : string.Empty;
    public DbIdType Type { get; set; }
}

public sealed class ScanResult
{
    public required InventoryFile Inventory { get; init; }
    public required List<ConflictItem> Conflicts { get; init; }
    /// <summary>
    /// Base game IDs per type, needed to avoid allocating IDs that collide with vanilla data.
    /// </summary>
    public Dictionary<DbIdType, HashSet<int>> BaseGameIds { get; init; } = new();

    /// <summary>
    /// Build conflict map on demand: Mod -> List of conflicts where that mod is a party.
    /// </summary>
    public Dictionary<string, List<ConflictDetail>> BuildConflictMap()
    {
        var map = new Dictionary<string, List<ConflictDetail>>(StringComparer.OrdinalIgnoreCase);
        foreach (var conflict in Conflicts)
        {
            // One entry per party, not per pair: a conflict between P mods used to
            // produce P*(P-1) rows, which explodes once a popular ID is involved.
            // Each party keeps the list of who else claims the ID instead.
            for (int i = 0; i < conflict.Parties.Count; i++)
            {
                var current = conflict.Parties[i];

                var opponents = new List<ConflictParty>(conflict.Parties.Count - 1);
                for (int j = 0; j < conflict.Parties.Count; j++)
                    if (j != i) opponents.Add(conflict.Parties[j]);

                if (!map.TryGetValue(current.ModName, out var list))
                {
                    list = new List<ConflictDetail>();
                    map[current.ModName] = list;
                }

                list.Add(new ConflictDetail
                {
                    Id = conflict.Id,
                    SelfRelativePath = current.RelativePath,
                    Type = conflict.Type,
                    Opponents = opponents
                });
            }
        }
        return map;
    }
}

public sealed class ModConflictEntry
{
    public string ModName { get; set; } = string.Empty;
    public List<ConflictDetail> Conflicts { get; set; } = new();
    public bool IsIgnored { get; set; }
    public int TotalConflictCount { get; set; }
}
