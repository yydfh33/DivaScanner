using System.Text;
using System.Text.RegularExpressions;

namespace DivaScanner.WinForms;

/// <summary>
/// The numbering the ID scan never looked at.
///
/// Object sets, textures and sprites are three namespaces; a mod also claims module slots,
/// costume slots, customize items and string slots, and none of those live in a *_db.bin.
/// They are plain key=value text inside a FArC (or a loose .toml), and two mods claiming the
/// same number there merge silently: the game takes the record from whichever loads last and
/// the name from whoever bound it, so a costume can show one mod's name over another's model.
/// That is what "the model does not match the name" turned out to be.
/// </summary>
public enum TableIdKind
{
    /// <summary>A module slot: gm_module_tbl's `module.N.id`.</summary>
    Module,
    /// <summary>A costume: `cos=COS_nnn` in the module table, `cos.N.id` in chritm_prop.</summary>
    Costume,
    /// <summary>An accessory: gm_customize_item_tbl's `cstm_item.N.id`.</summary>
    CustomizeItem,
    /// <summary>A string slot in lang2/mod_str_array.toml, which is where names come from.</summary>
    StringSlot
}

/// <summary>One numbered thing a mod claims, and what it says about it.</summary>
public sealed record TableEntry(TableIdKind Kind, int Id, string ModName, string Label, string File)
{
    /// <summary>For a module: which character it dresses. Empty where the kind has no character.</summary>
    public string Character { get; init; } = "";
    /// <summary>For a module: the costume it points at.</summary>
    public string Costume { get; init; } = "";
}

/// <summary>Several mods claiming the same number in the same namespace.</summary>
public sealed record TableConflict(TableIdKind Kind, int Id, IReadOnlyList<TableEntry> Claims)
{
    /// <summary>
    /// True when the claims disagree about what the number means. Two mods writing the same
    /// name for the same slot is duplication, not a clash; different names are what shows up
    /// in the game as the wrong costume.
    /// </summary>
    public bool Contradictory =>
        Claims.Select(c => c.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1
        || Claims.Select(c => c.Costume).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
}

public static class TableIndex
{
    private static readonly Regex ModuleField =
        new(@"^module\.(\d+)\.(id|name|cos|chara)\s*=\s*(.*)$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex ItemField =
        new(@"^cstm_item\.(\d+)\.(id|name|chara)\s*=\s*(.*)$", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex CostumeField =
        new(@"^cos\.(\d+)\.id\s*=\s*(\d+)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
    /// <summary>
    /// Two shapes in the wild: `en.module.1119 = "..."`, which binds a name to a module, and a
    /// bare `1394 = "..."`, which writes a string slot directly.
    /// </summary>
    private static readonly Regex StringLine =
        new(@"^\s*(?:(?<lang>[a-z]{2})\.)?(?<what>module|customize)?\.?(?<id>\d+)\s*=\s*""(?<text>.*)""\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>Everything the mods in this folder claim, across all four namespaces.</summary>
    public static List<TableEntry> Scan(string modsRoot, Action<string>? log = null)
    {
        var entries = new List<TableEntry>();
        if (!Directory.Exists(modsRoot)) return entries;

        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        {
            var modName = Path.GetFileName(modDir);
            try
            {
                ReadModuleTables(modDir, modName, entries);
                ReadCustomizeTables(modDir, modName, entries);
                ReadCostumeTables(modDir, modName, entries);
                ReadStringArrays(modDir, modName, entries);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[TABLE] {modName}: {ex.Message}");
            }
        }
        return entries;
    }

    /// <summary>
    /// Every name each mod gives its modules and accessories, in every language it writes, so
    /// a module seen in the game can be traced back to the folder that ships it. Folder names
    /// are not included; the caller matches those itself.
    /// </summary>
    public static Dictionary<string, List<string>> NamesByMod(string modsRoot, Action<string>? log = null)
    {
        var names = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(modsRoot)) return names;

        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        {
            var modName = Path.GetFileName(modDir);
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var (_, text) in TextEntries(modDir, "*gm_module_tbl*"))
                    foreach (Match m in ModuleField.Matches(text))
                        if (m.Groups[2].Value == "name") found.Add(m.Groups[3].Value.Trim());
                foreach (var (_, text) in TextEntries(modDir, "*gm_customize_item_tbl*"))
                    foreach (Match m in ItemField.Matches(text))
                        if (m.Groups[2].Value == "name") found.Add(m.Groups[3].Value.Trim());
                foreach (var path in Directory.EnumerateFiles(modDir, "*str_array*", SearchOption.AllDirectories).Where(IsLoaded))
                    foreach (Match m in StringLine.Matches(File.ReadAllText(path)))
                        if (m.Groups["what"].Success && m.Groups["what"].Value.Length > 0)
                            found.Add(m.Groups["text"].Value);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[TABLE] {modName}: {ex.Message}");
            }

            found.RemoveWhere(string.IsNullOrWhiteSpace);
            if (found.Count > 0) names[modName] = found.ToList();
        }
        return names;
    }

    /// <summary>
    /// Whether the loader would read the file at all. A repair's .bak -- and the tool's own
    /// temporary files -- carry the old numbers, and reading them made a repaired module look as
    /// if it still held the number it was moved from.
    /// </summary>
    private static bool IsLoaded(string path) =>
        !path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        && !path.EndsWith(".rollback", StringComparison.OrdinalIgnoreCase);

    /// <summary>Numbers claimed by more than one mod, worst first.</summary>
    public static List<TableConflict> Conflicts(IEnumerable<TableEntry> entries) =>
        entries.GroupBy(e => (e.Kind, e.Id))
               .Select(g => new TableConflict(g.Key.Kind, g.Key.Id, MergePerMod(g)))
               .Where(c => c.Claims.Count > 1)
               .OrderByDescending(c => c.Claims.Count)
               .ThenBy(c => c.Kind)
               .ThenBy(c => c.Id)
               .ToList();

    /// <summary>
    /// One claim per mod. A mod usually states the same number twice -- once in the table that
    /// defines the module and once in the string array that names it -- and counting both
    /// turns a two-way clash into a four-way one.
    /// </summary>
    private static List<TableEntry> MergePerMod(IEnumerable<TableEntry> claims) =>
        claims.GroupBy(e => e.ModName, StringComparer.OrdinalIgnoreCase)
              .Select(byMod =>
              {
                  // The table entry carries the character and costume; the string array carries
                  // the name. Keep the richer one and borrow a name if it has none.
                  var richest = byMod.OrderByDescending(e => e.Character.Length + e.Costume.Length).First();
                  if (richest.Label.Length > 0) return richest;

                  var named = byMod.FirstOrDefault(e => e.Label.Length > 0);
                  return named == null ? richest : richest with { Label = named.Label };
              })
              .ToList();

    private static IEnumerable<(string File, string Text)> TextEntries(string modDir, string pattern)
    {
        foreach (var archive in Directory.EnumerateFiles(modDir, pattern, SearchOption.AllDirectories).Where(IsLoaded))
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(archive); }
            catch { continue; }

            var (magic, farcEntries) = ObjectSetEditor.ReadHeader(bytes, archive);
            if (farcEntries.Count == 0)
            {
                // Not an archive at all: a few mods ship the table as a loose file.
                yield return (archive, Encoding.UTF8.GetString(bytes));
                continue;
            }

            foreach (var entry in farcEntries)
            {
                string text;
                try { text = Encoding.UTF8.GetString(ObjectSetEditor.Extract(bytes, magic, entry)); }
                catch { continue; }
                yield return (archive, text);
            }
        }
    }

    private static void ReadModuleTables(string modDir, string modName, List<TableEntry> into)
    {
        foreach (var (file, text) in TextEntries(modDir, "*gm_module_tbl*"))
        {
            var fields = new Dictionary<string, Dictionary<string, string>>();
            foreach (Match m in ModuleField.Matches(text))
            {
                if (!fields.TryGetValue(m.Groups[1].Value, out var one))
                    fields[m.Groups[1].Value] = one = new Dictionary<string, string>();
                one[m.Groups[2].Value] = m.Groups[3].Value.Trim();
            }

            foreach (var one in fields.Values)
            {
                if (!one.TryGetValue("id", out var raw) || !int.TryParse(raw, out var id)) continue;
                into.Add(new TableEntry(TableIdKind.Module, id, modName,
                    one.GetValueOrDefault("name", ""), file)
                {
                    Character = one.GetValueOrDefault("chara", ""),
                    Costume = one.GetValueOrDefault("cos", "")
                });
            }
        }
    }

    private static void ReadCustomizeTables(string modDir, string modName, List<TableEntry> into)
    {
        foreach (var (file, text) in TextEntries(modDir, "*gm_customize_item_tbl*"))
        {
            var fields = new Dictionary<string, Dictionary<string, string>>();
            foreach (Match m in ItemField.Matches(text))
            {
                if (!fields.TryGetValue(m.Groups[1].Value, out var one))
                    fields[m.Groups[1].Value] = one = new Dictionary<string, string>();
                one[m.Groups[2].Value] = m.Groups[3].Value.Trim();
            }

            foreach (var one in fields.Values)
            {
                if (!one.TryGetValue("id", out var raw) || !int.TryParse(raw, out var id)) continue;
                into.Add(new TableEntry(TableIdKind.CustomizeItem, id, modName,
                    one.GetValueOrDefault("name", ""), file)
                {
                    Character = one.GetValueOrDefault("chara", "")
                });
            }
        }
    }

    private static void ReadCostumeTables(string modDir, string modName, List<TableEntry> into)
    {
        foreach (var (file, text) in TextEntries(modDir, "*chritm_prop*"))
        {
            foreach (Match m in CostumeField.Matches(text))
            {
                if (!int.TryParse(m.Groups[2].Value, out var id)) continue;
                // The table is per character, named for it: mikitm_tbl.txt, tetitm_tbl.txt.
                into.Add(new TableEntry(TableIdKind.Costume, id, modName, "", file));
            }
        }
    }

    private static void ReadStringArrays(string modDir, string modName, List<TableEntry> into)
    {
        foreach (var path in Directory.EnumerateFiles(modDir, "*str_array*", SearchOption.AllDirectories).Where(IsLoaded))
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch { continue; }

            foreach (Match m in StringLine.Matches(text))
            {
                if (!int.TryParse(m.Groups["id"].Value, out var id)) continue;

                // Only one language needs counting, or every slot looks eight-way claimed by
                // the mod that wrote it. English where there is one, else the unprefixed form.
                var lang = m.Groups["lang"].Value;
                if (lang.Length > 0 && lang != "en") continue;

                var kind = m.Groups["what"].Value == "module" ? TableIdKind.Module : TableIdKind.StringSlot;
                into.Add(new TableEntry(kind, id, modName, m.Groups["text"].Value, path));
            }
        }
    }
}
