using System.Linq;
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
    Texture,
    Sprite,

    /// <summary>
    /// A sprite inside a sprite set. Numbered across the whole game like the set itself (new-style
    /// mods use the MurmurHash of the sprite's name), so two mods can clash on it. Detected only:
    /// what refers to a sprite by number is not yet mapped, so nothing moves it.
    /// </summary>
    SpriteImage,

    // Costume item numbers, one namespace per character: the same number for two characters is
    // not a clash. Kept as separate types so every (mod, type, id) key in the UI stays unique.
    ItemMiku,
    ItemRin,
    ItemLen,
    ItemLuka,
    ItemMeiko,
    ItemKaito,
    ItemHaku,
    ItemNeru,
    ItemSakine,
    ItemTeto,

    // The module tables. Moving one of these numbers renames the preview images and photo stamps
    // named for it as well (see ModuleRenumber).
    /// <summary>A module slot, `module.N.id` in gm_module_tbl. One namespace for every character.</summary>
    Module,
    /// <summary>An accessory, `cstm_item.N.id` in gm_customize_item_tbl.</summary>
    Customize,
    // Costumes, `cos.N.id` in each character's item table: one namespace per character, like items.
    CostumeMiku,
    CostumeRin,
    CostumeLen,
    CostumeLuka,
    CostumeMeiko,
    CostumeKaito,
    CostumeHaku,
    CostumeNeru,
    CostumeSakine,
    CostumeTeto,

    /// <summary>
    /// An object set name two mods both use, for different models. Nothing clashes by number --
    /// Mod A calls its set MIKITM6350 and numbers it 37363, Mod B
    /// calls its own MIKITM6350 and numbers it 18481 -- but a costume item names the set it wants
    /// by name (item.N.objset.0=MIKITM6350), so which model a module gets is down to luck.
    ///
    /// Last in this enum on purpose: IsCostumeItem and IsCostume test ranges over it.
    /// </summary>
    ObjectSetName
}

/// <summary>What the ID types have in common beyond their name: grouping, table names, labels.</summary>
public static class IdTypes
{
    private static readonly (DbIdType Type, string Prefix, string Character)[] Items =
    {
        (DbIdType.ItemMiku, "mik", "Miku"), (DbIdType.ItemRin, "rin", "Rin"), (DbIdType.ItemLen, "len", "Len"),
        (DbIdType.ItemLuka, "luk", "Luka"), (DbIdType.ItemMeiko, "mei", "MEIKO"), (DbIdType.ItemKaito, "kai", "KAITO"),
        (DbIdType.ItemHaku, "hak", "Haku"), (DbIdType.ItemNeru, "ner", "Neru"), (DbIdType.ItemSakine, "sak", "Sakine"),
        (DbIdType.ItemTeto, "tet", "Teto")
    };

    public static bool IsCostumeItem(DbIdType type) => type >= DbIdType.ItemMiku && type <= DbIdType.ItemTeto;

    public static bool IsCostume(DbIdType type) => type >= DbIdType.CostumeMiku && type <= DbIdType.CostumeTeto;

    /// <summary>A number from the module, accessory or costume tables.</summary>
    public static bool IsModuleTable(DbIdType type) => type is DbIdType.Module or DbIdType.Customize || IsCostume(type);

    /// <summary>Whether a repair exists for the type. Sprites inside a set are detection only.</summary>
    public static bool IsRepairable(DbIdType type) => type != DbIdType.SpriteImage;

    /// <summary>The item type of a character as the module and accessory tables name it (MIKU, SAKINE...), or null.</summary>
    public static DbIdType? ItemTypeOfChara(string chara) => chara.Trim().ToUpperInvariant() switch
    {
        "MIKU" => DbIdType.ItemMiku, "RIN" => DbIdType.ItemRin, "LEN" => DbIdType.ItemLen, "LUKA" => DbIdType.ItemLuka,
        "MEIKO" => DbIdType.ItemMeiko, "KAITO" => DbIdType.ItemKaito, "HAKU" => DbIdType.ItemHaku, "NERU" => DbIdType.ItemNeru,
        "SAKINE" => DbIdType.ItemSakine, "TETO" => DbIdType.ItemTeto, _ => null
    };

    /// <summary>The costume type of the same character as an item type.</summary>
    public static DbIdType CostumeOfItemType(DbIdType itemType) => DbIdType.CostumeMiku + (itemType - DbIdType.ItemMiku);

    /// <summary>
    /// The column a type is counted and filtered under. One column per kind of record, so a
    /// figure under a heading is a count of one thing:
    ///
    ///   Item     item.N.no        in mod_chritm_prop.farc, the ten characters sharing a column
    ///   Costume  cos.N.id         in the same file, likewise one column for the ten
    ///   Module   module.N.id      in mod_gm_module_tbl.farc
    ///   Customize cstm_item.N.id  in mod_gm_customize_item_tbl.farc
    ///
    /// The last three used to share the Module column. They are three different records in three
    /// different files, repaired three different ways -- a module number drags its preview images
    /// and photo stamps with it, an accessory number has to be followed into bind_module, a
    /// costume number into the module table's COS_&lt;n&gt; -- so one figure covering all three
    /// said less than it appeared to. The ten characters of one record still share a column,
    /// because those really are the same record per character.
    /// </summary>
    public static DbIdType ColumnOf(DbIdType type) =>
        IsCostumeItem(type) ? DbIdType.ItemMiku
        : IsCostume(type) ? DbIdType.CostumeMiku
        : type;

    /// <summary>
    /// The heading of a column. The two columns standing for ten types each are named after the
    /// record rather than after the character that happens to represent them; everything else
    /// goes by its own name, so a heading, a row and the type filter all say the same word.
    /// </summary>
    public static string ColumnLabel(DbIdType column) => column switch
    {
        DbIdType.ItemMiku => "Item",
        DbIdType.CostumeMiku => "Costume",
        _ => column.ToString()
    };

    /// <summary>A type as a row shows it: "Item·Miku" for an item, "Costume·Rin" for a costume, the type name otherwise.</summary>
    public static string Label(DbIdType type) =>
        IsCostumeItem(type) ? "Item·" + Items.First(i => i.Type == type).Character
        : IsCostume(type) ? "Costume·" + Items.First(i => i.Type == type - DbIdType.CostumeMiku + DbIdType.ItemMiku).Character
        : type.ToString();

    /// <summary>
    /// Whether the number on a conflict of this type is a number the game knows, or only a way of
    /// telling one row from another. An object set name conflict is keyed by where the name sits
    /// in ScanResult.ContestedSetNames, so the figure means nothing outside this scan and the row
    /// has to show the name instead.
    /// </summary>
    public static bool IsKeyedByName(DbIdType type) => type == DbIdType.ObjectSetName;

    /// <summary>The table file a character's items live in, e.g. "mikitm_tbl.txt".</summary>
    public static string TableOfCostumeItemType(DbIdType type) => Items.First(i => i.Type == type).Prefix + "itm_tbl.txt";

    /// <summary>The item type a table file holds, or null for any name the game does not load.</summary>
    public static DbIdType? CostumeItemTypeOfTable(string fileName)
    {
        foreach (var (type, prefix, _) in Items)
            if (string.Equals(fileName, prefix + "itm_tbl.txt", StringComparison.OrdinalIgnoreCase))
                return type;
        return null;
    }
}

public sealed class InventoryFile
{
    /// <summary>
    /// Bump whenever the parser can produce different results for an unchanged file.
    /// A scan discards cached entries from any other version and re-parses everything;
    /// without this, the type fix in 8970146 never reaches files the user has not touched.
    /// </summary>
    public const int CurrentSchemaVersion = 5;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string ModsRoot { get; set; } = string.Empty;
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public List<InventoryEntry> Entries { get; set; } = new();
    public HashSet<string> IgnoredConflicts { get; set; } = new();

    /// <summary>
    /// Checksums of files several mods ship under one path, so the next scan does not read them
    /// again to find out they are the same. Keyed by path, size and write time, so a file that
    /// has been touched is read afresh.
    /// </summary>
    public Dictionary<string, string> FileHashes { get; set; } = new();

    /// <summary>
    /// Mods the user has marked as not to be touched: every conflict they take part in is
    /// settled by moving the other side instead. Persisted for the same reason the ignore set
    /// is -- it is a decision about the mods, not something re-derivable from their files.
    /// Deserialization builds a plain HashSet, so callers rebuild it case-insensitively.
    /// </summary>
    public HashSet<string> ProtectedMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the user settled about a pair of mods that look like one mod twice over, keyed by
    /// ModRelation.Key. Kept for the same reason ProtectedMods is: it is a judgement about the
    /// mods that no amount of reading their files can produce, and asking again every scan would
    /// be asking the same question forever.
    /// </summary>
    public Dictionary<string, string> ModRelationDecisions { get; set; } = new();

    /// <summary>
    /// Mods this tool switched off, and where each one sat in config.toml's priority list.
    /// That list is the load order, so dropping a mod and later appending it back would move it
    /// behind everything else and change which mod's files win. Putting it back at its own index
    /// is the only way to undo a switch-off without changing anything else.
    /// </summary>
    public Dictionary<string, int> DisabledByToolAt { get; set; } = new();
    /// <summary>
    /// Base game IDs per type, needed to avoid allocating IDs that collide with vanilla data.
    /// Not persisted to JSON; populated fresh on each scan.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<DbIdType, HashSet<int>> BaseGameIds { get; set; } = new();

    /// <summary>
    /// The base game's sprite set ID for each file one of its sprite sets names. A mod's accessory
    /// on a number the base game also numbers finds its thumbnail through the base game's entry for
    /// that number, and a mod may take that entry over and point it at a file named for quite
    /// another number -- e.g. a module pack holding the entry for accessory X and naming it
    /// spr_cmnitm_thmbY.bin. Nothing in the mod says X, so moving that accessory needs this.
    /// </summary>
    public Dictionary<string, int> BaseSpriteSetIdByFile { get; set; } = new();

    /// <summary>
    /// Per-mod enabled flag and release date. Not persisted: it comes from config.toml and
    /// mod.json, which the cache's (mtime, size) check on database files cannot track.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, ModMeta> ModMeta { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
    public List<int> TextureIds { get; set; } = new();
    public List<int> SpriteIds { get; set; } = new();
    /// <summary>The sprites inside those sets, each numbered game-wide. See <see cref="DbIdType.SpriteImage"/>.</summary>
    public List<int> SpriteImageIds { get; set; } = new();
}

public sealed class IdUsage
{
    public DbIdType Type { get; set; }
    public int Id { get; set; }
    public string ModName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
}

/// <summary>How a mod's entry relates to the base game entry with the same ID.</summary>
public enum VanillaRelation
{
    /// <summary>The base game does not use this ID at all.</summary>
    NotInBaseGame,
    /// <summary>Same asset slot, changed content: the mod is replacing vanilla on purpose.</summary>
    Override,
    /// <summary>Unrelated content sitting on an ID the base game already uses.</summary>
    SlotCollision
}

public sealed class ConflictParty
{
    public string ModName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public VanillaRelation Relation { get; set; } = VanillaRelation.NotInBaseGame;

    /// <summary>
    /// Other mods holding this very entry word for word, folded into this party so an identical
    /// copy is not counted as a clash. They move with it: left behind on the old number, the copy
    /// became the next scan's conflict -- Mod A moved texture 3, and the same entry in
    /// Mod A - Variant then clashed with Mod B.
    /// </summary>
    public List<ConflictParty> Copies { get; set; } = new();

    /// <summary>The file this party's entry names, where its kind of entry names one.</summary>
    public string? NamedFile { get; set; }

    /// <summary>
    /// The run of consecutive numbers of this mod's own that this number belongs to, when it is
    /// longer than one. The game lists modules and accessories in number order, so a repair moves
    /// the whole run and leaves none of it behind; the row says so rather than letting numbers
    /// nobody ticked move unannounced. Null for a number standing on its own.
    /// </summary>
    public int? RunFirst { get; set; }

    /// <summary>The last number of that run; see <see cref="RunFirst"/>.</summary>
    public int? RunLast { get; set; }

    /// <summary>
    /// False when this mod declares the ID but does not ship the file its entry names. The ID
    /// really is claimed twice, so it is a conflict; but this side has nothing to lose by losing
    /// it, and whoever reads the row should be able to see that without opening both folders.
    /// Neither file page says so: the missing-file section asks whether ANY mod ships the file,
    /// and the opponent here does, while the overlap section needs two mods at one path.
    /// </summary>
    public bool ShipsNamedFile { get; set; } = true;

    /// <summary>
    /// The enabled mods that do ship the file this party's entry names, when ShipsNamedFile is
    /// false. The loader lays every enabled mod's rom folder over one another, so a file one mod
    /// ships answers for a path another mod's entry names: Mod A declares an object set
    /// as stgns402.farc and ships none, while Mod B ships
    /// rom\objset\stgns402.farc, and the game reads that. Empty means the file is nowhere in the
    /// enabled mods, which is also a row under the file page's missing-entry section.
    /// </summary>
    public List<string> NamedFileFrom { get; set; } = new();
}

public sealed class ConflictItem
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DbIdType Type { get; set; }
    public int Id { get; set; }
    public List<ConflictParty> Parties { get; set; } = new();

    /// <summary>
    /// What the contested thing is called, where a name rather than a number is what clashes.
    /// Only ObjectSetName conflicts have one; its Id is merely an index, so this is what the row
    /// shows, what the repair works from, and what the ignore list remembers.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The file the base game's entry for this ID names, when the base game is one of the parties.
    /// Only sprite sets name one.
    /// </summary>
    public string? BaseGameNamedFile => Parties
        .FirstOrDefault(p => string.Equals(p.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal))
        ?.NamedFile;

    /// <summary>
    /// Whether <paramref name="party"/> holds the base game's sprite set under the base game's own
    /// file name: a restyle of that very picture. Moving the number would cut the restyle off from
    /// what it was made for, so nothing moves it -- this is the sprite sets' counterpart of
    /// <see cref="VanillaRelation.Override"/>.
    ///
    /// False when the entry names a different file, because then the base game's entry has been
    /// pointed at a picture of this mod's own -- e.g. a module pack holding the entry for
    /// accessory X and naming it spr_cmnitm_thmbY.bin -- and that is what moving it undoes.
    /// </summary>
    public bool RestylesABaseGameSpriteSet(ConflictParty party) =>
        Type == DbIdType.Sprite
        && BaseGameNamedFile is { Length: > 0 } named
        && string.Equals(named, party.NamedFile, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="party"/> holds the base game's own entry, edited, so that changing
    /// its ID would undo the edit: a Module, Customize, costume or item the scan judged so (see
    /// ModuleTables.EditsVanilla, EditsBaseGameCostume, EditsBaseGameItem), or a sprite set
    /// restyling a base-game picture. The one place this is answered. Smart select, 修复自身 and
    /// 修复对方, the batch confirmation and the tick log all ask it; they used to ask their own
    /// copies, and 修复自身 knew three of the five types while the batches knew none.
    ///
    /// Prerequisite: these types only. An ObjectSet or Texture entry that keeps the base game's
    /// name is marked Override by the scan as well, and smart select has never held those back;
    /// counting them here would change what it ticks.
    /// </summary>
    public bool EditsBaseGame(ConflictParty party) =>
        (IdTypes.IsCostumeItem(Type) || IdTypes.IsModuleTable(Type)) && party.Relation == VanillaRelation.Override
        || RestylesABaseGameSpriteSet(party);
}

public sealed class ConflictDetail
{
    public int Id { get; set; }

    /// <summary>The contested name, where a name rather than a number clashes; see ConflictItem.</summary>
    public string? Name { get; set; }
    public string SelfRelativePath { get; set; } = string.Empty;
    /// <summary>The mods holding this party's entry word for word; see <see cref="ConflictParty.Copies"/>.</summary>
    public List<ConflictParty> SelfCopies { get; set; } = new();
    /// <summary>Every other party claiming this ID.</summary>
    public List<ConflictParty> Opponents { get; set; } = new();

    /// <summary>First opponent's name, for the common single-opponent display.</summary>
    public string OpponentModName => Opponents.Count > 0 ? Opponents[0].ModName : string.Empty;
    public string OpponentModPath => Opponents.Count > 0 ? Opponents[0].RelativePath : string.Empty;
    public DbIdType Type { get; set; }
}

/// <summary>
/// A database a mod ships under a vanilla file name (obj_db.bin rather than the additive
/// mod_obj_db.bin), which makes the loader serve it in place of the base game's copy rather
/// than merging it. Such a file carries the entire vanilla table, so most of its entries are
/// verbatim copies that would otherwise be reported as conflicts with every other such mod.
/// </summary>
public sealed class VanillaReplacement
{
    public string ModName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public DbKind Kind { get; set; }
    public int TotalEntries { get; set; }
    public int IdenticalToVanilla { get; set; }
    public int RealEdits { get; set; }
    public bool Enabled { get; set; }
    /// <summary>
    /// True when the whole file is the game's own file, byte for byte, rather than a database
    /// carrying copies of vanilla entries. A mod shipping one of these adds nothing to the game:
    /// deep sea girl fix carries ten of them, and several mods carry the vanilla bone_data.bin.
    /// </summary>
    public bool SameAsBaseGameFile { get; set; }
    /// <summary>
    /// True when the file is named like a base game database (obj_db.bin) rather than the
    /// additive form (mod_obj_db.bin), so the loader serves it instead of the vanilla file.
    /// False means the copies sit inside a correctly named additive file -- a different
    /// fault with the same symptom, and one the file name alone cannot detect.
    /// </summary>
    public bool WholeFileReplacement { get; set; }
}

/// <summary>
/// One path several enabled mods ship with different contents. The loader does not merge files:
/// it inserts the mod folders in front of the game's own, so the mod that comes first in the
/// priority list wins and what the others ship under that path never loads. The song thumbnail
/// sheet spr_sel_pvtmb.farc is shipped this way by a dozen song packs, which is what
/// ThumbnailSplitter exists to work around.
/// </summary>
/// <summary>
/// One version of a file several mods ship under the same path: the exact bytes, and everyone
/// shipping them. Several mods carrying the same version is common -- a fix passed around, or the
/// base game's own file copied into a mod -- and only the versions tell that apart from a file
/// each mod has really made its own.
/// </summary>
public sealed class FileVersion
{
    public required long Size { get; init; }
    /// <summary>The enabled mods shipping these bytes, in load order.</summary>
    public required List<string> Mods { get; init; }
    /// <summary>
    /// Disabled mods shipping the same bytes. They are off, so they neither win the path nor lose
    /// anything by not being loaded; they are here because the user asked to see disabled mods.
    /// </summary>
    public List<string> DisabledMods { get; init; } = new();
    /// <summary>Whether these are the bytes the game itself ships at this path.</summary>
    public bool SameAsBaseGame { get; init; }
}

public sealed class FileOverlap
{
    /// <summary>The path inside a mod folder, such as rom\2d\spr_sel_pvtmb.farc.</summary>
    public required string RelativePath { get; init; }
    /// <summary>The mods that ship it, in load order: the first one is the one the game uses.</summary>
    public required List<string> Mods { get; init; }
    /// <summary>How many different versions of the file there are; two mods can ship the same one.</summary>
    public int DistinctContents { get; init; }
    /// <summary>
    /// ThumbnailSplitter, when it is installed and has split this file. It writes
    /// spr_sel_pvtmb_&lt;MD5 of the mod's folder name&gt;.farc for each song pack and registers
    /// them in its own sprite database, so every pack's thumbnails show and the shared name
    /// decides nothing. It is named here because it is the only mod known to do this; anything
    /// else that ships a similarly named file is not assumed to.
    /// </summary>
    public string? HandledBy { get; init; }
    /// <summary>The mods HandledBy has not split, whose version of the file still loses.</summary>
    public List<string> NotHandled { get; init; } = new();
    /// <summary>
    /// The mods HandledBy made a file of their own for, so their thumbnails show whoever wins the
    /// shared path. Empty when nothing split this file. The file page lists these under the
    /// splitter's heading and the mods in NotHandled under the losses, both from this one answer.
    /// </summary>
    public IEnumerable<string> SplitMods => HandledBy == null
        ? Enumerable.Empty<string>()
        : Mods.Where(mod => !NotHandled.Contains(mod, StringComparer.OrdinalIgnoreCase));
    /// <summary>
    /// The distinct versions, the one the game loads first. Mods within a version keep load order.
    /// </summary>
    public List<FileVersion> Versions { get; init; } = new();
    /// <summary>The size of the game's own file at this path, or null when the game has none.</summary>
    public long? BaseGameSize { get; init; }

    /// <summary>
    /// The mods whose own costume items ask for the model in this archive. Losing a path only
    /// costs a mod something when it wanted what was there: e.g. a module pack may be passed over on several
    /// files, and only a subset of them are models its own modules wear.
    /// </summary>
    public List<string> NeededBy { get; init; } = new();

    /// <summary>
    /// What became of one version of this file, and the one place that says so. The file page
    /// under both arrangements, the count on the file page's tab and the scan log all ask this.
    /// Each used to answer for itself, and three of the four took "ThumbnailSplitter touched this
    /// path" to mean "nobody loses it": a mod which it found nothing in to split lost its
    /// spr_sel_pvtmb.farc on the page and nowhere else, and the log count disagreed
    /// with the page count.
    ///
    /// In this order, the first that holds: the first version is the one the game reads; a
    /// version a splitter made a file of its own for is read from that file; one that is the
    /// game's own bytes loses nothing; anything else is not in the game.
    /// </summary>
    public OverlapState StateOf(int position)
    {
        var version = Versions[position];
        if (version.Mods.Count == 0) return OverlapState.Disabled;
        if (position == 0) return OverlapState.InGame;
        if (HandledBy != null
            && version.Mods.Any(m => SplitMods.Contains(m, StringComparer.OrdinalIgnoreCase)))
            return OverlapState.InGame;
        return version.SameAsBaseGame ? OverlapState.VanillaContent : OverlapState.Lost;
    }

    /// <summary>The mods whose version of this file is not in the game.</summary>
    public IEnumerable<string> LosingMods(bool opdGeneratorInstalled) =>
        IsPhysicsDataLeftToGenerator(opdGeneratorInstalled)
            ? Enumerable.Empty<string>()
            : Enumerable.Range(1, Math.Max(0, Versions.Count - 1))
                        .Where(v => StateOf(v) == OverlapState.Lost)
                        .SelectMany(v => Versions[v].Mods);

    public bool LosesSomething(bool opdGeneratorInstalled) => LosingMods(opdGeneratorInstalled).Any();

    /// <summary>
    /// The mods HandledBy made no file for, leaving out the one whose copy the game reads at the
    /// path anyway. What the scan log counts as not split.
    /// </summary>
    public IEnumerable<string> UnsplitMods => HandledBy == null || Versions.Count == 0
        ? Enumerable.Empty<string>()
        : NotHandled.Where(m => !Versions[0].Mods.Contains(m, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Physics data is generated for whatever has none while OPD Play Gen is installed, so the
    /// copy that loses this path is not missed. Without the plugin it is missed like any other
    /// file, which is why this asks rather than assuming.
    /// </summary>
    private bool IsPhysicsDataLeftToGenerator(bool opdGeneratorInstalled) =>
        opdGeneratorInstalled
        && RelativePath.Replace('/', Path.DirectorySeparatorChar)
                       .StartsWith(Path.Combine("rom", "osage_play_data") + Path.DirectorySeparatorChar,
                                   StringComparison.OrdinalIgnoreCase);
}

/// <summary>What became of one version of a file several mods ship at one path.</summary>
public enum OverlapState
{
    /// <summary>The game loads it: it won the path, or a mod split it into a file of its own.</summary>
    InGame,
    /// <summary>Not loaded, but the same bytes the game itself ships, so nothing is lost.</summary>
    VanillaContent,
    /// <summary>Not loaded, and the mod's own work, so it is not in the game at all.</summary>
    Lost,
    /// <summary>Only disabled mods hold it: switched off rather than passed over.</summary>
    Disabled
}

/// <summary>
/// A database entry naming a file that no enabled mod and the game itself ship. The entry is
/// merged into the game's database all the same, so the game looks the file up and finds nothing:
/// e.g. a module pack keeps SPR_CMNITM_THMB<id> without shipping
/// spr_cmnitm_thmb<id>.farc, and that module has no thumbnail in the module list.
/// </summary>
public sealed class MissingFile
{
    public required string ModName { get; init; }
    /// <summary>The database holding the entry, relative to the mods folder.</summary>
    public required string DatabaseFile { get; init; }
    public required DbIdType Type { get; init; }
    public required int Id { get; init; }
    /// <summary>The entry's name, as the game looks it up: SPR_CMNITM_THMB6431.</summary>
    public required string EntryName { get; init; }
    /// <summary>The file it names, which nothing ships.</summary>
    public required string FileName { get; init; }
    /// <summary>
    /// A disabled mod that does ship it, when there is one: the entry is not stale, its file has
    /// simply been switched off, and turning that mod back on brings it back.
    /// </summary>
    public string? InDisabledMod { get; init; }
    /// <summary>
    /// The module the file belongs to, where the name says so: the game builds a module's preview
    /// out of its number, so spr_cmnitm_thmb6431.farc is module 6431's thumbnail and its absence
    /// is that module having none.
    /// </summary>
    public int? ModuleId { get; init; }
    /// <summary>
    /// How many of this mod's own costume items ask for the object set this entry declares. Zero
    /// means the record is an orphan: the file is missing, but nothing was ever going to ask for
    /// it, so nothing is lost. Null where the question does not apply -- a sprite set is a
    /// module's preview picture, wanted whenever the module is.
    /// </summary>
    public int? UsedByItems { get; init; }

    /// <summary>That module's name in the mod's own table, when it has one.</summary>
    public string? ModuleName { get; init; }
}

/// <summary>Which link of the module-to-model chain gave way.</summary>
public enum ChainBreakKind
{
    /// <summary>The module names a costume its own mod does not define.</summary>
    CostumeMissing,
    /// <summary>The costume lists an item number nothing provides.</summary>
    ItemMissing,
    /// <summary>The item draws an object set no enabled mod declares.</summary>
    ObjectSetUndeclared,
    /// <summary>The object set is declared, but no mod declaring it ships the archive.</summary>
    ObjectSetFileMissing
}

/// <summary>
/// One place a module stops resolving. A module whose chain breaks still appears in the game's
/// list and can still be worn -- what is missing simply does not draw, which is why this shows
/// up as a costume with only a head rather than as an error.
/// </summary>
public sealed class ModuleChainBreak
{
    public required string ModName { get; init; }
    public required int ModuleId { get; init; }
    public required string ModuleName { get; init; }
    public required ChainBreakKind Kind { get; init; }
    /// <summary>The item this break is about, as the tables name it: "ItemMiku 23205".</summary>
    public string? ItemLabel { get; init; }
    /// <summary>The object set name the item draws, where the break is about one.</summary>
    public string? SetName { get; init; }
    /// <summary>The archive that name asks for, where the break is about one.</summary>
    public string? FileName { get; init; }
    /// <summary>The costume the module names, where the break is about that.</summary>
    public string? CostumeLabel { get; init; }
}

/// <summary>
/// A sprite set one mod's mod_spr_db.bin describes whose pictures are not in the archive the game
/// reads at that path. The game resolves rom\2d\spr_sel_md217cmn.farc by path, so the archive a
/// set is read from need not come from the mod that declared the set: Future Tone Customization
/// describes module 217's set as holding MD_IMG and MD_IMG_FT, while an earlier-priority mod sits
/// earlier in priority with an archive holding only MD_IMG, and the module select screen draws
/// nothing for that module.
///
/// Only archives an enabled mod ships are compared. A set whose archive no mod ships is read from
/// the game's own .cpk, and that case is not examined here.
/// </summary>
public sealed class SpriteSetMismatch
{
    /// <summary>The mod whose mod_spr_db.bin declares the set.</summary>
    public required string ModName { get; init; }
    /// <summary>The set's own name, as the database writes it: SPR_SEL_MD217CMN.</summary>
    public required string SetName { get; init; }
    /// <summary>The archive the set names, as a path inside a mod folder.</summary>
    public required string RelativePath { get; init; }
    /// <summary>The mod the game reads that archive from.</summary>
    public required string LoadedFrom { get; init; }
    /// <summary>The pictures the database names that the archive does not hold: MD_IMG_FT.</summary>
    public required List<string> MissingSprites { get; init; }

    /// <summary>
    /// Whether the pictures the archive does not hold are ones only the mod that declared the set
    /// asks for. The game's own spr_db.bin names SPR_SEL_MD217CMN_MD_IMG and never
    /// SPR_SEL_MD217CMN_MD_IMG_FT -- the _FT pictures came in with Future Tone Customization -- so
    /// when one of those is the one missing, the game's own screen still draws it and only that
    /// mod's does not.
    ///
    /// False when the game names one of them too, because then nothing draws it. Also false when
    /// the game's spr_db.bin could not be read, because not knowing is not the same answer as
    /// knowing it is the mod's own.
    /// </summary>
    public required bool OnlyTheDeclaringModNamesThem { get; init; }
}

public sealed class ScanResult
{
    public required InventoryFile Inventory { get; init; }
    public required List<ConflictItem> Conflicts { get; init; }
    /// <summary>
    /// Base game IDs per type, needed to avoid allocating IDs that collide with vanilla data.
    /// </summary>
    public Dictionary<DbIdType, HashSet<int>> BaseGameIds { get; init; } = new();
    /// <summary>Databases shipped under a vanilla file name; see VanillaReplacement.</summary>
    public List<VanillaReplacement> VanillaReplacements { get; init; } = new();
    /// <summary>
    /// Object set names more than one enabled mod uses for different models, in the order their
    /// conflicts are numbered: a conflict of type ObjectSetName carries the index into this list
    /// as its Id, because the conflict page keys everything by (type, number).
    /// </summary>
    public List<string> ContestedSetNames { get; init; } = new();

    /// <summary>
    /// Every object set name any mod declares. A rename has to land on one nobody holds, and this
    /// is where that is known; the scan reads it anyway, so nothing is read twice for it.
    /// </summary>
    public HashSet<string> AllObjectSetNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether OPD Play Gen is installed and switched on. It writes the physics data for a module
    /// when none is there, which is what makes two mods fighting over an osage_play_data path
    /// cost nothing -- and what makes that conclusion false the moment it is not installed.
    /// </summary>
    public bool OpdGeneratorInstalled { get; init; }
    /// <summary>Paths several enabled mods ship with different contents; see FileOverlap.</summary>
    public List<FileOverlap> FileOverlaps { get; init; } = new();
    /// <summary>Database entries naming files nothing ships; see MissingFile.</summary>
    public List<MissingFile> MissingFiles { get; init; } = new();
    /// <summary>Modules whose chain to a model gives way somewhere; see ModuleChainBreak.</summary>
    public List<ModuleChainBreak> ModuleChainBreaks { get; init; } = new();
    /// <summary>Sprite sets read from an archive another mod ships; see SpriteSetMismatch.</summary>
    public List<SpriteSetMismatch> SpriteSetMismatches { get; init; } = new();
    /// <summary>The enabled mod shipping ThumbnailSplitter.dll, or null when none is.</summary>
    public string? SplitterMod { get; init; }
    /// <summary>The enabled mod shipping FutureToneCustomization.dll, or null when none is.</summary>
    public string? FutureToneCustomizationMod { get; init; }
    /// <summary>Pairs of mods that look like one mod twice over; see ModRelation.</summary>
    public List<ModRelation> ModRelations { get; init; } = new();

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
                    Name = conflict.Name,
                    SelfRelativePath = current.RelativePath,
                    SelfCopies = current.Copies,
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

/// <summary>
/// What two mods have to do with each other, when their files say they may be the same mod. The
/// judgement is about the files only -- an author can perfectly well publish two mods that overlap
/// this much on purpose -- so nothing here is acted on until the user has confirmed it.
/// </summary>
public enum ModRelationKind
{
    /// <summary>Same paths, same bytes: one mod unpacked into two folders.</summary>
    DuplicateInstall,
    /// <summary>Same paths, some bytes differ: two versions of one mod, meant as a choice.</summary>
    TwoVersions,
    /// <summary>The smaller mod's files are nearly all inside the bigger one, mostly unchanged.</summary>
    AbsorbedByPack,
    /// <summary>The same outfit published twice under different module numbers.</summary>
    SameModuleTwice,
    /// <summary>Both put files at the same paths, so only the first one loaded is in the game.</summary>
    SamePathsDifferentContent,
    /// <summary>
    /// A pair this tool has already acted on, which no longer looks like a pair. Making two
    /// versions coexist renames one side's archives, and the shared-path ratio that identifies
    /// them then falls below the threshold -- so the row vanished, taking with it the only way
    /// back to what had been done.
    /// </summary>
    SettledEarlier
}

/// <summary>What the user settled about a ModRelation.</summary>
public enum ModRelationDecision
{
    /// <summary>Not asked yet, or put off.</summary>
    Undecided,
    /// <summary>One mod twice over: never renumber one against the other.</summary>
    SameThing,
    /// <summary>Moved apart so both show in the game.</summary>
    MadeToCoexist,
    /// <summary>Not the same thing after all: treat their clashes like any other.</summary>
    LeaveAsIs
}

/// <summary>Whether a clash between these mods is one the tool may repair.</summary>
public enum ModRelationGate
{
    /// <summary>An ordinary clash: repair it like any other.</summary>
    Free,
    /// <summary>The two may be one mod twice over, and nobody has said yet. Renumbering them
    /// apart would split one outfit in half, so the clash is held back until the user decides.</summary>
    AwaitingReview,
    /// <summary>The user confirmed they are one mod twice over: never renumber one against the other.</summary>
    SettledSame
}

public sealed class ModRelation
{
    public required ModRelationKind Kind { get; init; }
    /// <summary>The smaller side -- the one a repair would move, and the one a pack has absorbed.</summary>
    public required string ModA { get; init; }
    public required string ModB { get; init; }
    /// <summary>
    /// Whether the game loads each side. Settable because switching a mod off happens in
    /// DivaModManager while this tool is open, and a pair with a side switched off needs nothing
    /// done about it -- waiting for the next scan to notice would leave it counted as work.
    /// </summary>
    public bool EnabledA { get; set; }
    public bool EnabledB { get; set; }

    /// <summary>
    /// Whether each mod's folder is still there. A deleted mod is not a disabled one and must not
    /// read as either enabled or disabled: the enable flag is read from the mod's own config.toml,
    /// and a folder that is gone has none, which used to come back as "enabled".
    /// </summary>
    public bool ExistsA { get; set; } = true;
    public bool ExistsB { get; set; } = true;

    /// <summary>Whether the game loads this side: the mod is there and switched on.</summary>
    public bool LiveA => ExistsA && EnabledA;
    public bool LiveB => ExistsB && EnabledB;
    /// <summary>Paths under rom\ that both ship.</summary>
    public int SharedFiles { get; init; }
    /// <summary>Of those, how many hold the same bytes.</summary>
    public int SameContent { get; init; }
    public int DifferentContent { get; init; }
    /// <summary>Each side's own count of files under rom\, which is what the coverage is out of.</summary>
    public int TotalA { get; init; }
    public int TotalB { get; init; }
    /// <summary>A few of the paths whose contents differ, for the user to check against.</summary>
    public List<string> Examples { get; init; } = new();
    /// <summary>SameModuleTwice: how many outfits the two mods both carry.</summary>
    public int SharedModules { get; init; }
    /// <summary>SameModuleTwice: one of those outfits by name, and the number each mod gave it.</summary>
    public string? ModuleName { get; init; }
    public int? ModuleIdA { get; init; }
    public int? ModuleIdB { get; init; }
    public ModRelationDecision Decision { get; set; }

    /// <summary>
    /// Names the pair the same way however the scan happened to reach the two mods, so a decision
    /// made once is still found next time. The kind is deliberately not part of it: what the user
    /// settled is what these two mods are to each other, and the kind is re-derived from their
    /// files every scan. MissingPSPEditStages changed contents and moved from one kind to
    /// another within a day; a decision keyed on the kind would have been orphaned by that.
    /// </summary>
    public string Key => string.Compare(ModA, ModB, StringComparison.OrdinalIgnoreCase) <= 0
        ? $"{ModA}|{ModB}"
        : $"{ModB}|{ModA}";

    /// <summary>
    /// Whether a decision recorded under this key was about the named mod. Restoring a mod puts
    /// back the files a decision changed, so the decision goes with them, and finding which ones
    /// means reading the key back apart. A mod folder's name cannot hold a vertical bar, so the
    /// two sides always come back whole.
    /// </summary>
    public static bool KeyNames(string key, string mod) =>
        key.Split('|').Any(side => string.Equals(side, mod, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the two mods being related makes renumbering the wrong answer. Two copies of one
    /// release, or a single item a pack already holds, clash on numbers that mean the same thing:
    /// moving one off them produces two half-outfits rather than two working ones. One outfit on
    /// two different numbers does not clash at all, and two mods replacing the same files of the
    /// game's own may still clash on numbers, where renumbering is the right fix.
    /// </summary>
    private bool RenumberingWouldSplitIt => Kind is ModRelationKind.DuplicateInstall
        or ModRelationKind.TwoVersions or ModRelationKind.AbsorbedByPack;

    /// <summary>
    /// What may be done about a clash among these mods. The relation only speaks for its own two:
    /// once a third mod is in the clash, renumbering is between it and them and is nobody's
    /// business but the ordinary rules'.
    /// </summary>
    /// <summary>
    /// Pairs that still need something done about them: undecided, and both mods switched on.
    /// Switching one off in DivaModManager settles the pair as surely as answering does -- what
    /// the other one holds is no longer in the game.
    /// </summary>
    public static int Pending(IEnumerable<ModRelation> relations) =>
        relations.Count(r => r.Decision == ModRelationDecision.Undecided && r.LiveA && r.LiveB);

    /// <summary>Pairs left alone because one of the two is switched off or gone.</summary>
    public static int SetAside(IEnumerable<ModRelation> relations) =>
        relations.Count(r => r.Decision == ModRelationDecision.Undecided && !(r.LiveA && r.LiveB));

    public static ModRelationGate GateFor(IReadOnlyList<ModRelation> relations, IReadOnlyCollection<string> mods)
    {
        if (mods.Count < 2) return ModRelationGate.Free;

        var gate = ModRelationGate.Free;
        foreach (var relation in relations)
        {
            if (!mods.All(m => string.Equals(m, relation.ModA, StringComparison.OrdinalIgnoreCase)
                               || string.Equals(m, relation.ModB, StringComparison.OrdinalIgnoreCase)))
                continue;

            // A mod that is no longer on disk holds nothing back: whatever it used to claim is
            // not in the game, so the other side's clash is an ordinary one again.
            if (!relation.ExistsA || !relation.ExistsB) continue;
            if (relation.Decision == ModRelationDecision.SameThing) return ModRelationGate.SettledSame;
            if (relation.Decision == ModRelationDecision.Undecided && relation.RenumberingWouldSplitIt)
                gate = ModRelationGate.AwaitingReview;
        }
        return gate;
    }
}
