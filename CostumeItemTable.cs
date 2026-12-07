using System.Text;
using System.Text.RegularExpressions;

namespace DivaScanner.WinForms;

/// <summary>
/// The costume item tables in a mod's rom/mod_chritm_prop.farc: one plain-text key=value file per
/// character (mikitm_tbl.txt, rinitm_tbl.txt, ...), numbering that character's items.
///
/// A costume lists its parts by item number (cos.M.item.K), and an item says which model it draws
/// (item.N.objset.M). Two mods giving the same character the same item number merge silently: the
/// game keeps one definition, so the other mod's costume draws somebody else's part in that slot.
/// That is what "the body is missing, the head is fine" turned out to be for Bloom and four more.
/// </summary>
public static class CostumeItemTable
{
    /// <summary>Where a mod keeps its costume tables, relative to the mod folder.</summary>
    public const string ArchiveFileName = "mod_chritm_prop.farc";

    /// <summary>Every copy of mod_chritm_prop.farc in this mod that the game could read.</summary>
    public static List<string> ArchivesInMod(string modDir) => ModFileCopies.Find(modDir, "", ArchiveFileName);

    /// <summary>One item as a mod defines it.</summary>
    /// <param name="Definition">Every field except the number, so two copies of one item compare equal.</param>
    public sealed record Item(DbIdType Type, int No, string Definition);

    private static readonly Regex ItemField = new(@"^item\.(\d+)\.(.+?)=(.*?)\r?$", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>
    /// The fields that hold another item's number, found by listing every field of every table in
    /// the collection and checking which values name an item of the same table. Anything else
    /// that happens to equal an item number -- a length, a flag -- is a value, not a reference.
    /// </summary>
    private static readonly string ReferencePattern = @"item\.\d+\.no|cos\.\d+\.item\.\d+|item\.\d+\.org_itm|dbgset\.\d+\.item\.\d+";

    public static List<Item> Read(string archivePath) => Read(File.ReadAllBytes(archivePath), archivePath);

    /// <summary>The object sets an item draws (its objset.N fields), upper-cased.</summary>
    public static HashSet<string> ObjectSetsOf(string definition) =>
        definition.Split('\n')
            .Where(l => Regex.IsMatch(l, @"^objset\.\d+="))
            .Select(l => l[(l.IndexOf('=') + 1)..].Trim().ToUpperInvariant())
            .Where(v => v.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Every item in the archive's standard character tables. Throws when the archive cannot be read.</summary>
    public static List<Item> Read(byte[] archive, string displayName)
    {
        var (magic, entries) = ObjectSetEditor.ReadHeader(archive, displayName);
        if (entries.Count == 0)
            throw new InvalidOperationException($"'{displayName}' 不是本工具能读取的档案格式。");

        var items = new List<Item>();
        foreach (var entry in entries)
        {
            // Only the names the game loads. One mod carries "lenitm_tbl - copy.txt" alongside
            // the real table; counting it would invent a clash with itself.
            if (IdTypes.CostumeItemTypeOfTable(entry.Name) is not DbIdType type) continue;

            var text = Encoding.UTF8.GetString(ObjectSetEditor.Extract(archive, magic, entry));
            var fields = new Dictionary<string, SortedDictionary<string, string>>();
            foreach (Match m in ItemField.Matches(text))
            {
                if (!fields.TryGetValue(m.Groups[1].Value, out var one))
                    fields[m.Groups[1].Value] = one = new SortedDictionary<string, string>(StringComparer.Ordinal);
                one[m.Groups[2].Value] = m.Groups[3].Value.Trim();
            }

            foreach (var one in fields.Values)
            {
                if (!one.TryGetValue("no", out var raw) || !int.TryParse(raw, out var no)) continue;
                var definition = string.Join("\n", one.Where(kv => kv.Key != "no").Select(kv => kv.Key + "=" + kv.Value));
                items.Add(new Item(type, no, definition));
            }
        }
        return items;
    }

    /// <summary>
    /// Move one item number to another in one character's table, and every reference to it in that
    /// table with it: the item itself, the costumes listing it, the variants naming it as their
    /// original, and the debug sets. Only the digits change; line endings and every other byte of the
    /// text stay. Returns the number of places rewritten; the archive is left untouched when none.
    /// </summary>
    /// <summary>
    /// Point an item's objset lines at an object set that has been renamed. The item table names
    /// the set rather than a number, so renaming the set without this leaves the item asking for a
    /// model that is no longer there.
    /// </summary>
    public static int ReplaceObjectSetName(string archivePath, DbIdType type, string oldSet, string newSet,
        Action<string>? log = null, Action<string>? aboutToWrite = null)
    {
        var tableName = IdTypes.TableOfCostumeItemType(type);
        var bytes = File.ReadAllBytes(archivePath);
        var (magic, entries) = ObjectSetEditor.ReadHeader(bytes, archivePath);
        if (entries.Count == 0)
            throw new InvalidOperationException($"无法改写 '{Path.GetFileName(archivePath)}'：档案头解析失败。");

        var line = new Regex($@"^((?:item|cstm_item)\.\d+\.objset(?:\.\d+)?[ \t]*=[ \t]*){Regex.Escape(oldSet)}([ \t]*\r?)$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);
        var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        int hits = 0;
        foreach (var entry in entries)
        {
            var raw = ObjectSetEditor.Extract(bytes, magic, entry);
            if (!entry.Name.Equals(tableName, StringComparison.OrdinalIgnoreCase))
            {
                payloads[entry.Name] = raw;
                continue;
            }

            var text = Encoding.UTF8.GetString(raw);
            int here = 0;
            var updated = line.Replace(text, m => { here++; return m.Groups[1].Value + newSet + m.Groups[2].Value; });

            // The only change allowed is the name itself.
            if (updated.Length - text.Length != here * (newSet.Length - oldSet.Length))
                throw new InvalidOperationException(
                    $"Rewriting '{Path.GetFileName(archivePath)}/{entry.Name}' changed more than the object set names.");

            hits += here;
            payloads[entry.Name] = here == 0 ? raw : Encoding.UTF8.GetBytes(updated);
        }

        if (hits == 0) return 0;

        var order = entries.Select(e => e.Name).ToList();
        var alignment = ObjectSetEditor.ReadAlignment(bytes);
        var temp = archivePath + ".tmp";
        try
        {
            if (!ObjectSetEditor.EnsureMml(log))
                throw new InvalidOperationException("MikuMikuLibrary 不可用，无法写入档案。");
            ObjectSetEditor.Repack(temp, magic != "FArc", order, payloads, alignment);
            ObjectSetEditor.VerifyRepack(temp, order, payloads, alignment);
            // The caller takes the backup here, not earlier: everything above can still throw,
            // and a backup of a file that was never written is a backup nobody asked for.
            aboutToWrite?.Invoke(archivePath);
            File.Move(temp, archivePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }

        log?.Invoke($"[ITEM] {Path.GetFileName(archivePath)}/{tableName}: {hits} place(s) {oldSet} -> {newSet}");
        return hits;
    }

    public static int ReplaceItemNumber(string archivePath, DbIdType type, int oldNo, int newNo,
        Action<string>? log = null, Action<string>? aboutToWrite = null)
    {
        var tableName = IdTypes.TableOfCostumeItemType(type);
        var bytes = File.ReadAllBytes(archivePath);
        var (magic, entries) = ObjectSetEditor.ReadHeader(bytes, archivePath);
        if (entries.Count == 0)
            throw new InvalidOperationException($"无法改写 '{Path.GetFileName(archivePath)}'：档案头解析失败。");

        var line = new Regex($@"^((?:{ReferencePattern})[ \t]*=[ \t]*){oldNo}([ \t]*\r?)$", RegexOptions.Multiline);
        var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        int hits = 0;
        foreach (var entry in entries)
        {
            var raw = ObjectSetEditor.Extract(bytes, magic, entry);
            if (!entry.Name.Equals(tableName, StringComparison.OrdinalIgnoreCase))
            {
                payloads[entry.Name] = raw;
                continue;
            }

            var text = Encoding.UTF8.GetString(raw);
            int here = 0;
            var updated = line.Replace(text, m =>
            {
                here++;
                return m.Groups[1].Value + newNo + m.Groups[2].Value;
            });

            // The only change allowed is the digits.
            int perHit = newNo.ToString().Length - oldNo.ToString().Length;
            if (updated.Length - text.Length != here * perHit)
                throw new InvalidOperationException(
                    $"Rewriting '{Path.GetFileName(archivePath)}/{entry.Name}' changed more than the item numbers " +
                    $"({text.Length} -> {updated.Length} chars for {here} reference(s)).");

            hits += here;
            payloads[entry.Name] = here == 0 ? raw : Encoding.UTF8.GetBytes(updated);
        }

        if (hits == 0) return 0;

        var order = entries.Select(e => e.Name).ToList();
        var alignment = ObjectSetEditor.ReadAlignment(bytes);
        var temp = archivePath + ".tmp";
        try
        {
            if (!ObjectSetEditor.EnsureMml(log))
                throw new InvalidOperationException("MikuMikuLibrary 不可用，无法写入档案。");
            ObjectSetEditor.Repack(temp, magic != "FArc", order, payloads, alignment);
            ObjectSetEditor.VerifyRepack(temp, order, payloads, alignment);
            // The caller takes the backup here, not earlier: everything above can still throw,
            // and a backup of a file that was never written is a backup nobody asked for.
            aboutToWrite?.Invoke(archivePath);
            File.Move(temp, archivePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }

        log?.Invoke($"[ITEM] {Path.GetFileName(archivePath)}/{tableName}: {hits} place(s) {oldNo} -> {newNo}");
        return hits;
    }
}
