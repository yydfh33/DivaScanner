using System.Text;
using System.Text.RegularExpressions;

namespace DivaScanner.WinForms;

/// <summary>
/// The numbering in a mod's module, accessory and costume tables. Two mods on the same module
/// number leave the game one module with parts of both -- one name, the other's preview image,
/// and a module that never appears: two mods can both define RIN module 6133, costume 6133
/// and accessory 6133.
///
/// Each record comes with its definition, every field but the number, so two mods shipping the
/// same module word for word are recognised as copies rather than a clash.
/// </summary>
public static class ModuleTables
{
    public sealed record Entry(DbIdType Type, int Id, string Definition, string RelativeFile);

    /// <summary>
    /// The files the loader reads, relative to a mod folder. The mod_ forms merge into the game's
    /// table; the plain forms replace it whole. Backups and suffixed copies are not loaded, so
    /// they are not read either.
    /// </summary>
    private static readonly (string Path, DbIdType Kind)[] Files =
    {
        (@"rom\mod_gm_module_tbl.farc", DbIdType.Module),
        (@"rom\gm_module_tbl.farc", DbIdType.Module),
        (@"rom\mod_gm_customize_item_tbl.farc", DbIdType.Customize),
        (@"rom\gm_customize_item_tbl.farc", DbIdType.Customize),
        (@"rom\" + CostumeItemTable.ArchiveFileName, DbIdType.CostumeMiku),
    };

    private static readonly HashSet<string> ModuleFields = new(StringComparer.Ordinal) { "chara", "cos", "name" };
    private static readonly HashSet<string> CustomizeFields = new(StringComparer.Ordinal) { "chara", "name", "obj_id", "parts", "bind_module" };

    private static readonly Regex ModuleLine =
        new(@"^module\.(\d+)\.([^=\r\n]+?)\s*=\s*(.*?)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex CustomizeLine =
        new(@"^cstm_item\.(\d+)\.([^=\r\n]+?)\s*=\s*(.*?)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex CostumeLine =
        new(@"^cos\.(\d+)\.([^=\r\n]+?)\s*=\s*(.*?)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>Every module, accessory and costume the mod folder defines.</summary>
    public static List<Entry> ReadMod(string modDir, string modsRoot)
    {
        var entries = new List<Entry>();
        foreach (var (path, kind) in Files)
        {
            var full = Path.Combine(modDir, path);
            var rel = Path.GetRelativePath(modsRoot, full);
            if (File.Exists(full))
                entries.AddRange(Read(File.ReadAllBytes(full), kind, rel));
            // A few mods ship the archive unpacked, as a folder of the same name without .farc.
            else if (kind != DbIdType.CostumeMiku && Directory.Exists(Path.ChangeExtension(full, null)))
                foreach (var file in Directory.EnumerateFiles(Path.ChangeExtension(full, null)))
                    entries.AddRange(ReadText(File.ReadAllText(file), kind, Path.GetFileName(file), rel));
        }
        return entries;
    }

    /// <summary>
    /// The records in one table archive. <paramref name="kind"/> is Module, Customize, or any
    /// costume type for a costume archive, where the character comes from each table's name.
    /// </summary>
    public static List<Entry> Read(byte[] bytes, DbIdType kind, string relativeFile)
    {
        var entries = new List<Entry>();
        var (magic, farcEntries) = ObjectSetEditor.ReadHeader(bytes, relativeFile);
        foreach (var e in farcEntries)
        {
            string text;
            try { text = Encoding.UTF8.GetString(ObjectSetEditor.Extract(bytes, magic, e)); }
            catch { continue; }
            entries.AddRange(ReadText(text, kind, e.Name, relativeFile));
        }
        return entries;
    }

    private static IEnumerable<Entry> ReadText(string text, DbIdType kind, string innerName, string relativeFile)
    {
        Regex line;
        DbIdType type;
        if (kind == DbIdType.Module) { line = ModuleLine; type = DbIdType.Module; }
        else if (kind == DbIdType.Customize) { line = CustomizeLine; type = DbIdType.Customize; }
        else
        {
            // Costumes are numbered per character, in that character's item table.
            if (IdTypes.CostumeItemTypeOfTable(Path.GetFileName(innerName)) is not { } itemType) yield break;
            line = CostumeLine;
            type = IdTypes.CostumeOfItemType(itemType);
        }

        var records = new Dictionary<string, SortedDictionary<string, string>>();
        foreach (Match m in line.Matches(text))
        {
            if (!records.TryGetValue(m.Groups[1].Value, out var fields))
                records[m.Groups[1].Value] = fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
            fields[m.Groups[2].Value] = m.Groups[3].Value;
        }

        foreach (var fields in records.Values)
        {
            if (!fields.TryGetValue("id", out var raw) || !int.TryParse(raw, out var id)) continue;
            // Only the fields that decide what the game shows. Copies of one module that differ in
            // shop price, sale dates or menu position are still that module.
            var shown = type switch
            {
                DbIdType.Module => ModuleFields,
                DbIdType.Customize => CustomizeFields,
                _ => null
            };
            var definition = string.Join("\n", fields.Where(f => f.Key != "id" && (shown == null || shown.Contains(f.Key)))
                                                     .Select(f => f.Key + "=" + f.Value));
            yield return new Entry(type, id, definition, relativeFile);
        }
    }

    private static bool SameName(string mine, string vanilla)
    {
        var name = Field(vanilla, "name");
        return name.Length > 0 && string.Equals(Field(mine, "name").Trim(), name.Trim(), StringComparison.Ordinal);
    }

    /// <summary>One field of a definition, or "" when it has none.</summary>
    public static string Field(string definition, string name)
    {
        foreach (var line in definition.Split('\n'))
            if (line.StartsWith(name + "=", StringComparison.Ordinal)) return line[(name.Length + 1)..];
        return "";
    }

    /// <summary>
    /// Whether a mod's Module or Customize on a base-game ID is that base-game record, edited,
    /// rather than something new that landed on an ID the game already uses. It is an edit when it
    /// keeps the base game's name, or the character and the costume (Module) or item (Customize).
    ///
    /// Models are no longer compared. Every Miku costume shares MIKITM301 and the like,
    /// so a shared model said nothing, and the case they were brought in for -- a mod that swaps
    /// a single character's skeleton while handing Module 113 ブラックワンピース to MEIKO -- keeps the
    /// base game's name on all five of its Modules, which the first rule already reads.
    /// </summary>
    public static bool EditsVanilla(DbIdType type, string mine, string vanilla)
    {
        if (type is DbIdType.Module or DbIdType.Customize && SameName(mine, vanilla)) return true;
        // A customize item for every character (chara=ALL) keeps the base game's obj_id under
        // another name -- Pseudo-Daruma Ring Module's 133 keeps obj_id=1626.
        var sameChara = string.Equals(Field(mine, "chara"), Field(vanilla, "chara"), StringComparison.OrdinalIgnoreCase);
        if (type == DbIdType.Module && sameChara && Field(mine, "cos").Length > 0 && Field(mine, "cos") == Field(vanilla, "cos")) return true;
        if (type == DbIdType.Customize && sameChara && Field(mine, "obj_id").Length > 0 && Field(mine, "obj_id") == Field(vanilla, "obj_id")) return true;
        return false;
    }

    /// <summary>
    /// The costume a Module wears: its character's costume type, and the costume ID. The cos field
    /// is one more than the costume ID -- the game reads COS_062 and subtracts one (ReDIVA
    /// src/CRE/module_table.cpp, cos--) -- so COS_062 is costume 61.
    /// </summary>
    public static (DbIdType Type, int Id)? CostumeOf(string module)
    {
        var itemType = IdTypes.ItemTypeOfChara(Field(module, "chara"));
        var cos = Field(module, "cos");
        if (itemType == null || !cos.StartsWith("COS_", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(cos[4..], out var number)) return null;
        return (IdTypes.CostumeOfItemType(itemType.Value), number - 1);
    }

    /// <summary>
    /// Whether a mod's costume on a base-game ID is the base game's costume, edited. It is, unless
    /// one of the mod's own new Modules -- on an ID the base game does not use -- wears it: then the
    /// costume was made for that Module and only its ID happens to be the base game's, and moving it
    /// (with the Module's cos field) keeps the Module dressed while the base game's costume comes
    /// back. With no new Module of its own wearing it, the only thing the costume does is change
    /// what a base-game Module wears -- Miku mousou(PHS) on Costume·Miku 84 -- and moving it would
    /// leave it worn by nothing.
    /// </summary>
    /// <param name="mod">Every Module, Customize, costume and item the mod defines.</param>
    /// <param name="isBase">Whether the base game uses this ID of this type.</param>
    public static bool EditsBaseGameCostume(DbIdType costumeType, int costumeId,
        IReadOnlyList<(DbIdType Type, int Id, string Definition)> mod, Func<DbIdType, int, bool> isBase) =>
        !WornByOwnNewModule(costumeType, costumeId, mod, isBase);

    /// <summary>
    /// Whether a mod's item on a base-game ID is the base game's item, edited. It is, unless the
    /// mod's own new things use it: a costume worn by one of its own new Modules, or a Customize
    /// hung on one. Take Off Module Pack changes Item·Miku 1, which only base-game Modules wear, and
    /// is an edit; MV Rolling Girl Miku changes Item·Miku 301 for its own new Module 6257, and
    /// keeping that ID would change the part for every Miku costume that uses 301.
    /// </summary>
    public static bool EditsBaseGameItem(DbIdType itemType, int itemNo,
        IReadOnlyList<(DbIdType Type, int Id, string Definition)> mod, Func<DbIdType, int, bool> isBase)
    {
        var costumeType = IdTypes.CostumeOfItemType(itemType);
        foreach (var (type, id, definition) in mod)
        {
            if (type == costumeType && CostumeItems(definition).Contains(itemNo)
                && WornByOwnNewModule(costumeType, id, mod, isBase))
                return false;
            if (type == DbIdType.Customize && Field(definition, "obj_id") == itemNo.ToString()
                && int.TryParse(Field(definition, "bind_module"), out var module)
                && !isBase(DbIdType.Module, module)
                && mod.Any(e => e.Type == DbIdType.Module && e.Id == module))
                return false;
        }
        return true;
    }

    private static bool WornByOwnNewModule(DbIdType costumeType, int costumeId,
        IReadOnlyList<(DbIdType Type, int Id, string Definition)> mod, Func<DbIdType, int, bool> isBase) =>
        mod.Any(e => e.Type == DbIdType.Module && !isBase(DbIdType.Module, e.Id)
                     && CostumeOf(e.Definition) == (costumeType, costumeId));

    /// <summary>The object sets a module's costume, an accessory or a costume is drawn with.</summary>
    public static HashSet<string> ModelsOf(DbIdType type, string definition, Func<DbIdType, int, string?> lookup)
    {
        var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DbIdType? itemType;
        IEnumerable<int> itemNumbers;
        if (type == DbIdType.Module)
        {
            itemType = IdTypes.ItemTypeOfChara(Field(definition, "chara"));
            var cos = Field(definition, "cos");
            // A module dresses costume N as COS_(N+1).
            if (itemType == null || !cos.StartsWith("COS_", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(cos[4..], out var cosNumber)) return models;
            var costume = lookup(IdTypes.CostumeOfItemType(itemType.Value), cosNumber - 1);
            if (costume == null) return models;
            itemNumbers = CostumeItems(costume);
        }
        else if (type == DbIdType.Customize)
        {
            itemType = IdTypes.ItemTypeOfChara(Field(definition, "chara"));
            if (itemType == null || !int.TryParse(Field(definition, "obj_id"), out var item)) return models;
            itemNumbers = new[] { item };
        }
        else
        {
            itemType = DbIdType.ItemMiku + (type - DbIdType.CostumeMiku);
            itemNumbers = CostumeItems(definition);
        }

        foreach (var number in itemNumbers)
            if (lookup(itemType.Value, number) is { } item)
                models.UnionWith(CostumeItemTable.ObjectSetsOf(item));
        return models;
    }

    private static IEnumerable<int> CostumeItems(string costume) =>
        costume.Split('\n')
               .Where(l => Regex.IsMatch(l, @"^item\.\d+="))
               .Select(l => int.TryParse(l[(l.IndexOf('=') + 1)..], out var n) ? n : -1)
               .Where(n => n >= 0);
}
