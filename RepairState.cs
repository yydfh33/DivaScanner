using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DivaScanner.WinForms;

/// <summary>
/// What became of a file this tool rewrote. Worked out by comparing the file on disk against
/// the two fingerprints taken when it was repaired.
/// </summary>
/// <summary>repair_state.json is there and cannot be read; see RepairStateStore.Load.</summary>
public sealed class RepairStateUnreadableException : InvalidOperationException
{
    public RepairStateUnreadableException(string reason)
        : base($"{RepairStateStore.FileName} 读不出来（{reason}），为了不丢失修复清单，这次不修复也不还原。" +
               "请关掉占用它的程序，或者把它恢复成可读的样子。")
    {
    }
}

public enum RepairFileState
{
    /// <summary>Still byte-for-byte what the repair wrote.</summary>
    Repaired,
    /// <summary>Back to the content the .bak holds; the repair has been undone.</summary>
    Restored,
    /// <summary>Neither -- something outside this tool replaced it, most likely a mod update.</summary>
    Replaced,
    /// <summary>The file is gone, so the mod was uninstalled or reinstalled from scratch.</summary>
    Missing,
    /// <summary>
    /// The name the backup belongs to no longer exists and nothing says where the file went. A
    /// repair renamed it and the record of that was lost, so which file on disk this backup
    /// belongs to is a question only the user can answer. Listed, never restored on its own.
    /// </summary>
    RenamedAway,
    /// <summary>
    /// The repair brought this file into being: nothing stood at the path before it ran, so there
    /// is no backup to put back and undoing it means deleting the file.
    /// </summary>
    Created,
    /// <summary>
    /// A repair rewrote this file and no backup of it is left -- the mod was reinstalled over, or
    /// the stale backups were cleared. It cannot be put back. Listed all the same: the window is
    /// built from the .bak files on disk, so a mod with none of them had no row at all and
    /// nothing said it had been changed.
    /// </summary>
    NoBackup,
    /// <summary>
    /// The file could not be read just now -- another program holds it open without sharing --
    /// so whether it is still what the repair wrote is unknown. Kept apart from Replaced because
    /// that one feeds "清理 {0} 条无法还原的记录", which sends the backup to the recycle bin: a file
    /// that is merely locked would lose its backup over a condition that passes on its own.
    /// </summary>
    Unreadable
}

/// <summary>Which kind of change one entry describes, and so how it is undone.</summary>
public enum RepairStepKind
{
    /// <summary>A number moved: Type, OldId and NewId say which.</summary>
    IdMoved,
    /// <summary>An object set was renamed: From and To are the set names.</summary>
    SetRenamed,
    /// <summary>A module name got a suffix: From is what the game showed before, To after.</summary>
    NameSuffixed,
    /// <summary>Lines were taken out of a table. Text holds what they said; putting them back needs the backup.</summary>
    LinesRemoved,
    /// <summary>
    /// Pictures were copied into a sprite set archive under another name: From is the picture
    /// they were copied from, To the names they were given. Putting them back needs the backup,
    /// which this repair always takes.
    /// </summary>
    PicturesAdded,
}

/// <summary>
/// One thing a repair did to one file, written down so it can be put back when the backup is gone
/// -- a backup can be reinstalled over, cleared, or never taken, and then this is all that is left.
///
/// The three positional members are the shape every repair_state.json written before this existed
/// carries, so they stay exactly where they are: an older entry reads back with Kind at its
/// default, which is what those entries were.
/// </summary>
public sealed record IdChange(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] DbIdType Type, int OldId, int NewId)
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RepairStepKind Kind { get; init; } = RepairStepKind.IdMoved;

    /// <summary>What it was called before: an object set name, or a module name as the game shows it.</summary>
    public string? From { get; init; }

    /// <summary>What it is called now.</summary>
    public string? To { get; init; }

    /// <summary>The lines taken out, word for word.</summary>
    public string? Text { get; init; }

    /// <summary>
    /// Which repair wrote this step. Every step one repair writes, on whichever files, carries the
    /// same number, so the files changed together are found from any one of them. Null on a step
    /// written before numbers existed: which other files that repair changed cannot
    /// be told, so such a step is never turned back by record. Older versions of DivaScanner skip
    /// the field when they read the file, and drop it when they write it back.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Repair { get; init; }
}

/// <summary>
/// One repaired file. Two fingerprints are kept because the useful question is three-way, not
/// two-way: "is this still ours", "has it been restored", "has something else replaced it".
/// </summary>
public sealed class RepairStateEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public string ModName { get; set; } = string.Empty;

    /// <summary>
    /// Where the file lives now, when the repair gave it a new name -- a module's preview archive
    /// follows the module number. <see cref="RelativePath"/> keeps the original name, which is
    /// where its .bak sits and where a restore puts it back. Null for a file edited in place.
    /// </summary>
    public string? RenamedTo { get; set; }

    /// <summary>Fingerprint of the content the .bak holds, i.e. the file before the first repair.</summary>
    public long BackupSize { get; set; }
    public string BackupHash { get; set; } = string.Empty;

    /// <summary>Fingerprint of what the last repair wrote. Size and time are the cheap check.</summary>
    public long RepairedSize { get; set; }
    public long RepairedMtimeTicks { get; set; }
    public string RepairedHash { get; set; } = string.Empty;

    public DateTime LastRepairUtc { get; set; }

    /// <summary>
    /// The last few contents this tool has written at this path, newest last. RepairedHash alone
    /// knows only the latest, so a file left holding an earlier repair of ours reads as replaced
    /// from outside. Kept short on purpose: repair_state.json already runs to most of a megabyte
    /// on a full library.
    /// </summary>
    public List<string> WrittenHashes { get; set; } = new();

    /// <summary>Every ID this file has had moved, oldest first.</summary>
    public List<IdChange> Changes { get; set; } = new();

    /// <summary>
    /// The repair brought this file into being: there was nothing at this path before it ran, and
    /// it is not the new name of a file that was renamed. Such a file has no backup, because
    /// there was nothing to back up, so restoring the mod means deleting it rather than writing
    /// something back over it. Without this the file stays behind after a restore and the mod is
    /// left holding a file its author never shipped.
    /// </summary>
    public bool CreatedByRepair { get; set; }

    /// <summary>
    /// Repairs (IdChange.Repair) that rewrote this file without writing down a step for it, found
    /// by comparing the mod folder before and after each repair. Such a file is not turned back by
    /// record: the change nobody wrote down would stay in it. Null where there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? UnrecordedIn { get; set; }
}

public sealed class RepairStateFile
{
    public const int CurrentSchemaVersion = 1;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public List<RepairStateEntry> Entries { get; set; } = new();

    /// <summary>The number the next repair is given; see IdChange.Repair.</summary>
    public int NextRepair { get; set; } = 1;

    /// <summary>
    /// Every ID this tool has ever handed out, by type name. An allocated ID is only visibly
    /// taken while the file holding it still parses -- a mod that later fails to read would
    /// make its number look free again, and the next repair would hand out the same one. The
    /// ledger does not depend on reading anything.
    /// </summary>
    public Dictionary<string, List<int>> AllocatedIds { get; set; } = new();

    public IReadOnlyCollection<int> Allocated(DbIdType type) =>
        AllocatedIds.TryGetValue(type.ToString(), out var ids) ? ids : Array.Empty<int>();

    public void RecordAllocated(DbIdType type, int id)
    {
        var key = type.ToString();
        if (!AllocatedIds.TryGetValue(key, out var ids))
            AllocatedIds[key] = ids = new List<int>();
        if (!ids.Contains(id)) ids.Add(id);
    }

    /// <summary>Give a number back once the repair that took it has been undone.</summary>
    public void ReleaseAllocated(DbIdType type, int id)
    {
        if (AllocatedIds.TryGetValue(type.ToString(), out var ids)) ids.Remove(id);
    }
}

/// <summary>
/// Reads and writes repair_state.json, which answers the one question repair_history.log
/// cannot: is the file on disk still the one we repaired? Without it a .bak taken before a
/// mod update looks exactly like a fresh one, and restoring it silently puts the previous
/// release's database back into the updated mod.
/// </summary>
public static class RepairStateStore
{
    public const string FileName = "repair_state.json";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string PathOf(string modsRoot) => Path.Combine(modsRoot, FileName);

    /// <summary>
    /// The record of every repair. No file yet is an empty record; a file that is there and cannot
    /// be read -- held open by another program, edited by hand into something that is not JSON,
    /// written by a build with another schema -- is not, and throws instead. Read as empty, the
    /// next repair or restore wrote that empty record over it and every repair before it was
    /// forgotten: renamed files lost track of their new names and IDs already handed out could be
    /// handed out again.
    /// </summary>
    /// <exception cref="RepairStateUnreadableException">The file is there and cannot be read.</exception>
    public static RepairStateFile Load(string modsRoot)
    {
        var path = PathOf(modsRoot);
        if (!File.Exists(path)) return new RepairStateFile();
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) { throw new RepairStateUnreadableException(ex.Message); }

        RepairStateFile? loaded;
        try { loaded = JsonSerializer.Deserialize<RepairStateFile>(text, Options); }
        catch (Exception ex) { throw new RepairStateUnreadableException(ex.Message); }
        if (loaded == null) throw new RepairStateUnreadableException("文件是空的");
        // A file from a future or unknown schema is left alone rather than half-read, and not
        // written over either: its fields may mean something else.
        if (loaded.SchemaVersion != RepairStateFile.CurrentSchemaVersion)
            throw new RepairStateUnreadableException(
                $"格式版本是 {loaded.SchemaVersion}，这个版本的 DivaScanner 只读得懂 {RepairStateFile.CurrentSchemaVersion}");
        return loaded;
    }

    public static void Save(string modsRoot, RepairStateFile state)
    {
        var path = PathOf(modsRoot);
        var temp = path + ".tmp";
        // Write aside and swap: a crash mid-write would otherwise leave the record of what we
        // repaired unreadable, which is exactly when it is needed.
        File.WriteAllText(temp, JsonSerializer.Serialize(state, Options));
        File.Move(temp, path, overwrite: true);
    }

    public static RepairStateEntry? Find(RepairStateFile state, string relativePath) =>
        state.Entries.FirstOrDefault(e =>
            string.Equals(e.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase));

    public static RepairStateEntry GetOrAdd(RepairStateFile state, string relativePath, string modName)
    {
        var found = Find(state, relativePath);
        if (found != null) return found;
        var added = new RepairStateEntry { RelativePath = relativePath, ModName = modName };
        state.Entries.Add(added);
        return added;
    }

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>Record what a repair just wrote, so the file can be recognised later.</summary>
    public static void RecordRepaired(RepairStateEntry entry, string fullPath)
    {
        var info = new FileInfo(fullPath);
        entry.RepairedSize = info.Length;
        entry.RepairedMtimeTicks = info.LastWriteTimeUtc.Ticks;
        entry.RepairedHash = HashFile(fullPath);
        entry.LastRepairUtc = DateTime.UtcNow;

        // Four is enough to cover a file repaired, put back and repaired again.
        entry.WrittenHashes.Remove(entry.RepairedHash);
        entry.WrittenHashes.Add(entry.RepairedHash);
        while (entry.WrittenHashes.Count > 4) entry.WrittenHashes.RemoveAt(0);
    }

    public static void RecordBackup(RepairStateEntry entry, string backupPath)
    {
        entry.BackupSize = new FileInfo(backupPath).Length;
        entry.BackupHash = HashFile(backupPath);
    }

    /// <summary>
    /// Compare the file on disk against both fingerprints. Size and modification time settle
    /// the common case without reading the file; the hash is only needed when they differ,
    /// which also covers a copy that preserved the timestamp.
    /// </summary>
    /// <param name="renamedTo">
    /// Where the file went, when the caller worked that out from somewhere this entry does not
    /// know about -- repair_history.log, for one. Without it a rename recorded only in the
    /// history reads as a file that is gone, which holds the whole mod back from being restored.
    /// </param>
    public static RepairFileState Classify(string modsRoot, RepairStateEntry entry, string? renamedTo = null)
    {
        var fullPath = Path.Combine(modsRoot, entry.RenamedTo ?? renamedTo ?? entry.RelativePath);
        if (!File.Exists(fullPath)) return RepairFileState.Missing;

        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length == entry.RepairedSize && info.LastWriteTimeUtc.Ticks == entry.RepairedMtimeTicks)
                return RepairFileState.Repaired;

            var hash = HashFile(fullPath);
            if (string.Equals(hash, entry.RepairedHash, StringComparison.OrdinalIgnoreCase))
                return RepairFileState.Repaired;
            if (string.Equals(hash, entry.BackupHash, StringComparison.OrdinalIgnoreCase))
                return RepairFileState.Restored;

            // An earlier repair of ours is still ours. Without this a file put back from an old
            // backup reads as replaced from outside, and EnsureBackup files the backup away and
            // starts a fresh baseline off work this tool did itself.
            foreach (var ours in entry.WrittenHashes)
                if (string.Equals(hash, ours, StringComparison.OrdinalIgnoreCase))
                    return RepairFileState.Repaired;

            return RepairFileState.Replaced;
        }
        catch
        {
            // A file we cannot read is one we cannot vouch for -- but not one to call stale and
            // throw the backup away for. A lock passes; a mod update does not.
            return RepairFileState.Unreadable;
        }
    }
}
