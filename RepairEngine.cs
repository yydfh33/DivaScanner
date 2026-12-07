using System.Text;
using System.Text.RegularExpressions;

namespace DivaScanner.WinForms;

/// <summary>
/// Mega Mix+ is running. Not a verdict on any one conflict or mod: every change after this one
/// would be refused for the same reason, so a batch should stop rather than list them all.
/// </summary>
public sealed class GameRunningException : InvalidOperationException
{
    public GameRunningException()
        : base("Mega Mix+ is running. Close the game first: it keeps the mod files open, and a change it " +
               "interrupts leaves a mod half-rewritten.")
    {
    }
}

/// <summary>One completed ID replacement, for reporting back to the user.</summary>
/// <param name="RunFirst">
/// When this number belonged to a run of the mod's own consecutive numbers, the run's first and
/// last number and where the run went. A repair moves the whole run -- the game lists these in
/// number order and leaving one behind splits the set apart -- so the summary says which numbers
/// went with the one that was ticked. Null when the number stood on its own.
/// </param>
public sealed record RepairRecord(
    string ModName,
    string RelativePath,
    DbIdType Type,
    int OldId,
    int NewId,
    string BackupPath,
    IReadOnlyList<string> AlsoRewritten,
    int? RunFirst = null,
    int? RunLast = null,
    int? RunNewFirst = null,
    int? RunNewLast = null);

public sealed class RepairEngine
{
    private readonly DbParser _parser = new();

    /// <summary>
    /// Where progress goes. A texture repair rewrites models inside archives, and which ones
    /// it touched is worth seeing at the time rather than only afterwards in the history file.
    /// </summary>
    public Action<string>? Log { get; set; }

    // Loaded once per mods folder and written back when a repair run finishes: a batch can
    // apply hundreds of repairs, and saving after each one would rewrite a growing file
    // hundreds of times.
    //
    // This engine is the one place that holds repair_state.json in memory and writes it. Every
    // write goes through State and SaveState -- the restore's bookkeeping included, which used to
    // load and save the file on its own, so the copy held here went stale and the next repair
    // wrote it back over the restore: the restored files' records returned and the IDs they had
    // freed were taken again. The file's size and time are kept as well, so a change made outside
    // this engine -- another copy of the tool, a hand edit -- is read afresh rather than written over.
    private RepairStateFile? _state;
    private string? _stateRoot;
    private bool _stateDirty;
    private (DateTime Written, long Length)? _stateStamp;

    private static (DateTime Written, long Length)? StampOf(string modsRoot)
    {
        var file = new FileInfo(RepairStateStore.PathOf(modsRoot));
        return file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
    }

    /// <exception cref="RepairStateUnreadableException">The file is there and cannot be read.</exception>
    private RepairStateFile State(string modsRoot)
    {
        var stamp = StampOf(modsRoot);
        var sameRoot = _state != null && string.Equals(_stateRoot, modsRoot, StringComparison.OrdinalIgnoreCase);
        if (sameRoot && stamp == _stateStamp) return _state!;
        if (sameRoot && _stateDirty)
            // Something else wrote the file while this engine had changes of its own still to
            // save. Either one would lose the other's, so neither is chosen silently.
            throw new InvalidOperationException(
                $"{RepairStateStore.FileName} 在这次修复进行中被别处改写了，为了不丢失任何一边的修复清单，" +
                "这次修复停在这里。请重新扫描后再试。");
        _state = RepairStateStore.Load(modsRoot);
        _stateRoot = modsRoot;
        _stateStamp = stamp;
        _stateDirty = false;
        return _state;
    }

    private void SaveState()
    {
        if (!_stateDirty || _state == null || _stateRoot == null) return;
        try
        {
            RepairStateStore.Save(_stateRoot, _state);
            _stateDirty = false;
            _stateStamp = StampOf(_stateRoot);
        }
        catch (Exception ex)
        {
            // The repair itself succeeded; losing the record only costs us the ability to tell
            // later whether the file is still ours, so it must not fail the repair.
            Log?.Invoke($"[REPAIR] 无法写入 {RepairStateStore.FileName}: {ex.Message}");
        }
    }

    /// <summary>
    /// Record what a step just wrote, so a later restore can still tell the file is the one this
    /// tool put there. A step that rewrites a file without this leaves the previous step's
    /// fingerprint in place, and the restore window then reads the file as replaced by a mod
    /// update and refuses to restore the whole mod.
    /// </summary>
    private void RecordWritten(string modsRoot, string fullPath, string modName)
    {
        var relative = Path.GetRelativePath(modsRoot, fullPath);
        try
        {
            RepairStateStore.RecordRepaired(
                RepairStateStore.GetOrAdd(State(modsRoot), relative, modName), fullPath);
            _stateDirty = true;
        }
        catch (Exception ex) { Log?.Invoke($"[REPAIR] 无法记录 {relative} 的指纹: {ex.Message}"); }
    }


    // ================= recognising what a repair wrote, instead of remembering it =================

    private readonly record struct Stamp(long Size, long Ticks);

    /// <summary>
    /// Files a repair puts beside the mod's own: backups, archived backups, the rollback copies
    /// a repair takes for itself, and the two halves of a restore in progress. None of them is
    /// part of what the mod ships, so none of them belongs in the comparison below.
    /// </summary>
    private static bool IsOurSpareFile(string path) =>
        path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".rollback", StringComparison.OrdinalIgnoreCase)
        || path.Contains(".restoring", StringComparison.OrdinalIgnoreCase)
        || ArchivedBackup.IsMatch(path);

    private static Dictionary<string, Stamp> StampFolder(string modDir)
    {
        var found = new Dictionary<string, Stamp>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(modDir)) return found;

        foreach (var file in Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories))
        {
            if (IsOurSpareFile(file)) continue;
            try
            {
                var info = new FileInfo(file);
                found[file] = new Stamp(info.Length, info.LastWriteTimeUtc.Ticks);
            }
            catch { /* a file we cannot read the size of is one the comparison has to skip */ }
        }
        return found;
    }

    /// <summary>
    /// Files turned back by their own record while this scope is open. They end with nothing left
    /// to undo, which is the point rather than an omission, so the check at the end lets them be.
    /// </summary>
    private readonly HashSet<string> _revertedHere = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, Dictionary<string, Stamp>> _beforeRepair =
        new(StringComparer.OrdinalIgnoreCase);
    private int _watchDepth;
    private string? _watchRoot;

    /// <summary>
    /// Files this run of repairs brought into being. A file the first step created looks to the
    /// second step exactly like one the author shipped, and the mark that says otherwise is only
    /// written when the batch ends -- so a .bak was taken of an intermediate state and the restore
    /// put that back instead of deleting the file, leaving behind a newly created
    /// mod_spr_db.bin.
    /// </summary>
    private readonly HashSet<string> _createdByThisRun = new(StringComparer.OrdinalIgnoreCase);

    private sealed class WatchScope : IDisposable
    {
        private readonly RepairEngine _engine;
        public WatchScope(RepairEngine engine) => _engine = engine;
        public void Dispose() => _engine.EndWatch();
    }

    /// <summary>
    /// Watch these mod folders for as long as one repair runs, and fingerprint whatever it wrote
    /// once the repair is over.
    ///
    /// Recording at each write site is how this was written, and every write site has forgotten
    /// it at least once: RemoveAccessory, TellModulesApart, RenameObjectSet, PointItemAtRenamedSet
    /// and ApplyItemRepair each rewrote a file and left the step before's fingerprint on it.
    /// One such file reads as replaced by a mod update, which holds the whole mod back from being
    /// restored, and nothing fails at the time it happens. Comparing the folder before and after
    /// cannot be forgotten by a step nobody has written yet, and it covers the files
    /// ObjectSetEditor and CostumeItemTable write on their own, which the caller only learns
    /// about from a return value.
    ///
    /// Premise: nothing but this repair writes into these folders while the scope is open. The
    /// tool refuses to run while the game holds the files; another program editing the same mod
    /// at the same moment would have its change recorded as ours, and a later restore would
    /// write over it.
    ///
    /// Scopes nest. An inner one adds any folder the outer did not name -- stamped as it is
    /// entered, which is still before anything writes to it -- and only the outermost settles.
    /// </summary>
    private IDisposable Watching(string modsRoot, params string[] mods)
    {
        _watchRoot = modsRoot;
        foreach (var mod in mods)
        {
            if (string.IsNullOrEmpty(mod)) continue;
            var dir = Path.Combine(modsRoot, mod);
            if (!_beforeRepair.ContainsKey(dir)) _beforeRepair[dir] = StampFolder(dir);
            StampForThisRepair(modsRoot, mod);
        }
        _watchDepth++;
        return new WatchScope(this);
    }

    // ================= one repair, one number =================

    private int _repairDepth;
    private int? _repairNo;
    private string? _repairRoot;
    private readonly Dictionary<string, Dictionary<string, Stamp>> _beforeThisRepair =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _steppedThisRepair = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rolledBackThisRepair = new(StringComparer.OrdinalIgnoreCase);

    private sealed class RepairScope : IDisposable
    {
        private readonly RepairEngine _engine;
        private readonly IDisposable _watch;
        public RepairScope(RepairEngine engine, IDisposable watch) { _engine = engine; _watch = watch; }
        public void Dispose()
        {
            try { _engine.EndRepair(); }
            finally { _watch.Dispose(); }
        }
    }

    /// <summary>
    /// One repair: one change, which may span several files, and one number (IdChange.Repair) on
    /// every step it records. Which files were changed together is read from that number. It used
    /// to be guessed from the steps -- the same ID move on another file of the mod meant a change
    /// of several files -- and the guess was taught kind by kind: every kind it had not been
    /// taught, an object set rename among them, was taken for a change of one file and offered
    /// to 按修复记录还原这一个文件.
    ///
    /// Nested scopes belong to the outermost: a rename that moves an object set ID inside it is
    /// still one change. A batch opens one per request, so each conflict is a repair of its own.
    ///
    /// When the repair ends, its mod folders are compared with how they stood when it began. A
    /// file it rewrote without a step of this number is marked (RepairStateEntry.UnrecordedIn)
    /// and logged: a write site that forgets its step cannot leave a file that 按修复记录还原
    /// would turn back only in part. Premise, the same as Watching's: nothing else writes into
    /// these folders while the repair runs.
    /// </summary>
    private IDisposable OneRepair(string modsRoot, params string[] mods)
    {
        var watch = Watching(modsRoot, mods);
        if (_repairDepth++ == 0)
        {
            var state = State(modsRoot);
            _repairNo = state.NextRepair++;
            _stateDirty = true;
            _repairRoot = modsRoot;
        }
        foreach (var mod in mods) StampForThisRepair(modsRoot, mod);
        return new RepairScope(this, watch);
    }

    /// <summary>
    /// A mod folder as it stands before the running repair writes to it. Mods a repair reaches on
    /// its own -- the copies it moves with the entry -- are stamped by Watching as they are reached.
    /// </summary>
    private void StampForThisRepair(string modsRoot, string mod)
    {
        if (_repairDepth == 0 || string.IsNullOrEmpty(mod)) return;
        var dir = Path.Combine(modsRoot, mod);
        if (!_beforeThisRepair.ContainsKey(dir)) _beforeThisRepair[dir] = StampFolder(dir);
    }

    /// <summary>
    /// The one place a step goes into repair_state.json. It carries the number of the repair that
    /// is running, and there has to be one: a step without it could not be found together with
    /// the other files its repair changed.
    /// </summary>
    private void AddStep(RepairStateEntry entry, IdChange step)
    {
        if (_repairNo is not { } number)
            throw new InvalidOperationException(
                $"'{entry.RelativePath}' 的修复步骤（{step.Kind}）不在任何一次修复之内，没有记下。");
        entry.Changes.Add(step with { Repair = number });
        _steppedThisRepair.Add(entry.RelativePath);
        _stateDirty = true;
    }

    private void EndRepair()
    {
        if (--_repairDepth > 0) return;
        _repairDepth = 0;
        var number = _repairNo;
        var modsRoot = _repairRoot;
        var folders = _beforeThisRepair.ToList();
        var stepped = _steppedThisRepair.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rolledBack = _rolledBackThisRepair.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _repairNo = null;
        _repairRoot = null;
        _beforeThisRepair.Clear();
        _steppedThisRepair.Clear();
        _rolledBackThisRepair.Clear();
        if (modsRoot == null || number is not { } n) return;

        var state = State(modsRoot);
        // A file under a name a repair renamed something to is that rename's other half; its
        // step is on the entry that owns the rename.
        var renamedTo = new Dictionary<string, RepairStateEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var owning in state.Entries.Where(e => e.RenamedTo != null))
            renamedTo[Path.Combine(modsRoot, owning.RenamedTo!)] = owning;

        foreach (var (dir, before) in folders)
        {
            var modName = Path.GetFileName(dir);
            foreach (var (file, now) in StampFolder(dir))
            {
                if (before.TryGetValue(file, out var was) && was == now) continue;
                // Put back from its copy after a step failed: what it holds is what it held.
                if (rolledBack.Contains(file)) continue;
                var owner = renamedTo.TryGetValue(file, out var o) ? o : null;
                var relative = Path.GetRelativePath(modsRoot, file);
                if (stepped.Contains(owner?.RelativePath ?? relative)) continue;

                var entry = owner ?? RepairStateStore.GetOrAdd(state, relative, modName);
                entry.UnrecordedIn ??= new List<int>();
                if (!entry.UnrecordedIn.Contains(n)) entry.UnrecordedIn.Add(n);
                _stateDirty = true;
                Log?.Invoke($"[REPAIR] {relative} 被第 {n} 次修复改写，但修复清单里没有记下改了什么，这个文件不能按修复记录还原");
                Note(modsRoot, $"Type=NoStepRecorded | Mod={modName} | File={relative} | Repair={n} | Status=OK");
            }
        }
    }

    /// <summary>
    /// Hold one watch open across a run of repairs. Each repair would otherwise read its mod
    /// folder twice and rewrite repair_state.json once, which for a batch of several hundred is
    /// hundreds of rewrites of a file that grows with every one of them. Mods a repair turns out
    /// to touch on its own -- the copies it moves with the entry -- add themselves as they are
    /// reached, which is still before anything writes to them.
    /// </summary>
    public IDisposable WatchingBatch(string modsRoot, IEnumerable<string> mods) =>
        Watching(modsRoot, mods.Where(m => !string.IsNullOrEmpty(m))
                               .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

    private void EndWatch()
    {
        if (--_watchDepth > 0) return;
        _watchDepth = 0;

        var modsRoot = _watchRoot;
        var folders = _beforeRepair.ToList();
        _watchRoot = null;
        _beforeRepair.Clear();
        _createdByThisRun.Clear();
        if (modsRoot == null) return;

        var state = State(modsRoot);

        // A file that appeared under a name some entry was renamed to is that rename's other
        // half, not a file the repair invented: the restore puts the old name back and deletes
        // this one, which it already knows how to do. Its fingerprint belongs on the entry that
        // owns the rename -- a second entry under the new name is one the restore never looks
        // at, and Classify reads the owner's fingerprint through RenamedTo anyway.
        var renamedTo = new Dictionary<string, RepairStateEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var owning in state.Entries.Where(e => e.RenamedTo != null))
            renamedTo[Path.Combine(modsRoot, owning.RenamedTo!)] = owning;

        foreach (var (dir, before) in folders)
        {
            var modName = Path.GetFileName(dir);
            var touched = new List<string>();
            foreach (var (file, now) in StampFolder(dir))
            {
                var isNew = !before.TryGetValue(file, out var was);
                if (!isNew && was == now) continue;

                if (renamedTo.TryGetValue(file, out var owner))
                {
                    try { RepairStateStore.RecordRepaired(owner, file); _stateDirty = true; }
                    catch (Exception ex)
                    {
                        Log?.Invoke($"[REPAIR] 无法记录 {Path.GetRelativePath(modsRoot, file)} 的指纹: {ex.Message}");
                    }
                    continue;
                }

                RecordWritten(modsRoot, file, modName);
                touched.Add(Path.GetRelativePath(modsRoot, file));
                if (isNew)
                {
                    RepairStateStore.GetOrAdd(state, Path.GetRelativePath(modsRoot, file), modName)
                                    .CreatedByRepair = true;
                }
            }

            // FindBackups only offers back the files repair_history.log names, because a mods
            // folder collects .bak files from other tools and restoring one of those would
            // overwrite a file no repair ever touched. A step that writes several files and logs
            // only its main one leaves the rest out of that list: their backups are never
            // offered, the files are never put back, and the .bak stays in the mod folder.
            // RemoveAccessory did exactly that with mod_str_array.toml. Naming them here covers
            // the steps that forget, the same way the fingerprints above do.
            if (touched.Count > 0)
                Note(modsRoot, $"Type=RepairTouched | Mod={modName} | Status=OK" +
                               $" | AlsoRewrote={string.Join(";", touched)}");

            // Every file a repair rewrites has to carry its own way back, or the only way to undo
            // it is the backup -- and a backup can be reinstalled over, cleared, or never taken.
            // Nothing in the type system can require this of a repair nobody has written yet, so
            // it is asked of the folder afterwards, the same way the fingerprints are.
            foreach (var relative in touched)
            {
                if (_revertedHere.Contains(relative)) continue;
                if (RepairStateStore.Find(state, relative) is { Changes.Count: > 0 }) continue;
                Log?.Invoke($"[REPAIR] {relative} 被改写，但没有记下怎么还原");
                Note(modsRoot, $"Type=NoUndoRecorded | Mod={modName} | File={relative} | Status=OK");
            }

            // A file that went away and left no rename record cannot be put back by the restore,
            // because the restore works from the backups beside the files that are still there.
            foreach (var file in before.Keys)
            {
                if (File.Exists(file)) continue;
                var relative = Path.GetRelativePath(modsRoot, file);
                if (_revertedHere.Contains(relative)) continue;
                if (RepairStateStore.Find(state, relative)?.RenamedTo != null) continue;
                Log?.Invoke($"[REPAIR] {relative} 在修复后已不存在，且没有改名记录，还原无法撤销这一步");
                Note(modsRoot, $"Type=VanishedUnrecorded | Mod={modName}" +
                               $" | File={relative} | Status=NoRenameRecorded");
            }
        }

        _stateDirty = true;
        SaveState();
        _revertedHere.Clear();
    }

    private static List<int> IdList(InventoryEntry entry, DbIdType type)
    {
        return type switch
        {
            DbIdType.ObjectSet => entry.Ids.ObjectSetIds,
            DbIdType.Texture => entry.Ids.TextureIds,
            DbIdType.Sprite => entry.Ids.SpriteIds,
            DbIdType.SpriteImage => entry.Ids.SpriteImageIds,
            _ => new List<int>()
        };
    }

    /// <summary>
    /// Pick an ID nothing else is using. Everything readable counts as used, plus the base
    /// game, plus every ID this tool has handed out before -- the last of which is the only
    /// part that survives a file becoming unreadable.
    ///
    /// Where it lands continues the mod's own numbering: the lowest free number just past
    /// the block the mod already uses, so the result reads like the author's own and the same
    /// situation always gives the same number.
    /// </summary>
    public int FindFreeId(IEnumerable<InventoryEntry> entries, DbIdType type,
        Dictionary<DbIdType, HashSet<int>>? baseGameIds = null,
        IEnumerable<int>? alreadyHandedOut = null,
        string modName = "", int movingId = 0)
    {
        var used = new HashSet<int>();
        var mine = new List<int>();
        var prefix = modName + Path.DirectorySeparatorChar;

        foreach (var entry in entries)
        {
            var ids = IdList(entry, type);
            foreach (var id in ids)
                used.Add(id);

            if (modName.Length > 0 && entry.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                mine.AddRange(ids);
        }

        // Include base game IDs if provided to avoid conflicts with vanilla data
        if (baseGameIds != null && baseGameIds.TryGetValue(type, out var baseIds))
        {
            foreach (var id in baseIds)
                used.Add(id);
        }

        // What the game is already handling, before our own past allocations are added: a
        // number bigger than anything that exists is a magnitude nothing has been tested
        // against, and the game fails fast on bounds checks. Textures in this collection stop
        // at about 654 million; handing out 1.9 billion put 39% of repairs past everything
        // the game had ever loaded.
        long observedMax = used.Count == 0 ? 0 : used.Max();

        if (alreadyHandedOut != null)
            foreach (var id in alreadyHandedOut)
                used.Add(id);

        // Continue the mod's own numbering. A mod numbers its assets in a block -- Butterfly
        // BloomS runs 62351 to 62958 -- so the first free number above that block reads like the
        // author's own, and the game is already loading numbers of that size. Nothing is hashed:
        // the next repair in the same mod takes the number after, because the ledger holds this
        // one by then. The previous version drew from everything up to 60 million, which is how
        // a texture numbered 9978600 came back as 41137940.
        long limit = type == DbIdType.ObjectSet ? ObjectSetCeiling : int.MaxValue;
        return FirstFreeBeside(mine, used, limit, observedMax)
            ?? throw new InvalidOperationException($"'{modName}' 已没有可用的 {type} ID。");
    }

    /// <summary>
    /// The first number past the mod's own block that nothing uses; below the block when there is
    /// no room above; past everything that exists when the mod has no numbers of its own.
    /// </summary>
    private static int? FirstFreeBeside(IReadOnlyCollection<int> mine, HashSet<int> used, long limit, long observedMax)
    {
        if (mine.Count > 0)
        {
            for (long candidate = (long)mine.Max() + 1; candidate <= limit; candidate++)
                if (!used.Contains((int)candidate)) return (int)candidate;

            // No room above the block -- object sets stop at 65535 -- so continue below it.
            for (long candidate = (long)mine.Min() - 1; candidate >= 1; candidate--)
                if (!used.Contains((int)candidate)) return (int)candidate;
        }
        else
        {
            for (long candidate = observedMax + 1; candidate <= limit; candidate++)
                if (!used.Contains((int)candidate)) return (int)candidate;
        }
        return null;
    }

    /// <summary>
    /// The longest run of consecutive numbers in <paramref name="mine"/> that contains
    /// <paramref name="id"/>, in order. A mod numbers a set of accessories 680 to 687 and the game
    /// lists them in number order, so moving some of them and leaving the rest splits the set apart
    /// in the list.
    /// </summary>
    private static List<int> ConsecutiveRun(IReadOnlyCollection<int> mine, int id)
    {
        var present = new HashSet<int>(mine);
        if (!present.Contains(id)) return new List<int> { id };
        var first = id;
        while (present.Contains(first - 1)) first--;
        var last = id;
        while (present.Contains(last + 1)) last++;
        var run = new List<int>();
        for (var n = first; n <= last; n++) run.Add(n);
        return run;
    }

    /// <summary>
    /// The first number starting a run of <paramref name="length"/> free ones, looked for the same
    /// way <see cref="FirstFreeBeside"/> looks for a single one: above the mod's own block first,
    /// then below it. Null when no run that long is free, and the caller then moves the numbers
    /// one at a time and says so.
    /// </summary>
    private static int? FirstFreeBlockBeside(IReadOnlyCollection<int> mine, HashSet<int> used,
                                             long limit, long observedMax, int length)
    {
        bool Free(long start)
        {
            for (long n = start; n < start + length; n++)
                if (n < 1 || n > limit || used.Contains((int)n)) return false;
            return true;
        }
        if (mine.Count > 0)
        {
            for (long candidate = (long)mine.Max() + 1; candidate + length - 1 <= limit; candidate++)
                if (Free(candidate)) return (int)candidate;
            for (long candidate = (long)mine.Min() - length; candidate >= 1; candidate--)
                if (Free(candidate)) return (int)candidate;
        }
        else
        {
            for (long candidate = observedMax + 1; candidate + length - 1 <= limit; candidate++)
                if (Free(candidate)) return (int)candidate;
        }
        return null;
    }

    /// <summary>The largest ID an object database can store; the writer refuses past this.</summary>
    private const int ObjectSetCeiling = 65535;

    /// <summary>
    /// Which kind of database a file holds, by name. A file that failed to parse has no
    /// recorded kind -- that is what failing means -- so the name is all there is to go on.
    /// </summary>
    private static bool FileNameMatchesType(string relativePath, DbIdType type)
    {
        var name = Path.GetFileName(relativePath).ToLowerInvariant();
        return type switch
        {
            DbIdType.ObjectSet => name.Contains("obj_db"),
            DbIdType.Texture => name.Contains("tex_db"),
            DbIdType.Sprite or DbIdType.SpriteImage => name.Contains("spr_db"),
            _ when IdTypes.IsCostumeItem(type) => name.Contains("chritm_prop"),
            _ => false
        };
    }

    /// <summary>
    /// Move one of two mods that hold the same thing far enough apart that the game shows both.
    ///
    /// Renumbering alone is not enough. Mod A and Mod A - Variant may ship
    /// the same paths where some differ: give one mod new item numbers and the
    /// two still fight over the shared rom\objset\<set>.farc, so whichever the loader reaches first
    /// decides what the other one's outfit looks like. The model archive is named for the object
    /// set the item points at, so the set has to be renamed and the archive moved with it.
    ///
    /// Everything goes through the ordinary repair: each file is backed up, written to
    /// repair_history.log, and can be put back by the restore window.
    /// </summary>
    public string MakeCoexist(string modsRoot, ModRelation relation, string modToMove, ScanResult scan,
                              IReadOnlySet<string> protectedAgreed)
    {
        State(modsRoot);
        using var watch = Watching(modsRoot, modToMove);

        var other = string.Equals(modToMove, relation.ModA, StringComparison.OrdinalIgnoreCase)
            ? relation.ModB : relation.ModA;

        // Each mod has to be a claim of its own. Where the two hold the same entry over the same
        // files the scan folds them into one, and moving that one moves both together -- which is
        // not two outfits, it is the same outfit at a new number.
        bool Holds(ConflictItem conflict, string mod) =>
            conflict.Parties.Any(p => string.Equals(p.ModName, mod, StringComparison.OrdinalIgnoreCase));

        // Numbers move before names: what an item is called follows the number it was given.
        var shared = scan.Conflicts
            .Where(c => IdTypes.IsRepairable(c.Type) && Holds(c, modToMove) && Holds(c, other))
            .OrderBy(c => IdTypes.IsCostumeItem(c.Type) ? 1 : 0)
            .ToList();

        // Asked before any ID moves. Moving an Item's ID is only half of keeping both: its model
        // has to be renamed too, or the two mods go on fighting over one model archive. When the
        // rename cannot be done, nothing is done -- it used to be found out after the Item IDs had
        // already moved, and the pair was left half changed with the repair reporting success.
        if (shared.Any(c => IdTypes.IsCostumeItem(c.Type)) && ModelsCannotBeRenamed(modsRoot, modToMove) is { } why)
            throw new InvalidOperationException($"两个都保留没有执行，没有改动任何文件：{why}");

        var moved = new List<(DbIdType Type, int OldId, int NewId)>();
        var failed = new List<string>();
        foreach (var conflict in shared)
        {
            var party = conflict.Parties.FirstOrDefault(p =>
                string.Equals(p.ModName, modToMove, StringComparison.OrdinalIgnoreCase));
            if (party == null) continue;
            try
            {
                var record = Repair(modsRoot, conflict, party, scan.Inventory, scan.AllObjectSetNames,
                                    protectedAgreed);
                moved.Add((conflict.Type, conflict.Id, record.NewId));
            }
            catch (Exception ex)
            {
                failed.Add($"{IdTypes.Label(conflict.Type)} {conflict.Id}: {ex.Message}");
            }
        }

        var renamed = MoveModelsWithTheirItems(modsRoot, modToMove, other,
            moved.Where(m => IdTypes.IsCostumeItem(m.Type)).ToList(), scan.Inventory, failed);
        // Repair() saves after each number it moves; everything the renames record afterwards
        // lives only in memory, so without this those entries never reach repair_state.json.
        SaveState();

        var report = new List<string>
        {
            $"{modToMove}：{moved.Count} 个 ID 已更换为未占用的 ID，{renamed.Count} 个模型文件一并重命名。"
        };
        foreach (var m in moved.Take(12)) report.Add($"    {IdTypes.Label(m.Type)} {m.OldId} → {m.NewId}");
        if (moved.Count > 12) report.Add($"    …还有 {moved.Count - 12} 个");
        foreach (var r in renamed) report.Add($"    {r}");
        if (failed.Count > 0)
        {
            report.Add("");
            report.Add($"{failed.Count} 处未能修改：");
            foreach (var f in failed.Take(8)) report.Add($"    {f}");
        }
        // Both sides load now, so both appear in the game's module list -- under the same name.
        // What tells them apart has to be typed rather than guessed at: see TellModulesApart.
        var alike = SharedModuleNames(modsRoot, modToMove, other).Count;
        if (alike > 0)
        {
            report.Add("");
            report.Add($"两个 mod 现已都能加载，但游戏的 Module 列表中有 {alike} 个名称两侧相同，无法区分来源。");
            report.Add("可在核实窗口使用「在游戏中区分」为每一侧追加后缀。");
        }

        report.Add("");
        report.Add("所有文件均有备份，可在「还原备份」中撤销。完成后请在游戏中确认两个 mod 都显示正常。");
        return string.Join(Environment.NewLine, report);
    }

    // ================= telling two mods' modules apart in game =================

    /// <summary>
    /// One display name a mod gives a module, as mod_str_array.toml spells it. <c>Language</c> is
    /// the two-letter prefix on the key (en, cn, ja …) or empty where the key carries none.
    /// </summary>
    public sealed record InGameModuleName(string File, string Line, string Prefix, string Suffix,
                                          string Language, int Id, string Name);

    // The trailing \r is part of the line in a CRLF file, and Multiline's $ stops before the
    // \n, not before the \r -- so without it here every line of a Windows-written table went
    // unmatched, and the rule quietly did nothing on the real mods folder.
    private static readonly Regex StrArrayModuleName =
        new(@"^([ \t]*(?:([a-z]{2})\.)?module\.(\d+)[ \t]*=[ \t]*"")(.*?)(""[ \t]*\r?)$",
            RegexOptions.Multiline);

    /// <summary>Every module name this mod publishes, read from its own string tables.</summary>
    public static List<InGameModuleName> ModuleNames(string modsRoot, string mod)
    {
        var found = new List<InGameModuleName>();
        var modDir = Path.Combine(modsRoot, mod);
        if (!Directory.Exists(modDir)) return found;

        foreach (var file in ModFileCopies.Find(modDir, "lang2", "*str_array*.toml"))
        {
            if (file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) continue;
            string text;
            try { text = File.ReadAllText(file, Encoding.UTF8).TrimStart('\uFEFF'); }
            catch { continue; }

            foreach (Match m in StrArrayModuleName.Matches(text))
                found.Add(new InGameModuleName(file, m.Value, m.Groups[1].Value, m.Groups[5].Value,
                                               m.Groups[2].Value, int.Parse(m.Groups[3].Value),
                                               m.Groups[4].Value));
        }
        return found;
    }

    /// <summary>Module names both mods publish word for word -- what the game shows twice over.</summary>
    public static List<string> SharedModuleNames(string modsRoot, string modA, string modB)
    {
        var b = ModuleNames(modsRoot, modB).Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ModuleNames(modsRoot, modA).Select(n => n.Name)
            .Where(b.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The lines one mod would have renamed, so a dialog can show them before anything is written.</summary>
    public static List<InGameModuleName> SharedModuleLines(string modsRoot, string mod, string other)
    {
        var shared = SharedModuleNames(modsRoot, mod, other).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ModuleNames(modsRoot, mod).Where(n => shared.Contains(n.Name)).ToList();
    }

    /// <summary>
    /// Put a suffix on the module names two mods publish alike, so the game's module list says
    /// which is which.
    ///
    /// Moving one mod off the other's numbers makes both load, which is what coexisting means --
    /// and then the list shows two entries called "Mod A" with nothing to say which
    /// came from which mod, or which of the two is misbehaving.
    ///
    /// A suffix rather than a new name, because the name is the author's and the translations are
    /// too: a multi-language module pack can give one module eight of them, and writing a mod folder's name over
    /// them all would throw seven away. The suffixes come from the caller, per mod and per
    /// language, because a mod folder's name is not always anything to do with the mod -- only
    /// the user can say what tells the two apart.
    ///
    /// <paramref name="suffixes"/> is keyed by mod, then by language ("" for a key with no
    /// language prefix). A mod with an empty suffix for a language is left alone there. A language
    /// with no entry falls back to the one under "", so a single suffix can cover every language.
    ///
    /// Only module names are touched. An accessory called "Mod A Hair" would stop
    /// saying what it is.
    /// </summary>
    public string TellModulesApart(string modsRoot, string modA, string modB,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> suffixes)
    {
        using var watch = Watching(modsRoot, modA, modB);

        var shared = SharedModuleNames(modsRoot, modA, modB).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (shared.Count == 0)
            return $"{modA} 与 {modB} 的 Module 名称不存在重复，未作修改。";

        string SuffixFor(string mod, string language)
        {
            if (!suffixes.TryGetValue(mod, out var byLanguage)) return "";
            if (byLanguage.TryGetValue(language, out var exact)) return exact;
            return byLanguage.TryGetValue("", out var fallback) ? fallback : "";
        }

        var report = new List<string>();
        var changed = 0;
        foreach (var mod in new[] { modA, modB })
        {
            foreach (var group in ModuleNames(modsRoot, mod)
                         .Where(n => shared.Contains(n.Name))
                         .GroupBy(n => n.File, StringComparer.OrdinalIgnoreCase))
            {
                var text = File.ReadAllText(group.Key, Encoding.UTF8).TrimStart('\uFEFF');
                var before = text;
                var touched = new List<(InGameModuleName Name, string Became)>();
                // Each file's suffixes are a change of their own: one file is put back without the other.
                using var one = OneRepair(modsRoot, mod);
                foreach (var name in group)
                {
                    // Used exactly as typed. A leading space is the difference between
                    // "Animal (old)" and "Animal(old)", and the dialog shows the result, so
                    // trimming it here would silently undo what the user could see themselves.
                    var suffix = SuffixFor(mod, name.Language);
                    if (string.IsNullOrWhiteSpace(suffix)) continue;
                    var became = name.Name + suffix;
                    text = text.Replace(name.Line, name.Prefix + became + name.Suffix);
                    touched.Add((name, became));
                }
                if (text == before) continue;

                EnsureBackup(modsRoot, group.Key, mod);
                File.WriteAllText(group.Key, text, new UTF8Encoding(false));
                RecordWritten(modsRoot, group.Key, mod);

                var relative = Path.GetRelativePath(modsRoot, group.Key);
                foreach (var (name, became) in touched)
                {
                    changed++;
                    var where = name.Language.Length > 0 ? $"{name.Language}." : "";
                    report.Add($"    {mod}：{where}module {name.Id}「{name.Name}」→「{became}」");

                    AddStep(RepairStateStore.GetOrAdd(State(modsRoot), relative, mod),
                        new IdChange(DbIdType.Module, name.Id, name.Id)
                        {
                            Kind = RepairStepKind.NameSuffixed, From = name.Name, To = became
                        });
                    _stateDirty = true;
                    File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
                    {
                        $"UTC={DateTime.UtcNow:O} | Type=ModuleName | OldId={name.Id} | NewId={name.Id} | " +
                        $"Mod={mod} | File={relative} | Status=OK | Was={name.Name}"
                    });
                }
            }
        }

        if (changed == 0) return "两侧后缀均为空，未作修改。";
        SaveState();
        report.Insert(0, $"已为 {changed} 条 Module 名称追加后缀：");
        report.Add("");
        report.Add("原文件已备份，可在「还原备份」中撤销。");
        return string.Join(Environment.NewLine, report);
    }

    /// <summary>
    /// An item's model lives in an archive named for the object set the item points at:
    /// item 4003 says objset.0=MIKITM4003 and the object database says that set is
    /// rom\objset\mikitm4003.farc. Once the item has a new number, the set is renamed to match and
    /// the archive moves with it, so the mod no longer ships a file at a path another mod claims.
    ///
    /// This is the one part of a repair the game itself has to confirm: the tool checks that the
    /// database, the item table and the file on disk all name the same thing afterwards, but
    /// whether the outfit then draws correctly can only be seen in the game.
    /// </summary>
    private List<string> MoveModelsWithTheirItems(string modsRoot, string modName, string otherMod,
        List<(DbIdType Type, int OldId, int NewId)> items, InventoryFile inventory, List<string> failed)
    {
        var done = new List<string>();
        if (items.Count == 0) return done;

        var modDir = Path.Combine(modsRoot, modName);
        // Found the way every rename finds its files. This used to name rom\mod_chritm_prop.farc and
        // rom\objset\mod_obj_db.bin outright and return without a word when either was elsewhere,
        // after the item IDs had already moved: the two mods went on fighting over one model
        // archive, and the repair reported success.
        // MakeCoexist asked ModelsCannotBeRenamed before moving any ID, so this is not expected to
        // fail; it is asked again rather than assumed.
        if (ModelsCannotBeRenamed(modsRoot, modName) is { } why)
        {
            failed.Add(why);
            return done;
        }
        var archive = ModFileCopies.Find(modDir, "", "mod_chritm_prop.farc")[0];
        var objDbPath = ModFileCopies.Find(modDir, "objset", "mod_obj_db.bin")[0];

        foreach (var (type, oldNo, newNo) in items)
        {
            try
            {
                // The item now carries its new number, so it is found by that; what it points at
                // still carries the old one.
                var item = CostumeItemTable.Read(archive)
                    .FirstOrDefault(i => i.Type == type && i.No == newNo);
                if (item == null) continue;

                var sets = CostumeItemTable.ObjectSetsOf(item.Definition)
                    .Where(name => name.Contains(oldNo.ToString(), StringComparison.Ordinal)).ToList();
                if (sets.Count == 0) continue;

                foreach (var oldSet in sets)
                {
                    var newSet = ReplaceLast(oldSet, oldNo.ToString(), newNo.ToString());
                    if (newSet == oldSet) continue;
                    // The rename and the item lines pointed at it afterwards are one change.
                    using var one = OneRepair(modsRoot, modName);
                    if (!RenameObjectSet(modsRoot, modName, otherMod, objDbPath, oldSet, newSet, inventory, done))
                        continue;
                    if (PointItemAtRenamedSet(modsRoot, modName, archive, type, oldSet, newSet) == 0)
                        Log?.Invoke($"[COEXIST] {modName}: itm_tbl 中没有指向 {oldSet} 的行");
                }
            }
            catch (Exception ex)
            {
                failed.Add($"{IdTypes.Label(type)} {oldNo} 的模型文件：{ex.Message}");
            }
        }
        return done;
    }

    /// <summary>
    /// Why the models of this mod's Items cannot be renamed, or null when they can. RenameObjectSet
    /// renames a set in one mod_obj_db.bin and moves the archive beside it; a mod with several
    /// copies the game can read would need every copy done, which it does not do, and a mod with
    /// none has nothing to rename in. Neither is guessed at.
    /// </summary>
    internal static string? ModelsCannotBeRenamed(string modsRoot, string modName)
    {
        var modDir = Path.Combine(modsRoot, modName);
        var archives = ModFileCopies.Find(modDir, "", "mod_chritm_prop.farc").Count;
        var objDbs = ModFileCopies.Find(modDir, "objset", "mod_obj_db.bin").Count;
        if (archives == 1 && objDbs == 1) return null;
        return $"{modName} 有 {archives} 份 mod_chritm_prop.farc、{objDbs} 份 mod_obj_db.bin，" +
               "DivaScanner 只会在两者各有一份时给模型文件改名；只更换 Item 的 ID 而不给模型改名，" +
               "两个 mod 的模型仍会争同一个路径。";
    }

    private static string ReplaceLast(string text, string find, string replace)
    {
        var at = text.LastIndexOf(find, StringComparison.Ordinal);
        return at < 0 ? text : text[..at] + replace + text[(at + find.Length)..];
    }

    /// <summary>
    /// Rename an object set in mod_obj_db.bin and move the archive, its texture file and its
    /// object file to match. The names inside the archive carry the same stem, so they are
    /// rewritten as it is repacked. Returns whether the set was renamed.
    ///
    /// Two things this does not do, both learned from the pair it was written for:
    ///
    /// When the other mod ships this very archive byte for byte, the two are one model, not two.
    /// Giving this side a copy under a new name buys nothing and costs a number, so the set is
    /// left alone and both keep pointing at it. Mod A and its variant
    /// differ only in the body; their hair and eyes are the same file, renamed for nothing.
    ///
    /// And a set that is renamed is a new set, so it takes a free object set number when the old
    /// one is still held elsewhere. Without that, renaming turned one shared entry -- which the
    /// scan folds away precisely because both sides are identical -- into two entries under one
    /// number, which is a clash that did not exist before the repair.
    /// </summary>
    public bool RenameObjectSet(string modsRoot, string modName, string? otherMod, string objDbPath,
        string oldSet, string newSet, InventoryFile inventory, List<string> done)
    {
        // Public, and called on its own as well as from MoveModelsWithTheirItems and
        // RenameContestedSet. Inside one of those it is part of their repair, since the scope
        // belongs to the outermost; on its own it is a repair of its own.
        using var one = OneRepair(modsRoot, modName);

        var originalBytes = File.ReadAllBytes(objDbPath);
        var classic = ClassicObjectDatabase.TryRead(originalBytes);
        MikuMikuLibrary.Databases.ObjectDatabase? mmlDb = null;
        MikuMikuLibrary.Databases.ObjectSetInfo? mmlSet = null;
        uint setId;
        string archiveFileName;

        if (classic != null)
        {
            var classicSet = classic.Sets.FirstOrDefault(o => o.Name.Equals(oldSet, StringComparison.OrdinalIgnoreCase));
            if (classicSet == null) return false;
            if (classic.Sets.Any(o => o.Name.Equals(newSet, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"{modName} 中已存在名为 {newSet} 的 object set。");
            setId = classicSet.Id;
            archiveFileName = classicSet.ArchiveFileName;
        }
        else
        {
            mmlDb = MikuMikuLibrary.IO.BinaryFile.Load<MikuMikuLibrary.Databases.ObjectDatabase>(objDbPath);
            mmlSet = mmlDb.ObjectSets.FirstOrDefault(o => o.Name.Equals(oldSet, StringComparison.OrdinalIgnoreCase));
            if (mmlSet == null) return false;
            if (mmlDb.ObjectSets.Any(o => o.Name.Equals(newSet, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"{modName} 中已存在名为 {newSet} 的 object set。");
            setId = mmlSet.Id;
            archiveFileName = mmlSet.ArchiveFileName;
        }

        var oldStem = Path.GetFileNameWithoutExtension(archiveFileName);
        var newStem = oldStem.Length == 0 ? newSet.ToLowerInvariant()
            : ReplaceLast(oldStem, oldSet.ToLowerInvariant(), newSet.ToLowerInvariant());
        if (newStem == oldStem) newStem = newSet.ToLowerInvariant();

        // Beside the database that declares the set, wherever that copy sits.
        var objsetDir = Path.GetDirectoryName(objDbPath)!;
        var from = Path.Combine(objsetDir, oldStem + ".farc");
        var to = Path.Combine(objsetDir, newStem + ".farc");
        if (!File.Exists(from)) throw new FileNotFoundException($"找不到 {Path.GetFileName(from)}");
        if (File.Exists(to)) throw new InvalidOperationException($"{Path.GetFileName(to)} 已存在。");

        if (otherMod != null)
        {
            var theirs = ModFileCopies.Find(Path.Combine(modsRoot, otherMod), "objset", oldStem + ".farc").FirstOrDefault();
            if (theirs != null && SameFile(from, theirs))
            {
                Log?.Invoke($"[COEXIST] {modName}: {oldStem}.farc 与 {otherMod} 的同名文件内容完全相同，保持共用，不重命名");
                done.Add($"{oldStem}.farc 与 {otherMod} 的同名文件内容完全相同，保持共用");
                return false;
            }
        }

        EnsureBackup(modsRoot, objDbPath, modName);
        EnsureBackup(modsRoot, from, modName);

        // Only the set's name and the archive it sits in move. What the archive holds inside keeps
        // its own names, and the database keeps pointing at them: the game reads FileName and
        // TextureFileName, not the archive's name with _obj.bin stuck on.
        //
        // Rebuilding those two from the new stem used to be the rule here, and it is wrong for
        // every mod whose author renamed an archive without renaming what is inside it. Some mods
        // do exactly that -- e.g. a set in setA.farc that holds setB_obj.bin
        // and nothing else -- so the old rule left
        // the database naming a file the archive does not have, and the model would be gone while
        // the repair reported success.
        if (classic != null)
        {
            File.WriteAllBytes(objDbPath,
                ClassicObjectDatabase.RenameSet(originalBytes, oldSet, newSet, newStem + ".farc"));
        }
        else
        {
            mmlSet!.Name = newSet;
            mmlSet.ArchiveFileName = newStem + ".farc";
            mmlDb!.Save(objDbPath);
        }

        File.Move(from, to);

        var state = State(modsRoot);
        var written = RepairStateStore.GetOrAdd(state, Path.GetRelativePath(modsRoot, from), modName);
        written.RenamedTo = Path.GetRelativePath(modsRoot, to);
        try { RepairStateStore.RecordRepaired(written, to); } catch { /* the rename still stands */ }
        _stateDirty = true;
        RecordWritten(modsRoot, objDbPath, modName);

        // How to turn it round again when the backup is gone. Both the archive and the database
        // that declares the set carry it, because either can be the one left needing it.
        var renameUndo = new IdChange(DbIdType.ObjectSetName, 0, 0)
        {
            Kind = RepairStepKind.SetRenamed, From = oldSet, To = newSet
        };
        AddStep(written, renameUndo);
        AddStep(RepairStateStore.GetOrAdd(state, Path.GetRelativePath(modsRoot, objDbPath), modName), renameUndo);

        File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
        {
            $"UTC={DateTime.UtcNow:O} | Type=ObjectSetName | OldId=0 | NewId=0 | Mod={modName} | " +
            $"File={Path.GetRelativePath(modsRoot, objDbPath)} | Status=OK | Renamed={oldSet}->{newSet} | " +
            $"RenamedFile={Path.GetRelativePath(modsRoot, from)}->{Path.GetRelativePath(modsRoot, to)}"
        });
        Log?.Invoke($"[COEXIST] {modName}: object set {oldSet} -> {newSet}，{oldStem}.farc -> {newStem}.farc");
        done.Add($"{oldStem}.farc → {newStem}.farc（object set {oldSet} → {newSet}）");

        // The renamed set is a new set. While another loaded mod still holds its number, the two
        // are two different things under one number, so this one moves off it.
        var relativeDb = Path.GetRelativePath(modsRoot, objDbPath);
        if (AnotherModHoldsObjectSet(inventory, modName, setId))
        {
            try
            {
                var moved = ApplyRepair(modsRoot, modName, relativeDb, DbIdType.ObjectSet,
                                        unchecked((int)setId), inventory);
                done.Add($"object set ID {moved.OldId} → {moved.NewId}（{newSet} 重命名后为新的 object set）");
            }
            catch (Exception ex)
            {
                done.Add($"object set {newSet} 的 ID {setId} 未能变更：{ex.Message}");
            }
        }
        return true;
    }

    /// <summary>Whether some other mod's database also claims this object set number.</summary>
    private static bool AnotherModHoldsObjectSet(InventoryFile inventory, string modName, uint id)
    {
        var number = unchecked((int)id);
        return inventory.Entries.Any(e => e.Ids.ObjectSetIds.Contains(number)
                                          && !ModOfEntry(e.RelativePath).Equals(modName, StringComparison.OrdinalIgnoreCase));
    }

    private static string ModOfEntry(string relativePath)
    {
        var cut = relativePath.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        return cut > 0 ? relativePath[..cut] : relativePath;
    }

    /// <summary>Two files with the same length and the same hash: the same file under two names.</summary>
    private static bool SameFile(string mine, string theirs)
    {
        var a = new FileInfo(mine);
        var b = new FileInfo(theirs);
        if (!a.Exists || !b.Exists || a.Length != b.Length) return false;
        using var one = System.Security.Cryptography.MD5.Create();
        using var first = File.OpenRead(mine);
        var left = one.ComputeHash(first);
        using var two = System.Security.Cryptography.MD5.Create();
        using var second = File.OpenRead(theirs);
        return left.AsSpan().SequenceEqual(two.ComputeHash(second));
    }

    /// <summary>
    /// Point one character's objset lines in the item table at the set's new name, and record the
    /// step. The one place this is done: RenameContestedSet used to do it by itself and record
    /// nothing, so a mod's item table kept the old set name with no step saying so, and
    /// turned back by record it came out different from the author's.
    /// The backup is taken only when a line is about to be written. Returns how many lines changed.
    /// </summary>
    private int PointItemAtRenamedSet(string modsRoot, string modName, string archive,
        DbIdType type, string oldSet, string newSet)
    {
        var hits = CostumeItemTable.ReplaceObjectSetName(archive, type, oldSet, newSet, Log,
                                                         path => EnsureBackup(modsRoot, path, modName));
        if (hits == 0) return 0;
        RecordWritten(modsRoot, archive, modName);
        AddStep(RepairStateStore.GetOrAdd(State(modsRoot), Path.GetRelativePath(modsRoot, archive), modName),
                new IdChange(DbIdType.ObjectSetName, 0, 0)
                {
                    Kind = RepairStepKind.SetRenamed, From = oldSet, To = newSet
                });
        return hits;
    }


    // ================= an object set name two mods both use =================

    // Was a property once, filled after each scan. A second RepairEngine made anywhere else had
    // none, and every object set name clash in a coexist came back as "请先扫描一次再修复" no
    // matter how recently the library had been scanned. Handed in by the caller now: everyone
    // who can reach this already holds the ScanResult it comes from.

    /// <summary>
    /// Move one mod off an object set name another mod uses for a different model.
    ///
    /// Nothing here clashes by number, so there is no number to move: what is renamed is the set,
    /// its archive, the names inside that archive, and the lines in this mod's own item table that
    /// ask for it. The other mod is not touched -- it keeps the name and the path it already wins.
    /// </summary>
    public RepairRecord RenameContestedSet(string modsRoot, string modName, string objDbRelative,
        string oldName, InventoryFile inventory, IReadOnlySet<string> knownObjectSetNames)
    {
        ThrowIfGameRunning(modsRoot);
        using var one = OneRepair(modsRoot, modName);
        try
        {
            var taken = knownObjectSetNames;

            var newName = FreeSetName(modsRoot, oldName, taken)
                ?? throw new InvalidOperationException($"找不到可用的 object set 名字来替代 {oldName}。");

            var objDbPath = Path.Combine(modsRoot, objDbRelative);
            var done = new List<string>();
            if (!RenameObjectSet(modsRoot, modName, otherMod: null, objDbPath, oldName, newName, inventory, done))
                throw new InvalidOperationException($"{modName} 中没有名为 {oldName} 的 object set。");

            // The item table asks for the set by name, so every character's table is offered the
            // rename: which one holds the line is not worth working out from the name's prefix.
            var archives = CostumeItemTable.ArchivesInMod(Path.Combine(modsRoot, modName));
            var pointed = 0;
            foreach (var archive in archives)
                foreach (var type in AllCostumeItemTypes)
                {
                    try { pointed += PointItemAtRenamedSet(modsRoot, modName, archive, type, oldName, newName); }
                    catch (Exception ex) { Log?.Invoke($"[SETNAME] {modName} 的 {IdTypes.Label(type)} 表未能改写：{ex.Message}"); }
                }
            if (pointed == 0)
                Log?.Invoke($"[SETNAME] {modName}: itm_tbl 里没有指向 {oldName} 的行");

            var renamedArchive = State(modsRoot).Entries.LastOrDefault(e =>
                e.ModName.Equals(modName, StringComparison.OrdinalIgnoreCase)
                && e.RenamedTo != null
                && e.Changes.Any(c => c.Kind == RepairStepKind.SetRenamed
                    && string.Equals(c.From, oldName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.To, newName, StringComparison.OrdinalIgnoreCase)));
            var renamedFilePart = renamedArchive != null
                ? $" | RenamedFile={renamedArchive.RelativePath}->{renamedArchive.RenamedTo}"
                : "";
            File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
            {
                $"UTC={DateTime.UtcNow:O} | Type=ObjectSetName | OldId=0 | NewId=0 | Mod={modName} | " +
                $"File={objDbRelative} | Status=OK | Renamed={oldName}->{newName}{renamedFilePart} | Items={pointed}"
            });

            return new RepairRecord(modName, objDbRelative, DbIdType.ObjectSetName, 0, 0,
                                    Path.Combine(modsRoot, objDbRelative) + ".bak", done);
        }
        finally
        {
            SaveState();
        }
    }

    private static readonly DbIdType[] AllCostumeItemTypes =
    {
        DbIdType.ItemMiku, DbIdType.ItemRin, DbIdType.ItemLen, DbIdType.ItemLuka, DbIdType.ItemMeiko,
        DbIdType.ItemKaito, DbIdType.ItemHaku, DbIdType.ItemNeru, DbIdType.ItemSakine, DbIdType.ItemTeto
    };

    /// <summary>
    /// A name in the same family as <paramref name="oldName"/> that nobody holds and whose archive
    /// path nobody ships: MIKITM6350 looks for MIKITM6351, 6352 and so on. Keeping the family
    /// matters -- the prefix is the character the set belongs to.
    /// </summary>
    private static string? FreeSetName(string modsRoot, string oldName, IReadOnlySet<string> taken)
    {
        var digits = oldName.Length;
        while (digits > 0 && char.IsDigit(oldName[digits - 1])) digits--;
        if (digits == oldName.Length) return null;          // no number to count from

        var stem = oldName[..digits];
        if (!int.TryParse(oldName[digits..], out var number)) return null;

        for (int n = number + 1; n < number + 10000; n++)
        {
            var candidate = stem + n;
            if (taken.Contains(candidate)) continue;
            // The archive is named after the set, so a free name with a taken path is no good.
            var archive = candidate.ToLowerInvariant() + ".farc";
            if (Directory.EnumerateDirectories(modsRoot)
                         .Any(d => ModFileCopies.Find(d, "objset", archive).Count > 0))
                continue;
            return candidate;
        }
        return null;
    }

    /// <summary>
    /// One conflict's repair, as the engine needs it: which mod gives the ID or the name up, where
    /// its entry lives, and what is contested. Copies are the mods holding that entry word for
    /// word, which move with it.
    /// </summary>
    public sealed record RepairRequest(string ModName, string RelativePath, DbIdType Type, int Id,
                                       string? Name = null, IReadOnlyList<ConflictParty>? Copies = null,
                                       DbIdType? MovesType = null, int? MovesId = null)
    {
        public static RepairRequest From(ConflictItem conflict, ConflictParty target)
        {
            var (movesType, movesId) = SpriteSetOwner(conflict, target);
            return new(target.ModName, target.RelativePath, conflict.Type, conflict.Id, conflict.Name,
                       target.Copies, movesType, movesId);
        }

        /// <summary>
        /// For a sprite set whose ID this mod took over from the base game, and which it points at
        /// a different file: the accessory or module the base game's entry was named for. That
        /// number is what a repair moves. The sprite set's ID has to stay where it is, because the
        /// mod's own accessory finds its thumbnail through that very ID -- e.g. a module pack
        /// holds a base game sprite set entry for accessory X and names it
        /// spr_cmnitm_thmbY.bin, so the base game's accessory Y draws this mod's picture.
        /// </summary>
        private static (DbIdType?, int?) SpriteSetOwner(ConflictItem conflict, ConflictParty target)
        {
            if (conflict.Type != DbIdType.Sprite) return (null, null);
            // Naming the same file as the base game's entry restyles that picture and nothing
            // else; see ConflictItem.RestylesABaseGameSpriteSet, which smart select asks too.
            if (conflict.RestylesABaseGameSpriteSet(target)) return (null, null);
            if (conflict.BaseGameNamedFile is not { Length: > 0 } named) return (null, null);
            var stem = Path.GetFileNameWithoutExtension(named);
            var thumb = Regex.Match(stem, @"^spr_cmnitm_thmb(\d+)$", RegexOptions.IgnoreCase);
            if (thumb.Success && int.TryParse(thumb.Groups[1].Value, out var item))
                return (DbIdType.Customize, item);
            var preview = Regex.Match(stem, @"^spr_sel_md(\d+)cmn$", RegexOptions.IgnoreCase);
            if (preview.Success && int.TryParse(preview.Groups[1].Value, out var module))
                return (DbIdType.Module, module);
            return (null, null);
        }

        public static RepairRequest From(string modName, ConflictDetail detail) =>
            new(modName, detail.SelfRelativePath, detail.Type, detail.Id, detail.Name, detail.SelfCopies);
    }

    /// <summary>What a run of repairs came to. The two stop positions are -1 when it ran to the end.</summary>
    public sealed record RepairRun(List<RepairRecord> Records, List<string> Failures,
                                   int StoppedByUserAt, int StoppedByGameAt);

    /// <summary>
    /// Repair these conflicts. This is the only place that decides what a conflict needs doing to
    /// it, so a new kind of conflict is handled once rather than in each button that leads here.
    ///
    /// Repairing one conflict, repairing a whole mod and repairing a batch were three paths that
    /// each made that decision for themselves, and two of them were left behind when renaming a
    /// contested object set was added: 47 conflicts in one batch were refused over it. The three
    /// differ only in how the list is put together, so that is all they do now.
    /// </summary>
    /// <param name="knownObjectSetNames">
    /// Every object set name in the library, needed only to rename a set two mods both claim: a
    /// new name has to be one nobody holds. The scan reads them all, so the caller has them.
    /// </param>
    /// <param name="onFailure">
    /// Called for a conflict that could not be repaired. Leaving it null lets the failure through
    /// to the caller instead, which is what a single repair wants: there is nothing to carry on
    /// with. A batch runs for minutes, so it collects them and keeps going.
    /// </param>
    /// <param name="onRepaired">
    /// Called as each one lands, so a batch that runs for minutes says so while it runs rather
    /// than all at once at the end.
    /// </param>
    /// <param name="protectedAgreed">
    /// The protected mods the user said yes to changing this time. Required rather than defaulted:
    /// a new button that forgets to ask does not compile, and one that passes an empty set gets
    /// every protected mod refused rather than changed without a word. See RefuseProtected.
    /// </param>
    public RepairRun RepairAll(string modsRoot, IReadOnlyList<RepairRequest> requests, InventoryFile inventory,
                               IReadOnlySet<string> knownObjectSetNames,
                               IReadOnlySet<string> protectedAgreed,
                               Action<RepairRequest, Exception>? onFailure = null,
                               Action<RepairRecord>? onRepaired = null,
                               Action<int, int>? progress = null,
                               CancellationToken token = default)
    {
        ThrowIfGameRunning(modsRoot);
        // Read before anything is written: an unreadable record refuses the whole run here,
        // rather than every repair in it one by one.
        State(modsRoot);
        using var watch = WatchingBatch(modsRoot,
            requests.SelectMany(r => (r.Copies ?? Array.Empty<ConflictParty>())
                                     .Select(c => c.ModName).Prepend(r.ModName)));

        var records = new List<RepairRecord>();
        var failures = new List<string>();
        int stoppedByUser = -1, stoppedByGame = -1;
        var seen = new HashSet<(string, DbIdType, int)>();
        try
        {
            for (int i = 0; i < requests.Count; i++)
            {
                // Between repairs only: each one backs up, writes and verifies as a unit, and
                // stopping inside it would leave a mod half repaired.
                if (token.IsCancellationRequested) { stoppedByUser = i; break; }

                var request = requests[i];
                if (!IdTypes.IsRepairable(request.Type)) continue;
                // The same (file, type, id) arrives once per opponent; repair it once.
                if (!seen.Add((request.RelativePath, request.Type, request.Id))) continue;

                try
                {
                    RefuseProtected(request, inventory, protectedAgreed);
                    var record = RepairOne(modsRoot, request, inventory, knownObjectSetNames);
                    records.Add(record);
                    onRepaired?.Invoke(record);
                }
                catch (GameRunningException)
                {
                    // Every conflict after this one would be refused for the same reason.
                    stoppedByGame = i;
                    break;
                }
                catch (Exception ex) when (onFailure != null)
                {
                    failures.Add($"{request.Type}#{request.Id}  {request.ModName}{Environment.NewLine}    {ex.Message}");
                    onFailure(request, ex);
                }
                progress?.Invoke(i + 1, requests.Count);
            }
        }
        finally
        {
            // One failed repair must not cost us the record of the ones that already went in.
            SaveState();
        }
        return new RepairRun(records, failures, stoppedByUser, stoppedByGame);
    }

    /// <summary>
    /// Protection says a conflict is settled by moving the other side. Every ID change and every
    /// contested-name rename comes through RepairAll, so this is the one place that holds to it:
    /// a protected mod is changed only when the user said yes to changing it this time. Before,
    /// each button asked for itself and the review window's 两个都保留 did not ask at all, so it
    /// moved a protected mod's IDs without a word.
    ///
    /// The mods holding the entry word for word move with it (RepairRequest.Copies), so they are
    /// held to the same rule.
    /// </summary>
    private static void RefuseProtected(RepairRequest request, InventoryFile inventory,
                                        IReadOnlySet<string> agreed)
    {
        var refused = (request.Copies ?? Array.Empty<ConflictParty>())
            .Select(c => c.ModName)
            .Prepend(request.ModName)
            .Where(m => inventory.ProtectedMods.Contains(m)
                        && !agreed.Any(a => string.Equals(a, m, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (refused.Count > 0)
            throw new InvalidOperationException(
                $"{string.Concat(refused.Select(m => $"「{m}」"))}已被保护，未获同意，跳过。");
    }

    /// <summary>The fork: a name conflict is renamed, everything else has its number moved.</summary>
    private RepairRecord RepairOne(string modsRoot, RepairRequest request, InventoryFile inventory,
                                   IReadOnlySet<string> knownObjectSetNames)
    {
        // One conflict is one repair, with the copies that move with it.
        using var one = OneRepair(modsRoot, request.ModName);
        if (request.Type == DbIdType.ObjectSetName)
            return RenameContestedSet(modsRoot, request.ModName, request.RelativePath,
                                      request.Name ?? throw new InvalidOperationException("冲突没有记录 object set 名字。"),
                                      inventory, knownObjectSetNames);

        // A sprite set this mod took over from the base game moves by moving the accessory or
        // module it serves; see RepairRequest.SpriteSetOwner.
        var record = request.MovesType != null && request.MovesId != null
            ? ApplyModuleRepair(modsRoot, request.ModName, request.RelativePath,
                                request.MovesType.Value, request.MovesId.Value, inventory)
            : ApplyRepair(modsRoot, request.ModName, request.RelativePath, request.Type, request.Id, inventory);
        if (request.Copies is { Count: > 0 } copies)
            MoveCopies(modsRoot, copies.ToList(), request.Type, request.Id, record.NewId, inventory);
        return record;
    }

    /// <summary>One conflict, through the one path. A failure is the caller's to handle.</summary>
    public RepairRecord Repair(string modsRoot, ConflictItem conflict, ConflictParty target, InventoryFile inventory,
                               IReadOnlySet<string> knownObjectSetNames, IReadOnlySet<string> protectedAgreed)
    {
        var run = RepairAll(modsRoot, new[] { RepairRequest.From(conflict, target) }, inventory, knownObjectSetNames,
                            protectedAgreed);
        return run.Records.Count == 1
            ? run.Records[0]
            : throw new InvalidOperationException(
                $"{IdTypes.Label(conflict.Type)} {conflict.Id} 在 {target.ModName} 中未被修复。");
    }

    /// <summary>
    /// Put the pictures the declaring mod asks for into the archive the game actually loads, by
    /// copying the picture each one is named after.
    ///
    /// These mods exist to replace a thumbnail the game already has, so the number they sit on is
    /// the whole point of them and a repair must not move it. Nothing else in the archive changes:
    /// one more entry goes in, every name already there stays where it was, and the file is backed
    /// up first like any other write.
    /// </summary>
    /// <param name="keepGoing">Asked before each file; false stops the run where it is.</param>
    /// <param name="failures">One line per file that was not changed, and why.</param>
    /// <returns>
    /// The rows whose archive was written. The caller takes these out of what it shows, and a row
    /// that could not be done stays on screen, so what is still short is still visible.
    /// </returns>
    public List<SpriteSetMismatch> AddMissingPictures(string modsRoot, IReadOnlyList<SpriteSetMismatch> rows,
                                                      Func<bool>? keepGoing, List<string> failures)
    {
        ThrowIfGameRunning(modsRoot);
        var done = new List<SpriteSetMismatch>();
        using var watch = WatchingBatch(modsRoot, rows.Select(r => r.LoadedFrom));
        foreach (var row in rows)
        {
            if (keepGoing != null && !keepGoing()) break;
            using var one = OneRepair(modsRoot, row.LoadedFrom);
            var full = Path.Combine(modsRoot, row.LoadedFrom, row.RelativePath);
            try
            {
                if (!File.Exists(full))
                {
                    failures.Add($"{row.LoadedFrom}：{row.RelativePath} 不在，未改动。");
                    continue;
                }
                var after = SpriteSetContents.AddPictures(File.ReadAllBytes(full), full, row.MissingSprites,
                                                          Log, out var added);
                // Nothing to copy from: inventing a picture would put an empty frame where one is
                // expected, which is worse than leaving the row to be looked at.
                if (after == null)
                {
                    failures.Add($"{row.LoadedFrom}：{row.RelativePath} 里没有可以照抄的图，未改动。");
                    continue;
                }
                EnsureBackup(modsRoot, full, row.LoadedFrom);
                WriteReplacing(full, after);
                done.Add(row);

                // Every file a repair rewrites says what was done to it, or the only way back is
                // the backup -- and a backup can be reinstalled over or cleared. Putting these
                // pictures back still means the backup; this is the record that says which they
                // were, and it is what stops the run reporting the file as rewritten blindly.
                var copiedFrom = added.Select(a => a[..^SpriteSetContents.FutureToneSuffix.Length]);
                var written = RepairStateStore.GetOrAdd(State(modsRoot),
                                                        Path.GetRelativePath(modsRoot, full), row.LoadedFrom);
                AddStep(written, new IdChange(DbIdType.Sprite, 0, 0)
                {
                    Kind = RepairStepKind.PicturesAdded,
                    From = string.Join("、", copiedFrom),
                    To = string.Join("、", added)
                });
                try { RepairStateStore.RecordRepaired(written, full); }
                catch (Exception ex) { Log?.Invoke($"[REPAIR] 无法记录 {row.RelativePath} 的指纹: {ex.Message}"); }
                _stateDirty = true;
                var sources = added.Select(a => a[..^SpriteSetContents.FutureToneSuffix.Length]);
                Log?.Invoke($"[SPRITE] {row.LoadedFrom}：在 {row.RelativePath} 中补入 "
                            + $"{string.Join("、", added)}，内容与 {string.Join("、", sources)} 相同。");
            }
            catch (Exception ex)
            {
                failures.Add($"{row.LoadedFrom}：{row.RelativePath} 补图失败：{ex.Message}");
            }
        }
        return done;
    }

    /// <summary>
    /// Move the identical copies of an entry to the number the entry just moved to, so they stay
    /// copies of one another instead of becoming a clash on the old number. A copy that cannot be
    /// moved is reported and left; the move already made stands.
    /// </summary>
    private void MoveCopies(string modsRoot, List<ConflictParty> copies, DbIdType type, int oldId, int newId, InventoryFile inventory)
    {
        foreach (var copy in copies)
        {
            try
            {
                ApplyRepair(modsRoot, copy.ModName, copy.RelativePath, type, oldId, inventory, newId);
                Log?.Invoke($"[REPAIR] {IdTypes.Label(type)} {oldId} -> {newId} in {copy.ModName}（与刚修复的那份完全相同，一并更换 ID）");
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[SKIP] {IdTypes.Label(type)} {oldId} in {copy.ModName}（完全相同的副本）未能一并更换 ID: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Move one ID out of the way, together with everything else that names it.
    ///
    /// A texture ID is written into the models that sample it as well as into the database,
    /// so those object sets have to move with it. If any of the mod's object sets cannot be
    /// read, nothing is written at all: a model that references this texture might be among
    /// the ones we failed to inspect, and a half-applied repair is worse than none.
    /// </summary>
    /// <param name="forcedNewId">The number to move to instead of a freshly allocated one -- used for
    /// identical copies, which follow the entry they copy.</param>
    private RepairRecord ApplyRepair(string modsRoot, string modName, string relativePath,
        DbIdType type, int oldId, InventoryFile inventory, int? forcedNewId = null)
    {
        if (!IdTypes.IsRepairable(type))
            throw new InvalidOperationException(
                $"{IdTypes.Label(type)} #{oldId} in '{modName}' is detected only: what refers to a sprite by number " +
                "has not been mapped yet, so moving it could leave something drawing nothing.");
        if (IdTypes.IsCostumeItem(type))
            return ApplyItemRepair(modsRoot, modName, relativePath, type, oldId, inventory, forcedNewId);
        if (IdTypes.IsModuleTable(type))
            return ApplyModuleRepair(modsRoot, modName, relativePath, type, oldId, inventory, forcedNewId);

        var fullPath = Path.Combine(modsRoot, relativePath);
        var modDir = Path.Combine(modsRoot, modName);

        // The evidence has to be complete before an ID moves. A database of the same kind that
        // this mod ships but we could not read might hold the number we are about to hand out,
        // or another copy of the one we are moving -- and we would not know either way.
        var unreadableDb = inventory.Entries.FirstOrDefault(e =>
            e.ParseError != null
            && FileNameMatchesType(e.RelativePath, type)
            && e.RelativePath.StartsWith(modName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        if (unreadableDb != null)
            throw new InvalidOperationException(
                $"Cannot repair {type} #{oldId} in '{modName}': '{unreadableDb.RelativePath}' could not be read, " +
                $"so this mod's {type} IDs are only partly known. {unreadableDb.ParseError}");

        var state = State(modsRoot);
        var newId = forcedNewId ?? FindFreeId(inventory.Entries, type, inventory.BaseGameIds,
                               state.Allocated(type), modName, oldId);

        var affectedArchives = new List<string>();
        if (type == DbIdType.Texture)
        {
            var unreadable = new List<string>();
            var sets = ObjectSetEditor.Scan(modDir, unreadable, Log);
            if (unreadable.Count > 0)
                throw new InvalidOperationException(
                    $"Cannot repair {type} #{oldId} in '{modName}': {unreadable.Count} object set(s) " +
                    $"could not be read, so a model using this texture may have been missed. " +
                    $"First failure: {unreadable[0]}");

            affectedArchives = sets
                .Where(s => s.TextureIds.Contains(unchecked((uint)oldId)))
                .Select(s => s.FarcPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else if (type == DbIdType.Sprite)
        {
            // An aet set names its sprite set by number, so moving a set this mod's own UI
            // animations use would leave them drawing nothing. Refuse rather than guess, and
            // refuse too when an aet file cannot be read: that would be the one we missed.
            // This runs before any backup is written, so a refusal leaves no trace.
            foreach (var aet in Directory.EnumerateFiles(modDir, "*aet_db.bin", SearchOption.AllDirectories))
            {
                HashSet<int> refs;
                try
                {
                    refs = _parser.ReadAetSpriteSetRefs(aet);
                }
                catch (Exception ex)
                {
                    var reason = ex.InnerException?.Message ?? ex.Message;
                    throw new InvalidOperationException(
                        $"Cannot repair {type} #{oldId} in '{modName}': '{Path.GetRelativePath(modsRoot, aet)}' " +
                        $"could not be read, so a UI animation using this sprite set may have been missed. {reason}", ex);
                }

                if (refs.Contains(oldId))
                    throw new InvalidOperationException(
                        $"Cannot repair {type} #{oldId} in '{modName}': the UI animations in " +
                        $"'{Path.GetRelativePath(modsRoot, aet)}' use this sprite set, and they refer to it by number.");
            }
        }
        // An object set number moves on its own. Accessories were once repointed here as well,
        // on the belief that cstm_item.N.obj_id named an object set -- it names a costume item
        // number, so that rewrite was aimed at the wrong namespace and could only land by
        // coincidence. It belongs in ApplyItemRepair, where the item numbers actually move, and
        // that is where it is now. See docs/diva-file-formats.md.

        // Rewrite every copy of this database the game could read under some setting (e.g.
        // language folders rom_steam_xx\rom\2d\mod_spr_db.bin) that also holds oldId, via
        // ModFileCopies -- matching the rule in docs\diva-file-formats.md.
        var (dbFolder, dbPattern) = type switch
        {
            DbIdType.ObjectSet => ("objset", "*obj_db*.bin"),
            DbIdType.Texture => ("objset", "*tex_db*.bin"),
            DbIdType.Sprite => ("2d", "*spr_db*.bin"),
            _ => ("", "")
        };
        var extraDbs = new List<string>();
        if (dbPattern.Length > 0)
        {
            var primaryNorm = Path.GetFullPath(fullPath);
            foreach (var copy in ModFileCopies.Find(modDir, dbFolder, dbPattern))
            {
                if (string.Equals(Path.GetFullPath(copy), primaryNorm, StringComparison.OrdinalIgnoreCase))
                    continue;
                var parsedCopy = _parser.Parse(copy);
                if (parsedCopy.Error != null)
                    throw new InvalidOperationException(
                        $"Cannot repair {type} #{oldId} in '{modName}': '{Path.GetRelativePath(modsRoot, copy)}' " +
                        $"could not be read, so this mod's {type} IDs are only partly known. {parsedCopy.Error}");
                if (DbParser.IdsOf(parsedCopy.IdSets, type).Contains(oldId))
                    extraDbs.Add(copy);
            }
        }

        var touched = new List<string> { fullPath };
        touched.AddRange(extraDbs);
        touched.AddRange(affectedArchives);

        var backupPath = EnsureBackup(modsRoot, fullPath, modName);
        foreach (var copy in extraDbs) EnsureBackup(modsRoot, copy, modName);
        foreach (var archive in affectedArchives) EnsureBackup(modsRoot, archive, modName);

        // The .bak is the state before the *first* repair, which is what the restore dialog
        // offers; rolling this one back needs the state before *this* one, so take a separate
        // transient copy rather than reaching for the .bak and undoing earlier repairs too.
        var snapshots = Snapshot(touched);
        var rewritten = new List<string>();
        try
        {
            _parser.ReplaceIdAndSave(fullPath, type, oldId, newId,
                                     path => EnsureBackup(modsRoot, path, modName));

            foreach (var copy in extraDbs)
            {
                _parser.ReplaceIdAndSave(copy, type, oldId, newId,
                                         path => EnsureBackup(modsRoot, path, modName));
                rewritten.Add(Path.GetRelativePath(modsRoot, copy));
            }

            if (affectedArchives.Count > 0)
            {
                rewritten.AddRange(ObjectSetEditor
                    .ReplaceTextureId(modDir, unchecked((uint)oldId), unchecked((uint)newId), Log,
                                      path => EnsureBackup(modsRoot, path, modName))
                    .Select(p => Path.GetRelativePath(modsRoot, p)));
            }
        }
        catch
        {
            RollBackAndReport(snapshots);
            throw;
        }
        finally
        {
            DiscardSnapshots(snapshots);
        }

        // Write back to inventory: update the Id in every rewritten database entry
        foreach (var relDb in extraDbs.Select(p => Path.GetRelativePath(modsRoot, p)).Prepend(relativePath))
        {
            var entry = inventory.Entries.FirstOrDefault(e =>
                string.Equals(e.RelativePath, relDb, StringComparison.OrdinalIgnoreCase));
            if (entry != null)
            {
                var idList = IdList(entry, type);
                if (idList.Contains(oldId))
                {
                    idList.Remove(oldId);
                    idList.Add(newId);
                }
            }
        }

        // Fingerprint what we just wrote, so a later run can tell "still ours" from "replaced
        // by an update", and keep the ID move so it can be applied again to a new version.
        state.RecordAllocated(type, newId);
        foreach (var rel in rewritten.Prepend(relativePath))
        {
            var written = RepairStateStore.GetOrAdd(state, rel, modName);
            AddStep(written, new IdChange(type, oldId, newId));
            try { RepairStateStore.RecordRepaired(written, Path.Combine(modsRoot, rel)); }
            catch (Exception ex) { Log?.Invoke($"[REPAIR] 无法记录 {rel} 的指纹: {ex.Message}"); }
        }
        _stateDirty = true;

        var extra = rewritten.Count > 0 ? $" | AlsoRewrote={string.Join(";", rewritten)}" : "";
        File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
        {
            $"UTC={DateTime.UtcNow:O} | Type={type} | OldId={oldId} | NewId={newId} | Mod={modName} | File={relativePath} | Status=OK{extra}"
        });

        return new RepairRecord(modName, relativePath, type, oldId, newId, backupPath, rewritten);
    }

    /// <summary>Every mod's costume items, read once per archive until the archive changes.</summary>
    private readonly Dictionary<string, (long Ticks, long Size, List<CostumeItemTable.Item> Items)> _itemCache =
        new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<(string Mod, List<CostumeItemTable.Item> Items)> ItemsOfAllMods(string modsRoot)
    {
        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        {
            var itemArchives = CostumeItemTable.ArchivesInMod(modDir);
            var archive = itemArchives.FirstOrDefault(p => !LoadedPaths.IsLocalisationCopy(p))
                          ?? itemArchives.FirstOrDefault();
            if (archive == null) continue;
            var info = new FileInfo(archive);
            if (!info.Exists) continue;

            if (!_itemCache.TryGetValue(archive, out var cached)
                || cached.Ticks != info.LastWriteTimeUtc.Ticks || cached.Size != info.Length)
            {
                try
                {
                    cached = (info.LastWriteTimeUtc.Ticks, info.Length, CostumeItemTable.Read(archive));
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"[REPAIR] {Path.GetRelativePath(modsRoot, archive)} 无法读取，其 item ID 不计入已占用: {ex.Message}");
                    continue;
                }
                _itemCache[archive] = cached;
            }
            yield return (Path.GetFileName(modDir), cached.Items);
        }
    }

    /// <summary>
    /// Move one costume item number. Every mod's items for that character count as taken -- enabled
    /// or not, so turning a mod on later cannot bring the clash back -- together with the base
    /// game's and every number handed out before. The table is rewritten in place: the item, the
    /// costumes listing it, the variants naming it as their original and the debug sets.
    /// </summary>
    private RepairRecord ApplyItemRepair(string modsRoot, string modName, string relativePath,
        DbIdType type, int oldNo, InventoryFile inventory, int? forcedNewNo = null)
    {
        var archive = Path.Combine(modsRoot, relativePath);
        if (!File.Exists(archive))
            throw new InvalidOperationException($"无法修复 '{modName}' 的 {IdTypes.Label(type)} #{oldNo}：'{relativePath}' 已不存在。");

        try
        {
            CostumeItemTable.Read(archive);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Cannot repair {IdTypes.Label(type)} #{oldNo} in '{modName}': '{relativePath}' could not be read. {ex.Message}", ex);
        }

        var used = new HashSet<int>();
        var mine = new List<int>();
        foreach (var (mod, items) in ItemsOfAllMods(modsRoot))
        {
            foreach (var item in items.Where(i => i.Type == type))
            {
                used.Add(item.No);
                if (string.Equals(mod, modName, StringComparison.OrdinalIgnoreCase)) mine.Add(item.No);
            }
        }
        if (inventory.BaseGameIds.TryGetValue(type, out var baseNos)) used.UnionWith(baseNos);
        long observedMax = used.Count == 0 ? 0 : used.Max();

        var state = State(modsRoot);
        used.UnionWith(state.Allocated(type));

        var newNo = forcedNewNo ?? FirstFreeBeside(mine, used, int.MaxValue, observedMax)
            ?? throw new InvalidOperationException($"'{modName}' 已没有可用的 {IdTypes.Label(type)} ID。");

        // An accessory points at a costume item by number (cstm_item.N.obj_id), so every
        // accessory naming this item has to move with it. Left behind, it points at a number this
        // mod no longer has -- and in a library where another mod still has that number, at that
        // other mod's item (for example, an accessory pointing to another mod's hair item). Which
        // tables those are is read before anything is written: a table that cannot be read is one
        // whose references cannot be followed, and a repair that leaves them behind reports
        // success while the accessory points at nothing.
        var modDir = Path.Combine(modsRoot, modName);
        Dictionary<string, HashSet<int>> accessories;
        try
        {
            accessories = ObjectSetEditor.AccessoryItemRefs(modDir);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Cannot repair {IdTypes.Label(type)} #{oldNo} in '{modName}': an accessory table could not be " +
                $"read, so an accessory naming this item may have been missed. {(ex.InnerException ?? ex).Message}", ex);
        }
        var pointingHere = accessories.Where(kv => kv.Value.Contains(oldNo)).Select(kv => kv.Key).ToList();

        var backupPath = EnsureBackup(modsRoot, archive, modName);
        foreach (var table in pointingHere) EnsureBackup(modsRoot, table, modName);

        var snapshots = Snapshot(pointingHere.Prepend(archive));
        var rewritten = new List<string>();
        try
        {
            if (CostumeItemTable.ReplaceItemNumber(archive, type, oldNo, newNo, Log,
                                                   path => EnsureBackup(modsRoot, path, modName)) == 0)
                throw new InvalidOperationException(
                    $"Cannot repair {IdTypes.Label(type)} #{oldNo} in '{modName}': the number is not in {IdTypes.TableOfCostumeItemType(type)}.");

            if (pointingHere.Count > 0)
                rewritten = ObjectSetEditor.RepointAccessoriesAtItem(
                                   modDir, oldNo, newNo, Log, path => EnsureBackup(modsRoot, path, modName))
                    .Select(x => Path.GetRelativePath(modsRoot, x))
                    .ToList();
        }
        catch
        {
            RollBackAndReport(snapshots);
            throw;
        }
        finally
        {
            DiscardSnapshots(snapshots);
        }
        _itemCache.Remove(archive);

        state.RecordAllocated(type, newNo);
        var written = RepairStateStore.GetOrAdd(state, relativePath, modName);
        AddStep(written, new IdChange(type, oldNo, newNo));
        try { RepairStateStore.RecordRepaired(written, archive); }
        catch (Exception ex) { Log?.Invoke($"[REPAIR] 无法记录 {relativePath} 的指纹: {ex.Message}"); }

        // The accessory tables were rewritten with it, and each has to carry its own way back.
        // Without this the item table can be put back on its own and they cannot, which is how a
        // half-undone repair leaves an accessory bound to a number nothing has any more.
        foreach (var also in rewritten)
            AddStep(RepairStateStore.GetOrAdd(state, also, modName), new IdChange(type, oldNo, newNo));

        _stateDirty = true;

        var alsoRewrote = rewritten.Count > 0 ? $" | AlsoRewrote={string.Join(";", rewritten)}" : "";
        File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
        {
            $"UTC={DateTime.UtcNow:O} | Type={type} | OldId={oldNo} | NewId={newNo} | Mod={modName} | File={relativePath} | Status=OK{alsoRewrote}"
        });

        return new RepairRecord(modName, relativePath, type, oldNo, newNo, backupPath, rewritten);
    }

    /// <summary>
    /// Move a module, accessory or costume number, together with everything named for it (see
    /// <see cref="ModuleRenumber"/>). The new number has the old one's length and is free in every
    /// mod's tables, the base game's, the ledger and every preview or stamp file name. Files edited
    /// in place are backed up as usual; a file that moves keeps its .bak under the old name, and the
    /// state records where it went, so a restore can put it back under that name.
    /// </summary>
    private RepairRecord ApplyModuleRepair(string modsRoot, string modName, string relativePath,
        DbIdType type, int oldId, InventoryFile inventory, int? forcedNewId = null)
    {
        var modDir = Path.Combine(modsRoot, modName);
        var used = new HashSet<int>();
        var mine = new List<int>();
        foreach (var dir in Directory.EnumerateDirectories(modsRoot))
        {
            var same = string.Equals(Path.GetFileName(dir), modName, StringComparison.OrdinalIgnoreCase);
            List<ModuleTables.Entry> records;
            try
            {
                records = ModuleTables.ReadMod(dir, modsRoot);
            }
            catch (Exception ex)
            {
                // A broken mod can only block repairs to itself; unrelated unreadable mods are
                // logged and skipped (matching ItemsOfAllMods in ApplyItemRepair).
                if (same)
                    throw new InvalidOperationException(
                        $"Cannot repair {IdTypes.Label(type)} #{oldId} in '{modName}': the tables of '{Path.GetFileName(dir)}' could not be read. {ex.Message}", ex);
                Log?.Invoke($"[MODULE] {Path.GetFileName(dir)} 的表无法读取，已跳过该 mod：{ex.Message}");
                continue;
            }
            foreach (var r in records.Where(r => r.Type == type))
            {
                used.Add(r.Id);
                if (same) mine.Add(r.Id);
            }
        }
        if (!mine.Contains(oldId))
        {
            // A number this mod no longer has because an earlier repair moved the run it belonged
            // to. Ticking every number of a run asks for the same move once per number, and the
            // moves after the first would otherwise be reported as failures.
            var already = State(modsRoot).Entries
                .Where(e => string.Equals(e.ModName, modName, StringComparison.OrdinalIgnoreCase))
                .SelectMany(e => e.Changes)
                .LastOrDefault(c => c.Type == type && c.OldId == oldId && c.Kind == RepairStepKind.IdMoved);
            if (already == null)
                throw new InvalidOperationException($"无法修复 {IdTypes.Label(type)} #{oldId}：'{modName}' 并未定义它。");
            Log?.Invoke($"[MODULE] {modName}：{IdTypes.Label(type)} {oldId} 已随连号的一段一同移至 {already.NewId}。");
            return new RepairRecord(modName, relativePath, type, oldId, already.NewId,
                                    Path.Combine(modsRoot, relativePath) + ".bak", new List<string>());
        }
        if (inventory.BaseGameIds.TryGetValue(type, out var baseIds)) used.UnionWith(baseIds);
        if (type is DbIdType.Module or DbIdType.Customize) used.UnionWith(ModuleRenumber.NumbersInImageFileNames(modsRoot, type));
        var state = State(modsRoot);
        used.UnionWith(state.Allocated(type));

        // Where a mod numbers a module and its hair alike, keep them alike: when the other one has
        // already moved from this number, take the same new number if it is free here.
        int? newId = forcedNewId;
        DbIdType? partner = type == DbIdType.Module ? DbIdType.Customize : type == DbIdType.Customize ? DbIdType.Module : null;
        if (partner != null && newId == null)
        {
            var sibling = state.Entries
                .Where(e => string.Equals(e.ModName, modName, StringComparison.OrdinalIgnoreCase))
                .SelectMany(e => e.Changes)
                .LastOrDefault(c => c.Type == partner && c.OldId == oldId);
            if (sibling != null && !used.Contains(sibling.NewId)) newId = sibling.NewId;
        }
        // A mod's own run of consecutive numbers moves as one, including the numbers in it that
        // clash with nobody: the game lists these in number order, so leaving one of eight behind
        // splits the set apart. The run is worked out once, here, and the other numbers are moved
        // below with the place in the new run forced on them.
        List<int>? run = null, block = null;
        if (newId == null)
        {
            var candidateRun = ConsecutiveRun(mine, oldId);
            if (candidateRun.Count > 1)
            {
                var start = FirstFreeBlockBeside(mine, used, int.MaxValue,
                                                 used.Count == 0 ? 0 : used.Max(), candidateRun.Count);
                if (start == null)
                {
                    Log?.Invoke($"[MODULE] {modName}：{IdTypes.Label(type)} {candidateRun[0]} 至 "
                                + $"{candidateRun[^1]} 是连号的一段，但没有同样长度的连续空 ID，因此逐个移动。");
                }
                else
                {
                    run = candidateRun;
                    block = Enumerable.Range(start.Value, run.Count).ToList();
                    newId = block[run.IndexOf(oldId)];
                    Log?.Invoke($"[MODULE] {modName}：{IdTypes.Label(type)} {run[0]} 至 {run[^1]}"
                                + "是连号的一段，整段一同移动。");
                    Log?.Invoke($"[MODULE] {modName}：整段移至 {block[0]} 至 {block[^1]}。");
                }
            }
        }
        newId ??= FirstFreeBeside(mine, used, int.MaxValue, used.Count == 0 ? 0 : used.Max())
            ?? throw new InvalidOperationException($"'{modName}' 已没有可用的 {IdTypes.Label(type)} ID。");

        var plan = ModuleRenumber.Build(modDir, type, oldId, newId.Value,
            ModuleRenumber.FreeSpriteIds(modsRoot, inventory.BaseGameIds, inventory.BaseSpriteSetIdByFile),
            Log, MovedOtherKind(state, modName, type));
        foreach (var note in plan.Notes) Log?.Invoke($"[MODULE] {modName}: {note}");

        WriteModulePlan(modsRoot, modName, modDir, plan, type, oldId, newId.Value, takeBackups: true);

        state.RecordAllocated(type, newId.Value);
        string Rel(string full) => Path.GetRelativePath(modsRoot, full);
        foreach (var e in plan.Edits)
        {
            var written = RepairStateStore.GetOrAdd(state, Rel(e.FullPath), modName);
            AddStep(written, new IdChange(type, oldId, newId.Value));
            try { RepairStateStore.RecordRepaired(written, e.FullPath); }
            catch (Exception ex) { Log?.Invoke($"[REPAIR] 无法记录 {Rel(e.FullPath)} 的指纹: {ex.Message}"); }
        }
        foreach (var r in plan.Renames)
        {
            var written = RepairStateStore.GetOrAdd(state, Rel(r.FromPath), modName);
            written.RenamedTo = Rel(r.ToPath);
            AddStep(written, new IdChange(type, oldId, newId.Value));
            try { RepairStateStore.RecordRepaired(written, r.ToPath); }
            catch (Exception ex) { Log?.Invoke($"[REPAIR] 无法记录 {Rel(r.ToPath)} 的指纹: {ex.Message}"); }
        }
        _stateDirty = true;

        var files = plan.Edits.Select(e => Rel(e.FullPath)).Concat(plan.Renames.Select(r => Rel(r.FromPath))).ToList();
        var main = files.FirstOrDefault(f =>
                       (type == DbIdType.Module && f.Contains("gm_module_tbl", StringComparison.OrdinalIgnoreCase))
                       || (type == DbIdType.Customize && f.Contains("customize_item_tbl", StringComparison.OrdinalIgnoreCase))
                       || (IdTypes.IsCostume(type) && f.Contains("chritm_prop", StringComparison.OrdinalIgnoreCase)))
                   ?? files[0];
        var others = files.Where(f => f != main).ToList();
        var extra = others.Count > 0 ? $" | AlsoRewrote={string.Join(";", others)}" : "";
        // Where each renamed file went. repair_state.json carries the same thing in RenamedTo,
        // but losing that file left the restore with nothing saying where the models had gone --
        // an object set rename had this fallback in the history and these did not, which previously
        // left a partial restore short of the renamed files.
        var moved = string.Concat(plan.Renames.Select(r => $" | RenamedFile={Rel(r.FromPath)}->{Rel(r.ToPath)}"));
        File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
        {
            $"UTC={DateTime.UtcNow:O} | Type={type} | OldId={oldId} | NewId={newId} | Mod={modName} | File={main} | Status=OK{extra}{moved}"
        });
        foreach (var r in plan.Renames)
            Log?.Invoke($"[MODULE] {Rel(r.FromPath)} -> {Path.GetFileName(r.ToPath)}");
        Log?.Invoke($"[MODULE] {modName}: {IdTypes.Label(type)} {oldId} -> {newId}，修改 {plan.Edits.Count} 个文件，重命名 {plan.Renames.Count} 个");

        // The rest of the run, each with its place in the new run forced on it. Passing a number
        // skips the run handling above, so this does not recurse further.
        if (run != null && block != null)
        {
            for (int i = 0; i < run.Count; i++)
            {
                if (run[i] == oldId) continue;
                ApplyModuleRepair(modsRoot, modName, relativePath, type, run[i], inventory, block[i]);
            }
        }

        return new RepairRecord(modName, relativePath, type, oldId, newId.Value,
            Path.Combine(modsRoot, main) + ".bak", others,
            run?[0], run?[^1], block?[0], block?[^1]);
    }

    /// <summary>For a module, the accessory numbers this mod's repairs handed out; for an accessory, the module numbers.</summary>
    private static IReadOnlySet<int>? MovedOtherKind(RepairStateFile state, string modName, DbIdType type)
    {
        DbIdType? other = type == DbIdType.Module ? DbIdType.Customize : type == DbIdType.Customize ? DbIdType.Module : null;
        if (other == null) return null;
        return state.Entries
            .Where(e => string.Equals(e.ModName, modName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(e => e.Changes)
            .Where(c => c.Type == other)
            .Select(c => c.NewId)
            .ToHashSet();
    }

    /// <summary>Write next to the file and swap it in, so a failed write leaves the old one whole.</summary>
    private static void WriteReplacing(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, content);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// The one place a Module, Customize or Costume ID change is written to disk, both ways:
    /// ApplyModuleRepair moves an ID, RevertModuleMove moves it back by its record. Every file the
    /// plan rewrites, deletes or renames away from is copied aside first, and a failure anywhere
    /// puts every one of them back from those copies; the definition table is read afterwards to
    /// see the ID really moved.
    /// </summary>
    /// <param name="takeBackups">
    /// True when moving an ID forwards: a file without a .bak gets one, the author's file as it is
    /// before the first repair. False when taking a change back by its record: a file there has no
    /// .bak because it was lost, and the file on disk is the repaired one. Backing that up made a
    /// .bak 还原备份 would later put back as the author's release.
    /// </param>
    private void WriteModulePlan(string modsRoot, string modName, string modDir, ModuleRenumber.Plan plan,
                                 DbIdType type, int from, int to, bool takeBackups)
    {
        // A file the plan brings into being -- the sprite database of a mod that shipped none --
        // has nothing to back up, and undoing it is deleting it, which the created list below does.
        if (takeBackups)
        {
            foreach (var e in plan.Edits.Where(e => File.Exists(e.FullPath)))
                EnsureBackup(modsRoot, e.FullPath, modName);
            foreach (var r in plan.Renames) EnsureBackup(modsRoot, r.FromPath, modName);
        }

        // The archives a rename moves away from are copied aside too. Left out, a failure put them
        // back from .bak: the author's file, wiping any earlier repair of it, or -- for an archive
        // an earlier repair had itself renamed, which has no .bak -- nothing at all, and the
        // module's MD_IMG archive was gone under both names.
        var snapshots = Snapshot(plan.Edits.Select(e => e.FullPath).Concat(plan.Renames.Select(r => r.FromPath)));
        var created = new List<string>();
        try
        {
            foreach (var e in plan.Edits)
            {
                if (!File.Exists(e.FullPath))
                {
                    created.Add(e.FullPath);
                    _createdByThisRun.Add(e.FullPath);
                }
                WriteReplacing(e.FullPath, e.Content);
            }
            foreach (var r in plan.Renames) { WriteReplacing(r.ToPath, r.Content); created.Add(r.ToPath); }
            foreach (var r in plan.Renames) File.Delete(r.FromPath);

            var after = ModuleTables.ReadMod(modDir, modsRoot).Where(r => r.Type == type).Select(r => r.Id).ToHashSet();
            if (!after.Contains(to) || after.Contains(from))
                throw new InvalidOperationException($"改写之后，'{modName}' 并未以 {IdTypes.Label(type)} #{to} 取代 #{from}。");
        }
        catch
        {
            // Created files first: a rename's new name is among them, and the old name comes back
            // from its copy above.
            foreach (var path in created) TryDelete(path);
            RollBackAndReport(snapshots);
            throw;
        }
        finally
        {
            DiscardSnapshots(snapshots);
        }
    }

    /// <summary>
    /// Copy each file aside so this one repair can be undone if a later step fails: every file the
    /// repair will rewrite, delete or rename away from. The copy is the file as it stands just
    /// before this repair -- not the .bak, which is the author's file from before the first repair
    /// and belongs to 还原备份 alone.
    /// </summary>
    private static List<(string Path, string Snapshot)> Snapshot(IEnumerable<string> fullPaths)
    {
        var taken = new List<(string, string)>();
        foreach (var path in fullPaths)
        {
            if (!File.Exists(path)) continue;
            var snapshot = path + ".rollback";
            File.Copy(path, snapshot, overwrite: true);
            taken.Add((path, snapshot));
        }
        return taken;
    }

    /// <returns>The files that could not be put back, each with why; empty when all went back.</returns>
    private static List<string> RollBack(List<(string Path, string Snapshot)> snapshots)
    {
        var failed = new List<string>();
        foreach (var (path, snapshot) in snapshots)
        {
            try { File.Copy(snapshot, path, overwrite: true); }
            catch (Exception ex) { failed.Add($"{path}: {ex.Message}"); }
        }
        return failed;
    }

    /// <summary>
    /// Put a failed repair's files back and say which could not be: the error that brought us here
    /// is still the one thrown, but a file left half-written must not go unmentioned.
    /// </summary>
    private void RollBackAndReport(List<(string Path, string Snapshot)> snapshots)
    {
        foreach (var (path, _) in snapshots) _rolledBackThisRepair.Add(path);
        foreach (var failure in RollBack(snapshots))
            Log?.Invoke($"[ERROR] 修复失败后未能放回：{failure}");
    }

    private static void DiscardSnapshots(List<(string Path, string Snapshot)> snapshots)
    {
        foreach (var (_, snapshot) in snapshots)
        {
            try { if (File.Exists(snapshot)) File.Delete(snapshot); }
            catch { }
        }
    }

    /// <summary>Every conflict of one mod, with that mod as the side that yields.</summary>
    public List<RepairRecord> RepairModConflicts(string modsRoot, string modName, List<ConflictDetail> conflicts,
                                                 InventoryFile inventory,
                                                 IReadOnlySet<string> knownObjectSetNames,
                                                 IReadOnlySet<string> protectedAgreed)
    {
        var requests = conflicts.Select(d => RepairRequest.From(modName, d)).ToList();
        return RepairAll(modsRoot, requests, inventory, knownObjectSetNames, protectedAgreed).Records;
    }

    /// <param name="result">
    /// The scan this report describes, when there is one. What it found about whole files -- paths
    /// several mods ship, entries whose file is missing, copies of the game's own files -- is not
    /// in the inventory, and it is what the user would send an author or keep for themselves.
    /// </param>
    public void WriteReport(string modsRoot, InventoryFile inventory, ScanResult? result = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"== GeneratedAt(UTC): {DateTime.UtcNow:O}");
        sb.AppendLine($"== ModsRoot: {modsRoot}");
        sb.AppendLine();

        foreach (var group in inventory.Entries.GroupBy(e => e.RelativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).FirstOrDefault() ?? "Unknown"))
        {
            sb.AppendLine($"[Mod: {group.Key}]");
            foreach (var e in group)
            {
                sb.AppendLine($"  - File: {e.RelativePath} ({e.DbKind})");
                sb.AppendLine($"    ObjectSetIds: {e.Ids.ObjectSetIds.Count}");
                sb.AppendLine($"    TextureIds: {e.Ids.TextureIds.Count}");
                sb.AppendLine($"    SpriteIds: {e.Ids.SpriteIds.Count}");
                if (!string.IsNullOrWhiteSpace(e.ParseError))
                    sb.AppendLine($"    Error: {e.ParseError}");
            }
            sb.AppendLine();
        }

        if (result != null) AppendFileFindings(sb, result);

        var historyPath = Path.Combine(modsRoot, "repair_history.log");
        if (File.Exists(historyPath))
        {
            sb.AppendLine("[Repairs]");
            foreach (var line in File.ReadLines(historyPath))
                sb.AppendLine($"  - {line}");
        }

        File.WriteAllText(Path.Combine(modsRoot, "mod_id_report.txt"), sb.ToString(), Encoding.UTF8);
    }

    /// <summary>The three file-level findings, in the same order the window shows them.</summary>
    private static void AppendFileFindings(StringBuilder sb, ScanResult result)
    {
        // Who loses what to whom, gathered per mod: one mod losing 127 files to one other is the
        // finding, not 127 separate lines with no name on them.
        var losses = new Dictionary<string, List<(string Path, string Winner)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var overlap in result.FileOverlaps)
        {
            if (overlap.HandledBy != null) continue;
            var winner = overlap.Versions.Count > 0 ? overlap.Versions[0].Mods.FirstOrDefault() ?? "" : "";
            for (int v = 1; v < overlap.Versions.Count; v++)
            {
                var version = overlap.Versions[v];
                if (version.Mods.Count == 0 || version.SameAsBaseGame) continue;
                foreach (var mod in version.Mods)
                {
                    if (!losses.TryGetValue(mod, out var mine)) losses[mod] = mine = new();
                    mine.Add((overlap.RelativePath, winner));
                }
            }
        }

        sb.AppendLine("[Files a mod ships that the game passes over]");
        foreach (var (mod, files) in losses.OrderByDescending(m => m.Value.Count))
        {
            var winners = files.Select(f => f.Winner).Where(w => w.Length > 0)
                               .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            sb.AppendLine($"[Mod: {mod}] {files.Count} files, taken by {string.Join(", ", winners)}");
            foreach (var folder in files.GroupBy(f => Path.GetDirectoryName(f.Path) ?? "")
                                        .OrderByDescending(g => g.Count()))
            {
                sb.AppendLine($"  - {folder.Key}: {folder.Count()}");
                foreach (var file in folder.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
                    sb.AppendLine($"      {Path.GetFileName(file.Path)}  <- {file.Winner}");
            }
        }
        sb.AppendLine();

        sb.AppendLine("[Entries naming a file nothing ships]");
        foreach (var group in result.MissingFiles.GroupBy(m => m.ModName, StringComparer.OrdinalIgnoreCase)
                                    .OrderByDescending(g => g.Count()))
        {
            sb.AppendLine($"[Mod: {group.Key}] {group.Count()}");
            foreach (var entry in group.OrderBy(m => m.FileName, StringComparer.OrdinalIgnoreCase))
            {
                var module = entry.ModuleId.HasValue
                    ? $"  (module {entry.ModuleId}{(entry.ModuleName != null ? " " + entry.ModuleName : "")})"
                    : "";
                var off = entry.InDisabledMod != null ? $"  (in disabled mod {entry.InDisabledMod})" : "";
                sb.AppendLine($"  - {entry.EntryName} -> {entry.FileName}{module}{off}");
            }
        }
        sb.AppendLine();

        sb.AppendLine("[Files identical to the game's own]");
        foreach (var group in result.VanillaReplacements.Where(v => v.SameAsBaseGameFile)
                                    .GroupBy(v => v.ModName, StringComparer.OrdinalIgnoreCase)
                                    .OrderByDescending(g => g.Count()))
        {
            sb.AppendLine($"[Mod: {group.Key}] {group.Count()}");
            foreach (var file in group.OrderBy(v => v.RelativePath, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"  - {file.RelativePath}");
        }
        sb.AppendLine();
    }

    /// <summary>One restorable backup: the original file, its .bak, and both timestamps.</summary>
    /// <remarks>
    /// RenamedTo is set when the repair moved the file to a new name: FullPath is then the original
    /// name, which does not exist until a restore puts the file back there.
    ///
    /// Archived is set for a backup EnsureBackup set aside as <name>.bak.<when>.old, which it does
    /// when the file changed under it -- reinstalling a mod is enough. Those were invisible here,
    /// so a mod reinstalled between two repairs had backups nothing could reach.
    /// </remarks>
    public sealed record BackupInfo(string RelativePath, string FullPath, string BackupPath,
                                    DateTime BackedUpUtc, DateTime CurrentUtc, long BackupSize,
                                    RepairFileState State, string ModName, int Changes,
                                    string? RenamedTo = null, bool Archived = false);

    /// <summary>
    /// The kind of the last thing repair_history.log records happening to each file. A file whose
    /// last line is a Restore was put back; one whose last line is a repair, with no backup and no
    /// state entry to check it against, is most likely still as the repair left it.
    /// </summary>
    private static Dictionary<string, string> LastTouchedBy(string modsRoot)
    {
        var last = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var log = Path.Combine(modsRoot, "repair_history.log");
        if (!File.Exists(log)) return last;

        try
        {
            foreach (var line in File.ReadLines(log))
            {
                string kind = "", file = "";
                var also = new List<string>();
                foreach (var field in line.Split('|'))
                {
                    var part = field.Trim();
                    if (part.StartsWith("Type=", StringComparison.Ordinal)) kind = part[5..].Trim();
                    else if (part.StartsWith("File=", StringComparison.Ordinal)) file = part[5..].Trim();
                    else if (part.StartsWith("AlsoRewrote=", StringComparison.Ordinal))
                        also.AddRange(part[12..].Split(';', StringSplitOptions.RemoveEmptyEntries)
                                                .Select(x => x.Trim()));
                }
                if (kind.Length == 0) continue;
                if (file.Length > 0) last[file] = kind;
                foreach (var extra in also) last[extra] = kind;
            }
        }
        catch
        {
            last.Clear();   // 读不全的历史不足以下判断
        }
        return last;
    }

    /// <summary>
    /// The files repair_history.log says this tool rewrote in these mods, and which of them no
    /// longer have a backup of any kind. A restore only ever puts back what it has a backup for,
    /// so a file in the second list is one the restore will quietly leave as the repair left it --
    /// which could leave an accessory table still renumbered while
    /// everything around it had gone back.
    /// </summary>
    /// <param name="Created">
    /// Files the repair brought into being. They have no backup because there was nothing to back
    /// up, and a restore deletes them rather than leaving them as they are -- so they are told
    /// apart from the ones that really cannot be put back.
    /// </param>
    public static (List<string> Changed, List<string> WithoutBackup, List<string> Unknown, List<string> Created) ChangedFiles(
        string modsRoot, IEnumerable<string> mods)
    {
        var wanted = new HashSet<string>(mods, StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        var without = new List<string>();
        var unknown = new List<string>();
        var created = new List<string>();
        var state = RepairStateStore.Load(modsRoot);
        var lastTouch = LastTouchedBy(modsRoot);

        foreach (var relative in FilesWeRepaired(modsRoot).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var cut = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            var mod = cut > 0 ? relative[..cut] : relative;
            if (!wanted.Contains(mod)) continue;

            var full = Path.Combine(modsRoot, relative);
            if (!File.Exists(full)) continue;     // 文件本身已经不在了，不是还原能管的事

            changed.Add(relative);

            var hasPlain = File.Exists(full + ".bak");
            var hasArchived = Directory.EnumerateFiles(Path.GetDirectoryName(full)!,
                                  Path.GetFileName(full) + ".bak.*.old").Any();
            if (hasPlain || hasArchived) continue;

            // Having no backup is the ordinary state of a file that was already put back: a
            // restore sends the .bak to the Recycle Bin, and reinstalling a mod takes the whole
            // folder with it. What is worth saying is narrower -- the file still holds what the
            // repair wrote, and there is nothing left to put it back with. A restored file has
            // no state entry at all, because RecordRestore removes it.
            var entry = RepairStateStore.Find(state, relative);
            if (entry == null || entry.RepairedHash.Length == 0)
            {
                // Nothing to check the file against. The history still says what happened to it
                // last: a Restore means it went back, anything else means a repair wrote it and
                // left neither a backup nor a fingerprint -- which previously made a module rename
                // impossible to undo.
                if (lastTouch.TryGetValue(relative, out var kind)
                    && !string.Equals(kind, "Restore", StringComparison.OrdinalIgnoreCase))
                    unknown.Add(relative);
                continue;
            }
            if (entry.CreatedByRepair)
            {
                created.Add(relative);
                continue;
            }
            if (RepairStateStore.Classify(modsRoot, entry) != RepairFileState.Repaired) continue;

            without.Add(relative);
        }
        return (changed, without, unknown, created);
    }

    /// <summary>
    /// Every .bak sitting next to a database under the mods root. EnsureBackup only ever
    /// writes one per file, so each of these is the state before the first repair touched it.
    /// </summary>
    /// <summary>
    /// The files this tool has rewritten, read back out of repair_history.log. Each line
    /// names the database it repaired and, when a texture moved, the archives that moved
    /// with it. If the log is missing the fall-back is the shape of the names we write,
    /// which is still narrower than "every .bak under the mods folder".
    /// </summary>
    private static HashSet<string> FilesWeRepaired(string modsRoot)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var log = Path.Combine(modsRoot, "repair_history.log");

        if (!File.Exists(log))
            return files;   // empty means "fall back below"

        try
        {
            foreach (var line in File.ReadLines(log))
            {
                foreach (var field in line.Split('|'))
                {
                    var part = field.Trim();
                    if (part.StartsWith("File=", StringComparison.Ordinal))
                        files.Add(part[5..].Trim());
                    else if (part.StartsWith("AlsoRewrote=", StringComparison.Ordinal))
                        foreach (var extra in part[12..].Split(';', StringSplitOptions.RemoveEmptyEntries))
                            files.Add(extra.Trim());
                }
            }
        }
        catch
        {
            files.Clear();
        }
        return files;
    }

    /// <summary>
    /// repair_history.log read back as data: which IDs each file had moved, and which archive
    /// was rewritten alongside which database. Both are needed to judge a backup taken before
    /// this tool started fingerprinting what it writes.
    /// </summary>
    private static (Dictionary<string, List<IdChange>> Changes, Dictionary<string, string> ArchiveOwner,
                    Dictionary<string, string> Renamed,
                    Dictionary<string, List<(string From, string To)>> SetRenames,
                    Dictionary<string, List<(int Id, string Was)>> ModuleRenames)
        ReadHistory(string modsRoot)
    {
        var changes = new Dictionary<string, List<IdChange>>(StringComparer.OrdinalIgnoreCase);
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The names a rename changed, kept against the database that holds them. Renamed= is also
        // turned into an archive path below, but that answers a different question: this one is
        // what a backup with no fingerprint is judged by, because a rename moves no number.
        var setRenames = new Dictionary<string, List<(string From, string To)>>(StringComparer.OrdinalIgnoreCase);
        var moduleRenames = new Dictionary<string, List<(int Id, string Was)>>(StringComparer.OrdinalIgnoreCase);
        // Where a renamed archive went, by the path it used to have. An object set rename is
        // logged as Renamed=MIKITM4003->MIKITM4804 against the database that holds it, and the
        // archive is named after the set and sits beside it: mikitm4003.farc became
        // mikitm4804.farc in that same folder.
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var log = Path.Combine(modsRoot, "repair_history.log");
        if (!File.Exists(log)) return (changes, owner, renamed, setRenames, moduleRenames);

        try
        {
            foreach (var line in File.ReadLines(log))
            {
                DbIdType? type = null;
                int? oldId = null, newId = null;
                string? file = null;
                string? setRename = null;
                string? wasNamed = null;
                var hasRenamedFile = false;
                var archives = new List<string>();

                foreach (var field in line.Split('|'))
                {
                    var part = field.Trim();
                    if (part.StartsWith("Type=", StringComparison.Ordinal)
                        && Enum.TryParse<DbIdType>(part[5..].Trim(), out var t)) type = t;
                    else if (part.StartsWith("OldId=", StringComparison.Ordinal)
                             && int.TryParse(part[6..].Trim(), out var o)) oldId = o;
                    else if (part.StartsWith("NewId=", StringComparison.Ordinal)
                             && int.TryParse(part[6..].Trim(), out var n)) newId = n;
                    else if (part.StartsWith("File=", StringComparison.Ordinal)) file = part[5..].Trim();
                    else if (part.StartsWith("Renamed=", StringComparison.Ordinal))
                        setRename = part[8..].Trim();
                    else if (part.StartsWith("Was=", StringComparison.Ordinal))
                        wasNamed = part[4..].Trim();
                    else if (part.StartsWith("AlsoRewrote=", StringComparison.Ordinal))
                        archives.AddRange(part[12..].Split(';', StringSplitOptions.RemoveEmptyEntries)
                                                    .Select(a => a.Trim()));
                    // Already a pair of paths, unlike Renamed= which holds object set names and
                    // has to have the folder worked out from File=.
                    else if (part.StartsWith("RenamedFile=", StringComparison.Ordinal))
                    {
                        var pair = part[12..].Split("->", StringSplitOptions.TrimEntries);
                        if (pair.Length == 2 && pair[0].Length > 0 && pair[1].Length > 0)
                        {
                            renamed[pair[0]] = pair[1];
                            hasRenamedFile = true;
                        }
                    }
                }

                // A rename line carries no numbers, so it has to be taken before the line is
                // judged incomplete and dropped.
                if (file != null && setRename != null)
                {
                    var sides = setRename.Split("->", StringSplitOptions.TrimEntries);
                    var folder = Path.GetDirectoryName(file);
                    if (sides.Length == 2 && sides[0].Length > 0 && sides[1].Length > 0 && folder != null)
                    {
                        if (!hasRenamedFile)
                        {
                            renamed[Path.Combine(folder, sides[0].ToLowerInvariant() + ".farc")] =
                                Path.Combine(folder, sides[1].ToLowerInvariant() + ".farc");
                        }
                        if (!setRenames.TryGetValue(file, out var pairs))
                            setRenames[file] = pairs = new List<(string, string)>();
                        pairs.Add((sides[0], sides[1]));
                    }
                }

                // A module rename logs the name the game showed before it, against the toml that
                // holds the name. The number is in OldId, which equals NewId for these lines.
                if (file != null && wasNamed is { Length: > 0 } && oldId != null)
                {
                    if (!moduleRenames.TryGetValue(file, out var was))
                        moduleRenames[file] = was = new List<(int, string)>();
                    was.Add((oldId.Value, wasNamed));
                }

                if (file == null || type == null || oldId == null || newId == null) continue;

                if (!changes.TryGetValue(file, out var list))
                    changes[file] = list = new List<IdChange>();
                list.Add(new IdChange(type.Value, oldId.Value, newId.Value));

                foreach (var archive in archives) owner[archive] = file;
            }
        }
        catch
        {
            // A half-readable log is no basis for a verdict; callers fall back to "stale".
            changes.Clear();
            owner.Clear();
            renamed.Clear();
            setRenames.Clear();
            moduleRenames.Clear();
        }

        return (changes, owner, renamed, setRenames, moduleRenames);
    }

    /// <summary>
    /// Judge a backup with no fingerprint by looking for the IDs the repair moved. If the file
    /// still holds the new ones, it is still the file we wrote. If the old ones are back, the
    /// repair is gone -- and matching the .bak byte for byte is what separates "someone
    /// restored it" from "something replaced it", which is what a mod update looks like.
    /// </summary>
    /// <summary>
    /// Whether a database carries some repair of ours -- not necessarily the last one. Against the
    /// backup, which is the author's file, every number it gained must be one we handed out and
    /// every number it lost must be one we moved, and it must have gained at least one. An earlier
    /// round passes even while it still holds numbers a later round went on to move. A mod update
    /// brings numbers of its own, so it does not.
    /// </summary>
    private static bool HoldsOurRepair(Dictionary<DbIdType, List<int>> now,
        Dictionary<DbIdType, List<int>>? original, List<IdChange> changes)
    {
        if (original == null) return false;
        var moved = changes.Select(c => (c.Type, c.OldId)).ToHashSet();
        var handedOut = changes.Select(c => (c.Type, c.NewId)).ToHashSet();
        bool gained = false;
        foreach (var (type, list) in now)
        {
            var before = original.TryGetValue(type, out var o) ? o.ToHashSet() : new HashSet<int>();
            var after = list.ToHashSet();
            foreach (var id in after.Except(before))
            {
                if (!handedOut.Contains((type, id))) return false;
                gained = true;
            }
            foreach (var id in before.Except(after))
                if (!moved.Contains((type, id))) return false;
        }
        return gained;
    }

    /// <summary>
    /// Whether an object set rename is still in the database: the new name present and the old one
    /// gone means the file is still what the repair wrote. Null when the bytes are not this kind of
    /// database, or when both names are there or neither is, which leaves the verdict to the caller.
    /// </summary>
    private static RepairFileState? ClassifyBySetName(string modsRoot, string relativePath,
                                                      string backupPath, (string From, string To) rename)
    {
        var full = Path.Combine(modsRoot, relativePath);
        byte[] bytes;
        try { bytes = File.ReadAllBytes(full); }
        catch { return RepairFileState.Unreadable; }
        if (ClassicObjectDatabase.TryRead(bytes) is not { } contents) return null;

        var names = contents.Sets.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasNew = names.Contains(rename.To);
        var hasOld = names.Contains(rename.From);
        if (hasNew && !hasOld) return RepairFileState.Repaired;
        if (hasOld && !hasNew)
            return File.Exists(backupPath) && SameBytes(full, backupPath)
                ? RepairFileState.Restored
                : RepairFileState.Replaced;
        return null;
    }

    /// <summary>
    /// Whether a module rename is still in mod_str_array.toml. The line reads
    /// module.<id> = "<name>", with an optional two-letter language prefix, and the
    /// repair put a suffix on that name -- so a name that still reads exactly what the game showed
    /// before means the repair is not in the file. Null when the line is not there at all.
    /// </summary>
    private static RepairFileState? ClassifyByModuleName(string modsRoot, string relativePath,
                                                         string backupPath, (int Id, string Was) rename)
    {
        var full = Path.Combine(modsRoot, relativePath);
        string text;
        try { text = File.ReadAllText(full); }
        catch { return RepairFileState.Unreadable; }

        var line = Regex.Match(text, @"(?m)^[ \t]*(?:[a-z]{2}\.)?module\." + rename.Id + @"[ \t]*=[ \t]*(.*?)[ \t]*$");
        if (!line.Success) return null;

        var now = line.Groups[1].Value.Trim().Trim('"');
        if (!now.Equals(rename.Was, StringComparison.Ordinal)) return RepairFileState.Repaired;
        return File.Exists(backupPath) && SameBytes(full, backupPath)
            ? RepairFileState.Restored
            : RepairFileState.Replaced;
    }

    private static RepairFileState ClassifyFromHistory(string modsRoot, string relativePath,
        List<IdChange> changes, string backupPath, ref DbParser? parser,
        List<(string From, string To)>? setRenames, List<(int Id, string Was)>? moduleRenames)
    {
        // A rename moved no number, so the numbers cannot answer for it: an object set rename logs
        // OldId=0 and NewId=0, a module rename logs the same number twice, and asking the file
        // whether it holds 0 lands on "some moved, some not" -- stale. What the rename did change
        // is a name, so that is what gets asked.
        if (setRenames is { Count: > 0 }
            && ClassifyBySetName(modsRoot, relativePath, backupPath, setRenames[^1]) is { } bySet)
            return bySet;
        if (moduleRenames is { Count: > 0 }
            && ClassifyByModuleName(modsRoot, relativePath, backupPath, moduleRenames[^1]) is { } byName)
            return byName;

        var ids = IdsOf(modsRoot, relativePath, ref parser);
        if (ids == null) return RepairFileState.Replaced;

        // Only the newest entry describes the file as it should be now. A file repaired, put
        // back and repaired again carries the same old ID in two records with different new
        // ones, and judging by all of them at once reads that as damage.
        var latest = changes[^1];
        var list = ids.TryGetValue(latest.Type, out var l) ? l : new List<int>();
        bool hasNew = list.Contains(latest.NewId);
        bool hasOld = list.Contains(latest.OldId);

        if (hasNew && !hasOld) return RepairFileState.Repaired;
        if (HoldsOurRepair(ids, IdsOf(modsRoot, backupPath, ref parser), changes)) return RepairFileState.Repaired;

        if (!hasNew && hasOld)
        {
            try
            {
                var full = Path.Combine(modsRoot, relativePath);
                if (File.Exists(backupPath)
                    && new FileInfo(full).Length == new FileInfo(backupPath).Length
                    && string.Equals(RepairStateStore.HashFile(full), RepairStateStore.HashFile(backupPath),
                                     StringComparison.OrdinalIgnoreCase))
                    return RepairFileState.Restored;
            }
            catch
            {
                // Unreadable means unprovable, which lands on the cautious answer below.
            }
            return RepairFileState.Replaced;
        }

        // Some moved, some not: nothing here is safe to act on.
        return RepairFileState.Replaced;
    }

    /// <summary>
    /// The IDs a database holds right now, read from the file itself. The scan's inventory is
    /// deliberately not used: it is only written when a scan runs, so after a repair it still
    /// reports the IDs the file had before -- which reads as "the repair is gone".
    /// </summary>
    private static Dictionary<DbIdType, List<int>>? IdsOf(string modsRoot, string relativePath,
        ref DbParser? parser)
    {
        // A costume table is text, not a database: its numbers are the item numbers per character.
        if (Path.GetFileName(relativePath).Contains("chritm_prop", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return CostumeItemTable.Read(Path.Combine(modsRoot, relativePath))
                    .GroupBy(i => i.Type)
                    .ToDictionary(g => g.Key, g => g.Select(i => i.No).ToList());
            }
            catch
            {
                return null;
            }
        }

        DbIdSets sets;
        try
        {
            parser ??= new DbParser();
            var outcome = parser.Parse(Path.Combine(modsRoot, relativePath));
            if (outcome.Kind == DbKind.Unknown) return null;
            sets = outcome.IdSets;
        }
        catch
        {
            return null;
        }

        return new Dictionary<DbIdType, List<int>>
        {
            [DbIdType.ObjectSet] = sets.ObjectSetIds,
            [DbIdType.Texture] = sets.TextureIds,
            [DbIdType.Sprite] = sets.SpriteIds
        };
    }

    /// <summary>
    /// Where the history recorded this file, when its mod folder has been renamed since the
    /// repair -- "Mod (2)" back to "Mod", say. Without this the backup drops out of the restore
    /// list while the file still carries the repair. Matched only when the old folder is gone,
    /// the path inside it is identical, one folder name extends the other, and exactly one
    /// recorded path fits; anything looser could offer back a backup from some other mod.
    /// </summary>
    private static string? RenamedFrom(string modsRoot, string rel, IEnumerable<string> recorded)
    {
        var (folder, inside) = SplitFolder(rel);
        if (folder.Length == 0) return null;

        string? match = null;
        foreach (var candidate in recorded)
        {
            var (oldFolder, oldInside) = SplitFolder(candidate);
            if (oldFolder.Length == 0 || oldFolder.Equals(folder, StringComparison.OrdinalIgnoreCase)) continue;
            if (!oldInside.Equals(inside, StringComparison.OrdinalIgnoreCase)) continue;
            if (!oldFolder.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                && !folder.StartsWith(oldFolder, StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(Path.Combine(modsRoot, oldFolder))) continue;
            if (match != null) return null;
            match = candidate;
        }
        return match;
    }

    /// <summary>The mod folder, and the rest of the path from its separator on.</summary>
    private static (string Folder, string Inside) SplitFolder(string rel)
    {
        var cut = rel.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        return cut <= 0 ? ("", rel) : (rel[..cut], rel[cut..]);
    }

    /// <summary>Names only a repair could have produced, for when the history log is gone.</summary>
    private static bool LooksLikeOurs(string original) =>
        original.EndsWith("_db.bin", StringComparison.OrdinalIgnoreCase) ||
        original.EndsWith(".farc", StringComparison.OrdinalIgnoreCase);

    /// <summary>The tail EnsureBackup appends when it sets an old backup aside: .bak.20260925-220632.old</summary>
    private static readonly System.Text.RegularExpressions.Regex ArchivedBackup =
        new(@"\.bak\.\d{8}-\d{6}\.old$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Every backup this tool can account for, each with a verdict on whether putting it back
    /// is still safe.
    /// </summary>
    public static List<BackupInfo> FindBackups(string modsRoot) =>
        FindBackups(modsRoot, StatBackupFile);

    private static (DateTime CreatedUtc, DateTime ModifiedUtc, long Size) StatBackupFile(string bak, string currentFile) =>
        (File.GetCreationTimeUtc(bak), File.GetLastWriteTimeUtc(currentFile), new FileInfo(bak).Length);

    internal static List<BackupInfo> FindBackups(
        string modsRoot,
        Func<string, string, (DateTime CreatedUtc, DateTime ModifiedUtc, long Size)> statBackup)
    {
        var found = new List<BackupInfo>();
        if (!Directory.Exists(modsRoot)) return found;

        var history = ReadHistory(modsRoot);
        DbParser? parser = null;

        // Only offer back what this tool actually wrote. A mods folder collects .bak files
        // from other tools -- skin_param editors leave a pile of them -- and restoring one of
        // those would overwrite a file no repair ever touched.
        var ours = FilesWeRepaired(modsRoot);
        var state = RepairStateStore.Load(modsRoot);

        // The plain .bak, plus the ones EnsureBackup set aside as <name>.bak.<when>.old. An
        // archived one is still the file as it stood before some repair; leaving it out of the
        // list is what made a mod reinstalled mid-way unrecoverable.
        var candidates = Directory.EnumerateFiles(modsRoot, "*.bak", SearchOption.AllDirectories)
            .Select(path => (Path: path, Archived: false))
            .Concat(Directory.EnumerateFiles(modsRoot, "*.old", SearchOption.AllDirectories)
                        .Where(path => ArchivedBackup.IsMatch(Path.GetFileName(path)))
                        .Select(path => (Path: path, Archived: true)));

        foreach (var (bak, archived) in candidates)
        {
            var original = archived
                ? bak[..(ArchivedBackup.Match(Path.GetFileName(bak)).Index + (bak.Length - Path.GetFileName(bak).Length))]
                : bak[..^4];
            var rel = Path.GetRelativePath(modsRoot, original);
            // A file a repair renamed is gone from its old name; its record says where it is.
            // When the record is gone -- an older repair, or a .bak archived away and written
            // afresh -- repair_history.log still named the rename, so ask it before giving up.
            // Dropping the backup silently can leave a mod half restored:
            // edited files go back, the renamed archives are never listed,
            // and the module ended up pointing at a costume its own item table no longer had.
            string? renamedTo = null;
            // The same answer as a path relative to the mods folder, which is what Classify takes.
            // It reads only this file's own record; a rename the history knew about and the record
            // did not left it looking under the old name and calling the file missing.
            string? movedTo = null;
            var lostTheTrail = false;
            if (!File.Exists(original))
            {
                var moved = RepairStateStore.Find(state, rel)?.RenamedTo;
                if (moved == null && history.Renamed.TryGetValue(rel, out var byHistory)
                    && File.Exists(Path.Combine(modsRoot, byHistory)))
                    moved = byHistory;

                if (moved != null && File.Exists(Path.Combine(modsRoot, moved)))
                {
                    movedTo = moved;
                    renamedTo = Path.Combine(modsRoot, moved);
                }
                else
                    lostTheTrail = true;
            }
            // The history names a file by the folder its mod had when it was repaired.
            var recordedAs = ours.Contains(rel) ? rel : RenamedFrom(modsRoot, rel, ours);
            var mine = ours.Count > 0 ? recordedAs != null : LooksLikeOurs(original);
            // An archive the history says a repair renamed is ours as surely as one named
            // on a File= line. Only the database is named there, so without this the backup
            // of every renamed model failed this test and was dropped before anything else
            // could look at it.
            if (!mine && history.Renamed.ContainsKey(rel)) mine = true;
            if (!mine) continue;
            recordedAs ??= rel;
            try
            {
                // Fingerprints are exact, so they win. Backups older than repair_state.json
                // have none, but repair_history.log recorded which IDs each repair moved and
                // the scan knows which IDs the file holds now, which answers the same question.
                var entry = RepairStateStore.Find(state, rel);
                RepairFileState fileState;
                if (entry != null && entry.RepairedHash.Length > 0)
                {
                    fileState = RepairStateStore.Classify(modsRoot, entry, movedTo);

                    // The fingerprint only knows the last repair. A file holding an earlier one of
                    // ours -- put back from a snapshot, say -- differs from it just as an update
                    // would, so ask the history before calling it stale.
                    if (fileState == RepairFileState.Replaced)
                    {
                        if (history.Changes.TryGetValue(recordedAs, out var all)
                            && IdsOf(modsRoot, rel, ref parser) is { } heldNow
                            && HoldsOurRepair(heldNow, IdsOf(modsRoot, rel + ".bak", ref parser), all))
                            fileState = RepairFileState.Repaired;
                        else if (history.ArchiveOwner.TryGetValue(recordedAs, out var dbOwner)
                                 && history.Changes.TryGetValue(dbOwner, out var dbChanges)
                                 && SplitFolder(rel).Folder + SplitFolder(dbOwner).Inside is var dbNow
                                 && IdsOf(modsRoot, dbNow, ref parser) is { } dbHeld
                                 && HoldsOurRepair(dbHeld, IdsOf(modsRoot, dbNow + ".bak", ref parser), dbChanges))
                            fileState = RepairFileState.Repaired;
                    }
                }
                else if (history.Changes.TryGetValue(recordedAs, out var changes))
                {
                    fileState = ClassifyFromHistory(modsRoot, rel, changes, bak, ref parser,
                                                    history.SetRenames.GetValueOrDefault(recordedAs),
                                                    history.ModuleRenames.GetValueOrDefault(recordedAs));
                }
                else if (history.ArchiveOwner.TryGetValue(recordedAs, out var owner)
                         && history.Changes.TryGetValue(owner, out var ownerChanges))
                {
                    // An archive is only ever rewritten as part of one database's repair, so it
                    // stands or falls with that database -- which now lives in this file's folder.
                    var ownerNow = SplitFolder(rel).Folder + SplitFolder(owner).Inside;
                    fileState = ClassifyFromHistory(modsRoot, ownerNow, ownerChanges,
                                                    Path.Combine(modsRoot, ownerNow) + ".bak", ref parser,
                                                    history.SetRenames.GetValueOrDefault(owner),
                                                    history.ModuleRenames.GetValueOrDefault(owner));
                }
                // A module rename logs Type=ModuleName, which is not one of the ID kinds, so the
                // line is dropped while the log is read and this file never reaches Changes at
                // all. Its own branch, then: the name the rename changed is the only thing that
                // can answer for mod_str_array.toml, which holds no numbers to read either.
                else if (history.ModuleRenames.TryGetValue(recordedAs, out var renamedNames)
                         && renamedNames.Count > 0)
                {
                    fileState = ClassifyByModuleName(modsRoot, rel, bak, renamedNames[^1])
                                ?? RepairFileState.Replaced;
                }
                else
                {
                    fileState = RepairFileState.Replaced;
                }

                // Whatever the content says, a backup whose file cannot be found is not something
                // to restore unasked: putting it back under the old name would leave the renamed
                // copy in place as well, and both would claim the same thing.
                if (lostTheTrail) fileState = RepairFileState.RenamedAway;

                // The mod is the first path segment, and how many repairs this file has seen
                // comes from the history -- an archive counts its database's, since it was
                // only ever rewritten as part of those.
                var modName = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                 .FirstOrDefault() ?? rel;
                var changeCount = history.Changes.TryGetValue(recordedAs, out var own) ? own.Count
                    : history.ArchiveOwner.TryGetValue(recordedAs, out var ownerOf)
                      && history.Changes.TryGetValue(ownerOf, out var viaOwner) ? viaOwner.Count
                    : 0;

                // When the backup was taken. A copy keeps the source's modified time, so that
                // one reads as the day the author made the file -- 2023 for most of them.
                var (createdUtc, modifiedUtc, size) = statBackup(bak, renamedTo ?? original);
                found.Add(new BackupInfo(
                    Path.GetRelativePath(modsRoot, original),
                    original,
                    bak,
                    createdUtc,
                    modifiedUtc,
                    size,
                    fileState,
                    modName,
                    changeCount,
                    renamedTo,
                    archived));
            }
            catch
            {
                var modName = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                 .FirstOrDefault() ?? rel;
                found.Add(new BackupInfo(
                    rel,
                    original,
                    bak,
                    DateTime.UnixEpoch,
                    DateTime.UnixEpoch,
                    0,
                    RepairFileState.Unreadable,
                    modName,
                    0,
                    renamedTo,
                    archived));
            }
        }

        // A file the repair brought into being has no .bak beside it, so the loop above cannot
        // see it. Left off the list it stays behind after the mod is restored, and the mod then
        // holds a file its author never shipped.
        var listed = found.Select(f => f.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var made in state.Entries.Where(e => e.CreatedByRepair))
        {
            if (!listed.Add(made.RelativePath)) continue;
            var full = Path.Combine(modsRoot, made.RelativePath);
            if (!File.Exists(full)) continue;
            found.Add(new BackupInfo(
                made.RelativePath, full, string.Empty, made.LastRepairUtc,
                File.GetLastWriteTimeUtc(full), 0, RepairFileState.Created,
                made.RelativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .FirstOrDefault() ?? made.RelativePath,
                made.Changes.Count));
        }

        // Files a repair rewrote with no backup left anywhere. They cannot be put back; what was
        // wrong is that they were invisible and disappeared from this
        // window.
        var lastTouch = LastTouchedBy(modsRoot);
        foreach (var rel in ours)
        {
            if (!listed.Add(rel)) continue;
            var full = Path.Combine(modsRoot, rel);
            if (!File.Exists(full)) continue;
            if (File.Exists(full + ".bak")) continue;

            var folder = Path.GetDirectoryName(full);
            if (folder != null
                && Directory.EnumerateFiles(folder, Path.GetFileName(full) + ".bak.*.old").Any()) continue;

            // A file already put back has no backup either, and that is the ordinary end of one.
            // A record the user cleared is the other ordinary end: it was listed, nothing could be
            // done with it, and they said so.
            if (lastTouch.TryGetValue(rel, out var kind)
                && (string.Equals(kind, "Restore", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kind, "RecordCleared", StringComparison.OrdinalIgnoreCase))) continue;

            found.Add(new BackupInfo(
                rel, full, string.Empty, default, File.GetLastWriteTimeUtc(full), 0,
                RepairFileState.NoBackup,
                rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).FirstOrDefault() ?? rel,
                history.Changes.TryGetValue(rel, out var seen) ? seen.Count : 0));
        }

        found.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        return found;
    }

    /// <summary>Whether Mega Mix+ is running; it holds the mod files open while it does.</summary>
    public static bool IsGameRunning()
    {
        try
        {
            var found = System.Diagnostics.Process.GetProcessesByName("DivaMegaMix");
            foreach (var p in found) p.Dispose();
            return found.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The folder each running Mega Mix+ was started from. Empty when none is running, and null
    /// when one is running but its folder cannot be told -- the caller refuses in that case.
    /// </summary>
    private static List<string>? RunningGameFolders()
    {
        List<System.Diagnostics.Process> found;
        try { found = System.Diagnostics.Process.GetProcessesByName("DivaMegaMix").ToList(); }
        // Unable to tell whether the game is running at all. Same answer as IsGameRunning gives
        // here: a repair is allowed, as it was before this check looked at folders.
        catch { return new List<string>(); }

        var folders = new List<string>();
        try
        {
            foreach (var p in found)
            {
                string? exe;
                // MainModule is unreadable for a process of another user or another bitness.
                try { exe = p.MainModule?.FileName; }
                catch { return null; }
                if (exe == null) return null;
                var dir = Path.GetDirectoryName(Path.GetFullPath(exe));
                if (dir == null) return null;
                folders.Add(dir.TrimEnd(Path.DirectorySeparatorChar));
            }
        }
        finally { foreach (var p in found) p.Dispose(); }
        return folders;
    }

    /// <summary>
    /// Refuse to write when the files in question are ones a running Mega Mix+ has open.
    ///
    /// The reason for the refusal is that the game keeps the mod files open, so a change it
    /// interrupts leaves a mod half-rewritten. That is true only of the folder the running game
    /// loads from. Another copy of the game, or a test's temporary folder, is not at risk, and
    /// refusing there stopped work that was never in danger.
    ///
    /// Premise: the folder the game loads mods from lies inside the folder holding
    /// DivaMegaMix.exe -- config.toml's `mods` key names it relative to that folder. A `mods`
    /// key pointing outside the game folder would not be recognised, and anything written there
    /// while the game runs could be caught half-written. If the game's folder cannot be read at
    /// all, nothing is written.
    /// </summary>
    private static void ThrowIfGameRunning(string modsRoot)
    {
        var folders = RunningGameFolders();
        if (folders == null) throw new GameRunningException();
        if (folders.Count == 0) return;

        var full = Path.GetFullPath(modsRoot).TrimEnd(Path.DirectorySeparatorChar);
        foreach (var game in folders)
            if (full.Equals(game, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(game + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new GameRunningException();
    }

    /// <summary>
    /// Put one mod's backups back -- every one of them, or none.
    ///
    /// A repair rewrites a database together with the models and tables that point into it, so
    /// restoring part of that set leaves the models naming numbers the database no longer holds.
    /// Each backup is first copied next to its file and checked byte for byte; the current files
    /// are then swapped out one by one, and if any swap fails -- a file the game has open, say --
    /// everything already swapped is put back. Only when every file matches its backup are the
    /// backups sent to the Recycle Bin, the numbers the repair took released, and the restore
    /// written to the history. Returns the files it kept back rather than deleted: a renamed
    /// file whose contents are not the ones this tool wrote is left where it is, because the
    /// record naming it may be pointing at something else entirely.
    /// </summary>
    /// <summary>What a restore of these mods comes to, before any of it happens.</summary>
    /// <param name="Taking">
    /// Every backup the restore has in hand, the later ones of a file included. They are what a
    /// tick covers and what the restore is handed, and they all go to the Recycle Bin at the end.
    /// </param>
    /// <param name="PuttingBack">
    /// One per file: the earliest backup of it, which is the file as it stood before the first
    /// repair touched it. This is the count to show anyone -- <c>Taking</c> counts backups, and a
    /// file with three of them is still one file going back.
    /// </param>
    /// <param name="NeedsHand">
    /// Backups whose file is no longer under the name they belong to, with nothing recording
    /// where it went. Reported, never restored.
    /// </param>
    public sealed record RestorePlan(IReadOnlyList<BackupInfo> Taking,
                                     IReadOnlyList<BackupInfo> PuttingBack,
                                     IReadOnlyList<BackupInfo> NeedsHand);

    /// <summary>
    /// Which backups a restore of these mods would touch, and which of them would actually be
    /// written back.
    ///
    /// One answer, for everyone who needs it: the list ticks the rows this returns, the
    /// confirmation counts them, and the restore is handed them. Working it out separately in
    /// the window is how rows that could not be ticked were restored anyway -- the window had
    /// learned to leave archived backups out and the restore had not.
    /// </summary>
    public static RestorePlan PlanRestore(IEnumerable<BackupInfo> backups, IEnumerable<string> mods)
    {
        var wanted = new HashSet<string>(mods, StringComparer.OrdinalIgnoreCase);
        var mine = backups.Where(b => wanted.Contains(b.ModName)).ToList();

        var needsHand = mine.Where(b => b.State == RepairFileState.RenamedAway).ToList();
        // NoBackup rows are on the list to be seen, never to be acted on: there is nothing to
        // write back. They stay out of Taking, so a tick never covers them.
        var taking = mine
            .Where(b => b.State is not (RepairFileState.RenamedAway or RepairFileState.NoBackup
                                        or RepairFileState.Unreadable))
            .ToList();
        var puttingBack = taking
            .GroupBy(b => b.FullPath, StringComparer.OrdinalIgnoreCase)
            .Select(sameFile => sameFile.OrderByDescending(ByBackupTime)
                                        .ThenByDescending(b => b.BackedUpUtc).First())
            .ToList();

        return new RestorePlan(taking, puttingBack, needsHand);
    }

    /// <summary>
    /// Whether one step of a file's record can be put back on that file alone: the repair that
    /// wrote it (IdChange.Repair) wrote no step on any other file of the mod, and rewrote no file
    /// of it without one. A step without a number was written before numbers existed, and which
    /// files its repair changed with it cannot be told, so it is not. Two things are asked on top,
    /// about how a step is put back rather than which files it spans: a Module, Customize or
    /// Costume change is only taken back whole (RevertModuleMove), and an ID change is replayed
    /// only on the database the ID lives in.
    ///
    /// This used to be worked out kind by kind, and every kind it was not taught -- an object set
    /// rename among them -- was taken for a change of one file.
    /// </summary>
    private static bool UndoableAlone(RepairStateFile state, RepairStateEntry entry, IdChange step)
    {
        if (step.Repair is not { } number) return false;
        if (step.Kind == RepairStepKind.IdMoved && IdTypes.IsModuleTable(step.Type)) return false;
        if (step.Kind == RepairStepKind.IdMoved
            && !FileNameMatchesType(entry.RenamedTo ?? entry.RelativePath, step.Type)) return false;
        return !state.Entries.Any(e => string.Equals(e.ModName, entry.ModName, StringComparison.OrdinalIgnoreCase)
                                       && ((!ReferenceEquals(e, entry) && e.Changes.Any(c => c.Repair == number))
                                           || (e.UnrecordedIn?.Contains(number) ?? false)));
    }

    private static string OldRecordMessage(string relativePath) =>
        $"'{relativePath}' 由旧版 DivaScanner 修复，不能按修复记录还原；.bak 已不存在，只能重新安装这个 mod。";

    private static string UnrecordedMessage(string relativePath) =>
        $"'{relativePath}' 的修复清单没有记下改动，不能按修复记录还原；.bak 已不存在，只能重新安装这个 mod。";

    /// <summary>
    /// The files of this mod that the repair which wrote <paramref name="step"/> changed with the
    /// same ID move. A step written before repair numbers existed is matched by the move alone; such
    /// a list is shown, never acted on (see CheckModuleMove).
    /// </summary>
    private static List<RepairStateEntry> ChangedTogether(RepairStateFile state, string modName, IdChange step) =>
        state.Entries
            .Where(e => string.Equals(e.ModName, modName, StringComparison.OrdinalIgnoreCase)
                        && e.Changes.Any(c => SameMove(c, step.Type, step.OldId, step.NewId)
                                              && (step.Repair == null || c.Repair == step.Repair)))
            .ToList();

    /// <summary>What the restore window's row menu offers for one file.</summary>
    public enum RevertOffer { None, ThisFile, WholeModuleMove }

    /// <summary>
    /// What 按修复记录还原 can do for this file: put its newest step back on it alone, take back
    /// the whole Module change that step belongs to, or nothing. The menu asks this, so it never
    /// offers what the engine would refuse.
    /// </summary>
    public RevertOffer RevertOfferFor(string modsRoot, string relativePath)
    {
        var state = State(modsRoot);
        var entry = RepairStateStore.Find(state, relativePath);
        if (entry is not { Changes.Count: > 0 }) return RevertOffer.None;
        if (RestoreBackupCovers(modsRoot, entry)) return RevertOffer.None;
        var newest = entry.Changes[^1];
        if (UndoableAlone(state, entry, newest))
        {
            try { PlanOneFile(modsRoot, state, entry, relativePath); }
            catch (InvalidOperationException) { return RevertOffer.None; }
            return RevertOffer.ThisFile;
        }
        if (newest.Kind != RepairStepKind.IdMoved || !IdTypes.IsModuleTable(newest.Type)) return RevertOffer.None;
        // The check RevertModuleMove makes before it writes, so the item is never offered where
        // it would be refused.
        try { CheckModuleMove(modsRoot, state, ModuleMoveOf(modsRoot, relativePath)!, relativePath); }
        catch (InvalidOperationException) { return RevertOffer.None; }
        return RevertOffer.WholeModuleMove;
    }

    /// <summary>
    /// Why 按修复记录还原 is not offered for a file whose .bak is gone, for the log when the menu
    /// leaves the item out. Null where it is offered, and where 还原备份 covers the file.
    /// </summary>
    public string? WhyNotByRecord(string modsRoot, string relativePath)
    {
        var state = State(modsRoot);
        var entry = RepairStateStore.Find(state, relativePath);
        if (entry is not { Changes.Count: > 0 } || RestoreBackupCovers(modsRoot, entry)) return null;
        if (RevertOfferFor(modsRoot, relativePath) != RevertOffer.None) return null;
        var newest = entry.Changes[^1];
        try
        {
            if (newest.Kind == RepairStepKind.IdMoved && IdTypes.IsModuleTable(newest.Type))
                CheckModuleMove(modsRoot, state, ModuleMoveOf(modsRoot, relativePath)!, relativePath);
            else
                PlanOneFile(modsRoot, state, entry, relativePath);
        }
        catch (InvalidOperationException ex) { return ex.Message; }
        return null;
    }

    /// <summary>
    /// Whether 还原备份 takes this file back to the version the author released: it still has its
    /// .bak, under the name it had when the backup was taken or the one a repair renamed it to, or
    /// a repair created it, which 还原备份 undoes by deleting it. 按修复记录还原 is only for a file
    /// this does not hold for -- its .bak reinstalled over, cleared by hand, never taken (so the
    /// menu does not offer both and silently overwrite via by-record on click).
    ///
    /// A created file was first left out, and taken for one whose .bak is gone: the engine offered
    /// to take back a Customize change by record while the restore window, which
    /// lists that mod_spr_db.bin as created, offered nothing -- two answers, and the one given to the
    /// user about what the menu would show was the engine's and wrong.
    /// </summary>
    private static bool RestoreBackupCovers(string modsRoot, RepairStateEntry entry) =>
        entry.CreatedByRepair
        || File.Exists(Path.Combine(modsRoot, entry.RelativePath) + ".bak")
        || (entry.RenamedTo != null && File.Exists(Path.Combine(modsRoot, entry.RenamedTo) + ".bak"));

    /// <summary>
    /// What 按修复记录还原这一个文件 would take off this file: where the steps it undoes start, and
    /// each of them, newest first, as the confirmation names it. Throws, saying why, when it would
    /// do nothing or could not do all of it. Asked by RevertOneFile before it writes, by
    /// RevertOfferFor before the menu offers the item, and by the confirmation before it asks --
    /// one answer, so the menu never offers what the engine refuses and the user is never asked
    /// about steps other than the ones that are taken off.
    /// </summary>
    private static (int FirstToUndo, List<string> Steps) PlanOneFile(
        string modsRoot, RepairStateFile state, RepairStateEntry entry, string relativePath)
    {
        if (entry.Changes.Count == 0)
            throw new InvalidOperationException($"'{relativePath}' 的修复记录里没有写下怎么还原。");
        if (entry.CreatedByRepair)
            throw new InvalidOperationException(
                $"'{relativePath}' 是修复新建的文件，作者发布时没有它。请用「还原备份」还原这个 mod，它会被删掉；" +
                "按修复记录还原只用于 .bak 已经没有了的文件。");
        if (RestoreBackupCovers(modsRoot, entry))
            throw new InvalidOperationException(
                $"'{relativePath}' 的 .bak 还在。请用「还原备份」把这个 mod 还原成作者发布时的版本；" +
                "按修复记录还原只用于 .bak 已经没有了的文件。");
        if (entry.UnrecordedIn is { Count: > 0 })
            throw new InvalidOperationException(UnrecordedMessage(relativePath));
        if (entry.Changes[^1].Repair == null)
            throw new InvalidOperationException(OldRecordMessage(relativePath));

        var says = RepairStateStore.Classify(modsRoot, entry);
        if (says == RepairFileState.Unreadable)
            throw new InvalidOperationException(
                $"'{relativePath}' 正被其它程序占用，读不出来，无法判断能否还原。" +
                "请关掉占用它的程序，再试一次。");
        if (says != RepairFileState.Repaired)
            throw new InvalidOperationException(
                $"'{relativePath}' 已不是本工具写下的那份（判定为 {says}），还原会覆盖别人的改动。");

        var removed = entry.Changes.FirstOrDefault(c => c.Kind == RepairStepKind.LinesRemoved);
        if (removed != null)
            throw new InvalidOperationException(
                $"'{relativePath}' 里有被删掉的表项（{removed.Text}），删掉的内容无法从记录里重建，只能用备份还原。");

        // Only the steps after the newest one that cannot be taken back alone are put back here;
        // that one, and what came before it, stay. See UndoableAlone.
        var lastMove = entry.Changes.FindLastIndex(c => !UndoableAlone(state, entry, c));
        if (lastMove == entry.Changes.Count - 1)
        {
            var move = entry.Changes[lastMove];
            var label = $"{IdTypes.Label(move.Type)} {move.OldId} → {move.NewId}";
            if (move.Kind != RepairStepKind.IdMoved)
                throw new InvalidOperationException(
                    $"'{relativePath}' 最近一次修复同时改了这个 mod 的好几个文件，单独还原这一个会和其余的对不上，" +
                    "按修复记录还原不了。");
            throw new InvalidOperationException(IdTypes.IsModuleTable(move.Type)
                ? $"'{relativePath}' 最近一次修复是 {label} 这次更换，它改了这个 mod 的好几个文件，只能整次还原：" +
                  $"在这一行上点右键，选「按修复记录还原 {label} 这次更换」。"
                : $"'{relativePath}' 最近一次修复是 {label} 这次更换，它同时改了这个 mod 的好几个文件，" +
                  "单独还原这一个会和其余的对不上，按修复记录也还原不了这种更换。");
        }
        var firstToUndo = lastMove + 1;

        var full = Path.Combine(modsRoot, entry.RenamedTo ?? relativePath);
        if (full.EndsWith("_obj_db.bin", StringComparison.OrdinalIgnoreCase)
            && entry.Changes.Any(c => c.Kind == RepairStepKind.SetRenamed))
            throw new InvalidOperationException(
                $"'{relativePath}' 里有 ObjectSet 改名，把它还原要连同模型档案一起改名，只能用备份还原整套。");

        // Every step is named before anything is written, and one that cannot be put back stops
        // all of them. It used to be passed over with 「这一步记得不全，跳过」 and then struck from
        // the record with the rest, so the file kept it and nothing said so any more.
        var steps = new List<string>();
        for (var i = entry.Changes.Count - 1; i >= firstToUndo; i--)
        {
            var step = entry.Changes[i];
            steps.Add(step.Kind switch
            {
                RepairStepKind.SetRenamed when step.From is { Length: > 0 } && step.To is { Length: > 0 }
                    => $"itm_tbl 里的 {step.To} → {step.From}",
                RepairStepKind.NameSuffixed when step.From is not null && step.To is not null
                    => $"Module 名 {step.OldId}「{step.To}」→「{step.From}」",
                RepairStepKind.IdMoved
                    => $"{IdTypes.Label(step.Type)} {step.NewId} → {step.OldId}",
                _ => throw new InvalidOperationException(
                    $"'{relativePath}' 的修复记录里有一步（{step.Kind}）没有写下足够的内容，" +
                    "按修复记录还原不了，一个文件都没有改动。")
            });
        }
        return (firstToUndo, steps);
    }

    /// <summary>
    /// The steps 按修复记录还原这一个文件 would take off this file, newest first, for the question
    /// asked before anything is written. Throws, saying why, where it would refuse.
    /// </summary>
    public List<string> RevertOneFilePreview(string modsRoot, string relativePath)
    {
        var state = State(modsRoot);
        var entry = RepairStateStore.Find(state, relativePath)
            ?? throw new InvalidOperationException($"'{relativePath}' 没有修复记录，无从还原。");
        return PlanOneFile(modsRoot, state, entry, relativePath).Steps;
    }

    /// <summary>
    /// One Module, Customize or Costume ID change, as repair_state.json holds it: every file that
    /// change rewrote, each where it is now and, for a renamed archive, the name it goes back to.
    /// </summary>
    public sealed record ModuleMove(string ModName, DbIdType Type, int OldId, int NewId,
                                    IReadOnlyList<(string Now, string? GoesBackTo)> Files, int? Repair);

    private static bool SameMove(IdChange c, DbIdType type, int oldId, int newId) =>
        c.Kind == RepairStepKind.IdMoved && c.Type == type && c.OldId == oldId && c.NewId == newId;

    /// <summary>
    /// The ID change this file's newest repair belongs to, when that is a Module, Customize or
    /// Costume change; null otherwise. The restore window asks it to decide what a row offers.
    /// </summary>
    public ModuleMove? ModuleMoveOf(string modsRoot, string relativePath)
    {
        var state = State(modsRoot);
        var entry = RepairStateStore.Find(state, relativePath);
        if (entry is not { Changes.Count: > 0 }) return null;
        var last = entry.Changes[^1];
        if (last.Kind != RepairStepKind.IdMoved || !IdTypes.IsModuleTable(last.Type)) return null;
        var files = ChangedTogether(state, entry.ModName, last)
            .OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(e => (e.RenamedTo ?? e.RelativePath, e.RenamedTo != null ? e.RelativePath : (string?)null))
            .ToList();
        return new ModuleMove(entry.ModName, last.Type, last.OldId, last.NewId, files, last.Repair);
    }

    /// <summary>
    /// Everything RevertModuleMove asks before it writes, and the menu before it offers the item:
    /// the change carries a repair number, every file it changed has a step of that number or is
    /// refused, each is still what this tool wrote with this change as its newest repair, and the
    /// definition table still holds the new ID. Returns the files of the change; throws, saying
    /// why, otherwise.
    /// </summary>
    private static List<RepairStateEntry> CheckModuleMove(string modsRoot, RepairStateFile state, ModuleMove move,
                                                          string relativePath)
    {
        var label = $"{IdTypes.Label(move.Type)} {move.OldId} → {move.NewId}";
        var modName = move.ModName;
        var modDir = Path.Combine(modsRoot, modName);
        if (move.Repair is not { } number)
            throw new InvalidOperationException(OldRecordMessage(relativePath));
        var newest = new IdChange(move.Type, move.OldId, move.NewId) { Repair = number };
        var entries = ChangedTogether(state, modName, newest);

        // A file the same repair rewrote with no step to put it back, or with a step of another
        // kind, would stay as the repair left it.
        var leftOver = state.Entries.FirstOrDefault(e =>
            string.Equals(e.ModName, modName, StringComparison.OrdinalIgnoreCase)
            && ((e.UnrecordedIn?.Contains(number) ?? false)
                || e.Changes.Any(c => c.Repair == number && !SameMove(c, move.Type, move.OldId, move.NewId))));
        if (leftOver != null)
            throw new InvalidOperationException(
                $"'{leftOver.RenamedTo ?? leftOver.RelativePath}' 也被 {label} 这次更换改写过，" +
                "修复清单里没有记下怎么把它改回去，这次更换按修复记录还原不了。");

        // By record only where a .bak is gone. A change whose files all still have theirs is taken
        // back by 还原备份; one where some do and some do not is taken back here, whole, since the
        // files without a .bak have no other way back and the change cannot be split.
        if (entries.All(e => RestoreBackupCovers(modsRoot, e)))
            throw new InvalidOperationException(
                $"{label} 这次更换改过的文件，「还原备份」都能还原（有 .bak，或者是修复新建的文件）。" +
                "请用「还原备份」把这个 mod 还原成作者发布时的版本；按修复记录还原只用于 .bak 已经没有了的文件。");

        foreach (var e in entries)
        {
            var says = RepairStateStore.Classify(modsRoot, e);
            if (says != RepairFileState.Repaired)
                throw new InvalidOperationException(
                    $"'{e.RenamedTo ?? e.RelativePath}' 已不是 DivaScanner 写下的那份（判定为 {says}），" +
                    $"{label} 这次更换不能按修复记录还原。请用 .bak 还原整个 mod。");
            if (!SameMove(e.Changes[^1], move.Type, move.OldId, move.NewId))
                throw new InvalidOperationException(
                    $"'{e.RenamedTo ?? e.RelativePath}' 在 {label} 这次更换之后又被修复过。" +
                    "请先按修复记录还原这个文件后来的那几次修复，再还原这次更换。");
        }

        var ids = ModuleTables.ReadMod(modDir, modsRoot).Where(r => r.Type == move.Type).Select(r => r.Id).ToHashSet();
        if (!ids.Contains(move.NewId) || ids.Contains(move.OldId))
            throw new InvalidOperationException(
                $"定义表里已经不是 {IdTypes.Label(move.Type)} {move.NewId}，{label} 这次更换只还原了一部分，" +
                "按修复记录还原不了。请用 .bak 还原整个 mod。");

        return entries;
    }

    /// <summary>
    /// Take back one Module, Customize or Costume ID change by its record, the whole of it at once:
    /// every file it rewrote, and every archive it renamed back to its old name. For a mod whose
    /// backups are gone. Nothing is written unless all of this holds first:
    /// each file is still byte for byte what this tool wrote, this change is each file's newest
    /// repair, the definition table still holds the new ID, and the change worked out backwards
    /// touches exactly the files recorded for it. Written through WriteModulePlan, the same place
    /// the change was written forwards.
    /// </summary>
    public List<string> RevertModuleMove(string modsRoot, string relativePath)
    {
        ThrowIfGameRunning(modsRoot);
        var move = ModuleMoveOf(modsRoot, relativePath)
            ?? throw new InvalidOperationException($"'{relativePath}' 最近一次修复不是 Module、Customize 或 Costume 的 ID 更换。");
        var label = $"{IdTypes.Label(move.Type)} {move.OldId} → {move.NewId}";
        var modName = move.ModName;
        var modDir = Path.Combine(modsRoot, modName);
        using var watch = Watching(modsRoot, modName);
        var state = State(modsRoot);
        var entries = CheckModuleMove(modsRoot, state, move, relativePath);

        // Worked out backwards from the files as they are, the way it was worked out forwards. No
        // sprite set is added: an entry the author never wrote must not appear in a restore.
        var plan = ModuleRenumber.Build(modDir, move.Type, move.NewId, move.OldId, null, Log);
        string Rel(string full) => Path.GetRelativePath(modsRoot, full);
        var planned = plan.Edits.Select(e => Rel(e.FullPath)).Concat(plan.Renames.Select(r => Rel(r.FromPath)))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recorded = entries.Select(e => e.RenamedTo ?? e.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!planned.SetEquals(recorded))
            throw new InvalidOperationException(
                $"按修复记录算出的还原要改 {string.Join("、", planned.OrderBy(f => f))}，" +
                $"和 {label} 这次更换记下的 {string.Join("、", recorded.OrderBy(f => f))} 对不上，" +
                "按修复记录还原不了。请用 .bak 还原整个 mod。");

        WriteModulePlan(modsRoot, modName, modDir, plan, move.Type, move.NewId, move.OldId, takeBackups: false);

        var done = new List<string>();
        foreach (var e in entries)
        {
            e.Changes.RemoveAt(e.Changes.Count - 1);
            var renamedBack = plan.Renames.FirstOrDefault(r =>
                string.Equals(Rel(r.FromPath), e.RenamedTo, StringComparison.OrdinalIgnoreCase));
            if (renamedBack != null)
            {
                var back = Rel(renamedBack.ToPath);
                done.Add($"{e.RenamedTo} → {Path.GetFileName(back)}");
                _revertedHere.Add(e.RenamedTo!);
                e.RenamedTo = string.Equals(back, e.RelativePath, StringComparison.OrdinalIgnoreCase) ? null : back;
            }
            else
            {
                done.Add(e.RelativePath);
            }
            _revertedHere.Add(e.RelativePath);
        }
        state.ReleaseAllocated(move.Type, move.NewId);
        _stateDirty = true;

        Note(modsRoot, $"Type=RevertedByRecord | Mod={modName} | Move={move.Type}:{move.OldId}->{move.NewId}" +
                       $" | Files={entries.Count} | Status=OK");
        Log?.Invoke($"[REVERT] {modName}: {label} 已整次还原，" + string.Join(" / ", done));
        return done;
    }

    /// <summary>
    /// Turn one file back by replaying what was done to it, instead of writing a backup over it.
    /// For a file whose backup is gone -- reinstalled over, cleared by hand, or never taken -- this
    /// is the only way left.
    ///
    /// It refuses unless the file is still byte for byte what this tool last wrote. The record says
    /// what was changed, not what the file looked like, so replaying it onto a file someone has
    /// edited since would write over their work with nothing afterwards to say so.
    ///
    /// Two kinds of step cannot be replayed and are refused before anything is written: a row taken
    /// out of a table, which no note about what it was called can rebuild, and an object set rename
    /// in the database that declares it, which has to carry the model archive with it and is only
    /// done as a set, by restoring the backups.
    ///
    /// Returns what it did, a line per step.
    /// </summary>
    public List<string> RevertOneFile(string modsRoot, string relativePath, InventoryFile inventory)
    {
        ThrowIfGameRunning(modsRoot);

        var modName = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                  .FirstOrDefault() ?? relativePath;
        using var watch = Watching(modsRoot, modName);

        var state = State(modsRoot);
        var entry = RepairStateStore.Find(state, relativePath)
            ?? throw new InvalidOperationException($"'{relativePath}' 没有修复记录，无从还原。");
        var (firstToUndo, _) = PlanOneFile(modsRoot, state, entry, relativePath);

        var full = Path.Combine(modsRoot, entry.RenamedTo ?? relativePath);
        var modDir = Path.Combine(modsRoot, modName);

        // No .bak is taken on this path. The file is here because its .bak was lost, and what is on
        // disk is the repaired version: backed up, it became a .bak that 还原备份 later put back as
        // the author's release. The copy below is what a failure
        // puts back.

        // All of this file's steps or none: each step writes the file, so one failing part way
        // left the earlier ones written and still listed, and the next try undid them twice.
        var snapshot = Snapshot(new[] { full });
        var done = new List<string>();
        try
        {
            // Newest first: the file holds the last step's result, so that is the one to take off.
            for (var i = entry.Changes.Count - 1; i >= firstToUndo; i--)
            {
                var step = entry.Changes[i];
                switch (step.Kind)
                {
                    case RepairStepKind.SetRenamed when step.From is { Length: > 0 } was
                                                     && step.To is { Length: > 0 } now:
                    {
                        var hits = CostumeItemTable.ReplaceObjectSetName(full, step.Type, now, was, Log);
                        done.Add($"itm_tbl 里 {hits} 处 {now} → {was}");
                        break;
                    }

                    case RepairStepKind.NameSuffixed when step.From is { } before && step.To is { } after:
                    {
                        var text = File.ReadAllText(full, Encoding.UTF8).TrimStart('﻿');
                        var back = text;
                        foreach (Match m in StrArrayModuleName.Matches(text))
                        {
                            if (!int.TryParse(m.Groups[3].Value, out var id) || id != step.OldId) continue;
                            if (m.Groups[4].Value != after) continue;
                            back = back.Replace(m.Value, m.Groups[1].Value + before + m.Groups[5].Value);
                        }
                        if (back == text) { done.Add($"Module 名 {step.OldId} 已经是「{before}」，未改动"); break; }
                        File.WriteAllText(full, back, new UTF8Encoding(false));
                        done.Add($"Module 名 {step.OldId}「{after}」→「{before}」");
                        break;
                    }

                    case RepairStepKind.IdMoved when IdTypes.IsCostumeItem(step.Type):
                    {
                        var hits = CostumeItemTable.ReplaceItemNumber(full, step.Type, step.NewId, step.OldId, Log);
                        done.Add($"{IdTypes.Label(step.Type)} {step.NewId} → {step.OldId}（{hits} 处）");
                        break;
                    }

                    case RepairStepKind.IdMoved:
                        _parser.ReplaceIdAndSave(full, step.Type, step.NewId, step.OldId);
                        done.Add($"{IdTypes.Label(step.Type)} {step.NewId} → {step.OldId}");
                        break;

                    default:
                        done.Add($"这一步记得不全，跳过（{step.Kind}）");
                        break;
                }
            }

        }
        catch
        {
            RollBackAndReport(snapshot);
            throw;
        }
        finally
        {
            DiscardSnapshots(snapshot);
        }

        entry.Changes.RemoveRange(firstToUndo, entry.Changes.Count - firstToUndo);
        if (firstToUndo > 0)
            done.Add($"更早的 {IdTypes.Label(entry.Changes[^1].Type)} {entry.Changes[^1].OldId} → {entry.Changes[^1].NewId} " +
                     "这次更换改了好几个文件，要在这一行的右键菜单里整次还原");
        _revertedHere.Add(relativePath);
        _stateDirty = true;

        Note(modsRoot, $"Type=RevertedByRecord | Mod={modName} | File={relativePath}" +
                       $" | Steps={done.Count} | Status=OK");
        Log?.Invoke($"[REVERT] {relativePath}: " + string.Join(" / ", done));
        return done;
    }

    /// <param name="files">The backups to put back, as PlanRestore chose them.</param>
    /// <param name="everyBackupOfTheMod">
    /// Every backup FindBackups listed for this mod, the ones PlanRestore set aside included.
    /// Required: PlanRestore leaves a file another program holds open out of what it hands back,
    /// so asking `files` whether one is locked could never find it, and the rest of the mod was
    /// restored around it without a word -- the database back to the author's, the archive still
    /// the repaired one.
    /// </param>
    public IReadOnlyList<string> RestoreMod(string modsRoot, IReadOnlyList<BackupInfo> files,
                                            IReadOnlyList<BackupInfo> everyBackupOfTheMod)
    {
        if (files.Count == 0) return Array.Empty<string>();
        ThrowIfGameRunning(modsRoot);
        // Read before anything moves: an unreadable record refuses the restore here, not after the
        // files are back and the record of them cannot be updated.
        State(modsRoot);

        // A file the repair created has no backup to put back, so undoing it is deleting it.
        // It is dealt with last, after every file that does have a backup is verified in place,
        // so a restore that fails part way through has deleted nothing.
        var everything = files;
        var modName = files[0].ModName;
        var created = files.Where(f => f.State == RepairFileState.Created).ToList();
        files = files.Where(f => f.State != RepairFileState.Created).ToList();

        // One file can have several backups: the plain .bak, plus the ones EnsureBackup set aside
        // as .bak.<when>.old when it re-backed-up a file it no longer recognised. Only one of
        // them can go back. Which one is PlanRestore's answer, the same one the window ticked
        // and counted -- staged under one .restoring path they overwrote each other, the first
        // swap consumed it and the second failed outright during a whole-mod restore.
        var plan = PlanRestore(files, files.Select(f => f.ModName));
        var spare = plan.Taking.Where(f => !plan.PuttingBack.Contains(f)).ToList();
        files = plan.PuttingBack;
        foreach (var later in spare)
            Note(modsRoot, $"Type=RestoreSkippedBackup | Mod={later.ModName}" +
                           $" | File={later.RelativePath} | Status=LaterBackupOfTheSameFile");

        // A file replaced since the repair -- a mod update, most likely -- would be dragged back to
        // the release before it. That is never what restoring means, so the whole mod is refused.
        var stale = files.FirstOrDefault(f => f.State is RepairFileState.Replaced or RepairFileState.Missing);
        if (stale != null)
            throw new InvalidOperationException(
                $"'{stale.RelativePath}' changed after the repair (most likely a mod update); restoring it would " +
                "put back the previous release, so this mod is not restored.");

        // Locked, not stale: nothing is known about it, and the write would fail anyway. Said
        // separately so the message names the condition that can be cleared by closing a program.
        // Asked of every backup of the mod: PlanRestore keeps a locked file out of what it hands
        // back, so asking `files` could never find one and the rest of the mod went back around it.
        var busy = everyBackupOfTheMod.FirstOrDefault(f => f.State == RepairFileState.Unreadable);
        if (busy != null)
            throw new InvalidOperationException(
                $"'{busy.RelativePath}' 正被其它程序占用，读不出来，无法判断能否还原。" +
                "请关掉占用它的程序，再还原这个 mod。");

        // A file no longer under its own name, with nothing saying where it went (RenamedAway), does
        // not stop the rest of the mod: PlanRestore leaves it out, the restore window counts it as
        // 需要手动确认 and says so. Previously this method
        // refused the whole mod over it while the window restored the rest -- two answers to one
        // question, and only the window's ever ran, since the refusal was asked of a list that
        // could not hold such a file.

        // What this restore is about to touch, written before anything moves. A restore that
        // half-finishes is otherwise only visible as a gap between the OK lines below and what
        // is on disk, which is what a post-mortem has to reconstruct by hand.
        Note(modsRoot, $"Type=RestoreStart | Mod={modName} | Files={everything.Count}" +
                       $" | Renamed={files.Count(f => f.RenamedTo != null)}");

        // A renamed file is swapped out from where it is now and the backup goes in under the name
        // it had, so "current" and "original" are different paths for those.
        var staged = new List<(BackupInfo Info, string Staged, string Aside)>();
        static string Current(BackupInfo f) => f.RenamedTo ?? f.FullPath;

        // A name made out of the file's path alone is the same name for everything aimed at that
        // path, so two rows for one file wrote over each other's staging copy and the second swap
        // failed with the first one's original already gone. One run, one tail.
        var run = Guid.NewGuid().ToString("N")[..8];

        try
        {
            foreach (var f in files)
            {
                if (f.RenamedTo != null && File.Exists(f.FullPath))
                    throw new IOException($"'{f.RelativePath}' 与它改名后的副本同时存在，请手动还原。");
                var stagedPath = $"{f.FullPath}.restoring.{run}";
                File.Copy(f.BackupPath, stagedPath, overwrite: true);
                if (!SameBytes(stagedPath, f.BackupPath))
                    throw new IOException($"'{f.RelativePath}.bak' 的副本与备份不一致。");
                staged.Add((f, stagedPath, $"{Current(f)}.restoring-old.{run}"));
            }
        }
        catch
        {
            foreach (var one in staged) TryDelete(one.Staged);
            throw;
        }

        var swapped = new List<(BackupInfo Info, string Staged, string Aside)>();
        try
        {
            foreach (var one in staged)
            {
                File.Move(Current(one.Info), one.Aside, overwrite: true);
                try
                {
                    File.Move(one.Staged, one.Info.FullPath);
                }
                catch
                {
                    File.Move(one.Aside, Current(one.Info), overwrite: true);
                    throw;
                }
                swapped.Add(one);
            }

            foreach (var one in swapped)
                if (!SameBytes(one.Info.FullPath, one.Info.BackupPath))
                    throw new IOException($"'{one.Info.RelativePath}' 还原后与备份不一致。");
        }
        catch
        {
            foreach (var one in swapped)
            {
                try
                {
                    if (one.Info.RenamedTo != null) File.Delete(one.Info.FullPath);
                    File.Move(one.Aside, Current(one.Info), overwrite: true);
                }
                catch { }
            }
            foreach (var one in staged) TryDelete(one.Staged);
            throw;
        }

        // Aside is whatever stood where the file lives now. For a file no repair renamed that is
        // simply the repaired copy at its own path, and deleting it is what restoring means. For
        // a renamed file the path came out of the RenamedTo record, and a wrong record would aim
        // this at a file the restore never touched -- so that one is deleted only when its
        // contents are the ones the repair itself wrote. Anything else is kept and reported.
        var kept = new List<string>();
        var state = State(modsRoot);
        foreach (var one in swapped)
        {
            if (one.Info.RenamedTo == null) { TryDelete(one.Aside); continue; }

            var written = RepairStateStore.Find(state, one.Info.RelativePath)?.RepairedHash ?? "";
            string actual;
            try { actual = RepairStateStore.HashFile(one.Aside); }
            catch { actual = ""; }

            if (written.Length > 0 && actual.Length > 0
                && string.Equals(written, actual, StringComparison.OrdinalIgnoreCase))
            {
                // Recoverable rather than gone: a rename record this restore trusted is exactly
                // the kind of thing worth being able to take back.
                SendToRecycleBin(one.Aside);
                continue;
            }

            var landed = one.Aside[..one.Aside.LastIndexOf(".restoring-old", StringComparison.Ordinal)];
            try { File.Move(one.Aside, landed, overwrite: true); } catch { landed = one.Aside; }
            kept.Add(Path.GetRelativePath(modsRoot, landed));
            Note(modsRoot, $"Type=RestoreKept | Mod={one.Info.ModName}" +
                           $" | File={Path.GetRelativePath(modsRoot, landed)} | Status=NotOurs");
        }

        // Every backup of a file that just went back is spent, the later ones included. They go
        // to the Recycle Bin rather than being deleted, so a restore that turns out to have put
        // back the wrong one is not the end of it.
        foreach (var f in everything.Where(f => f.BackupPath.Length > 0)) SendToRecycleBin(f.BackupPath);
        foreach (var one in created)
        {
            SendToRecycleBin(one.FullPath);
            Note(modsRoot, $"Type=RestoreDeleted | Mod={one.ModName} | File={one.RelativePath}" +
                           " | Status=CreatedByRepair");
        }
        RecordRestore(modsRoot, everything);
        Note(modsRoot, $"Type=RestoreDone | Mod={modName} | Files={everything.Count}" +
                       $" | Kept={kept.Count}");
        return kept;
    }

    /// <summary>
    /// Sorts one file's backups oldest first. EnsureBackup writes the time into the name when it
    /// sets a backup aside -- mod_obj_db.bin.bak.20260925-220632.old -- and the plain .bak is
    /// always the newest, so the name settles the order without reading the file system's
    /// creation time. That time is what copying or moving a mod folder throws away, and with
    /// every backup then claiming the same instant the order would be whatever the file system
    /// listed first, which is how the wrong version gets written back without a word.
    ///
    /// The restore takes the newest, which is this order reversed: a backup is set aside only
    /// when the file stopped being what this tool wrote, and the one taken after that is the
    /// baseline for the release actually installed. Putting an older one back would drop the
    /// previous release's file into the current one.
    /// </summary>
    private static string ByBackupTime(BackupInfo backup)
    {
        var match = ArchivedBackup.Match(Path.GetFileName(backup.BackupPath));
        return match.Success ? match.Value[5..^4] : "99999999-999999";
    }

    /// <summary>One line into repair_history.log. A record we cannot write is not worth failing for.</summary>
    private static void Note(string modsRoot, string line)
    {
        try
        {
            File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"),
                                new[] { $"UTC={DateTime.UtcNow:O} | {line}" });
        }
        catch { /* the history is a record, not the restore */ }
    }

    /// <summary>
    /// Mark the repair records that have no backup left as cleared, so they stop being listed.
    ///
    /// Nothing is deleted: a line goes into repair_history.log saying the record was cleared, and
    /// FindBackups passes over a file whose last line says that -- the same way it passes over one
    /// that was restored. The fingerprints in repair_state.json are left alone, so a file that
    /// still holds the repair can be turned back by its record afterwards.
    /// </summary>
    public static int ClearRecordsWithoutBackup(string modsRoot, IEnumerable<BackupInfo> backups)
    {
        ThrowIfGameRunning(modsRoot);
        int count = 0;
        foreach (var b in backups.Where(b => b.State == RepairFileState.NoBackup))
        {
            Note(modsRoot, $"Type=RecordCleared | Mod={b.ModName} | File={b.RelativePath} | Status=OK");
            count++;
        }
        return count;
    }

    /// <summary>
    /// Send stale backups -- ones whose file changed after the repair -- to the Recycle Bin. They
    /// cannot be restored, and left in place they keep the mod listed as if it could be.
    /// </summary>
    public static int DiscardStaleBackups(string modsRoot, IEnumerable<BackupInfo> backups)
    {
        ThrowIfGameRunning(modsRoot);
        int count = 0;
        foreach (var b in backups.Where(b => b.State is RepairFileState.Replaced or RepairFileState.Missing))
        {
            if (!File.Exists(b.BackupPath)) continue;
            SendToRecycleBin(b.BackupPath);
            // This is the one thing that takes a backup away without putting anything back, so
            // it says which.
            Note(modsRoot, $"Type=BackupDiscarded | Mod={b.ModName} | File={b.RelativePath}" +
                           $" | Backup={Path.GetFileName(b.BackupPath)} | Status=OK");
            count++;
        }
        return count;
    }

    private static bool SameBytes(string a, string b)
    {
        var fa = new FileInfo(a);
        var fb = new FileInfo(b);
        if (!fa.Exists || !fb.Exists || fa.Length != fb.Length) return false;
        using var sa = File.OpenRead(a);
        using var sb = File.OpenRead(b);
        var ba = new byte[1 << 16];
        var bb = new byte[1 << 16];
        while (true)
        {
            int na = sa.ReadAtLeast(ba, ba.Length, throwOnEndOfStream: false);
            int nb = sb.ReadAtLeast(bb, bb.Length, throwOnEndOfStream: false);
            if (na != nb) return false;
            if (na == 0) return true;
            if (!ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb))) return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct SHFILEOPSTRUCT64
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct SHFILEOPSTRUCT32
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SHFileOperation64(ref SHFILEOPSTRUCT64 lpFileOp);

    [System.Runtime.InteropServices.DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SHFileOperation32(ref SHFILEOPSTRUCT32 lpFileOp);

    internal static void SendToRecycleBin(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
            throw new FileNotFoundException($"找不到要移入回收站的文件：{full}", full);

        const uint FO_DELETE = 0x0003;
        const ushort FOF_SILENT = 0x0004;
        const ushort FOF_NOCONFIRMATION = 0x0010;
        const ushort FOF_ALLOWUNDO = 0x0040;
        const ushort FOF_NOERRORUI = 0x0400;
        const ushort flags = FOF_ALLOWUNDO | FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI;

        int rc;
        bool aborted;
        if (IntPtr.Size == 8)
        {
            var op = new SHFILEOPSTRUCT64 { wFunc = FO_DELETE, pFrom = full + "\0\0", fFlags = flags };
            rc = SHFileOperation64(ref op);
            aborted = op.fAnyOperationsAborted != 0;
        }
        else
        {
            var op = new SHFILEOPSTRUCT32 { wFunc = FO_DELETE, pFrom = full + "\0\0", fFlags = flags };
            rc = SHFileOperation32(ref op);
            aborted = op.fAnyOperationsAborted != 0;
        }

        if (rc != 0 || aborted)
            throw new IOException($"无法将 '{Path.GetFileName(full)}' 移入回收站（错误码 0x{rc:X}）。");
    }

    /// <summary>
    /// The files are back to what they were before any repair, so the records of what was written
    /// describe nothing: drop them, give back the numbers they took, and say so in the history.
    /// </summary>
    private void RecordRestore(string modsRoot, IReadOnlyList<BackupInfo> files)
    {
        try
        {
            var state = State(modsRoot);
            foreach (var f in files)
            {
                var entry = RepairStateStore.Find(state, f.RelativePath);
                if (entry == null) continue;
                foreach (var change in entry.Changes) state.ReleaseAllocated(change.Type, change.NewId);
                state.Entries.Remove(entry);
            }
            _stateDirty = true;
            SaveState();
        }
        catch (Exception ex)
        {
            // The files are restored; a record we could not update is not worth undoing that for.
            Log?.Invoke($"[RESTORE] 无法更新 {RepairStateStore.FileName}: {ex.Message}");
        }

        try
        {
            File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"),
                files.Select(f => $"UTC={DateTime.UtcNow:O} | Type=Restore | Mod={f.ModName} | File={f.RelativePath} | Status=OK"));
        }
        catch
        {
            // Same: the history is a record, not the restore.
        }
    }

    /// <summary>
    /// Back up the file only once; the .bak keeps the state before any repair.
    /// Returns the path to the backup file.
    /// </summary>
    private string EnsureBackup(string modsRoot, string fullPath, string modName)
    {
        var backupPath = fullPath + ".bak";
        var relativePath = Path.GetRelativePath(modsRoot, fullPath);
        var entry = RepairStateStore.GetOrAdd(State(modsRoot), relativePath, modName);

        // A file an earlier step of this run created has no version of the author's to keep. A
        // .bak of it would be offered back as if it were the mod's own, and the restore would put
        // that intermediate state back rather than delete the file.
        if (_createdByThisRun.Contains(fullPath) || entry.CreatedByRepair) return backupPath;

        // A .bak taken before a mod update describes a file that is no longer here. Restoring
        // it would drop the previous release's database into the updated mod, so set it aside
        // and back up what is actually on disk now. Only a recorded repair can go stale like
        // this; a .bak with no record is left exactly as it is.
        if (File.Exists(backupPath)
            && entry.RepairedHash.Length > 0
            && RepairStateStore.Classify(modsRoot, entry) == RepairFileState.Replaced)
        {
            var archived = $"{backupPath}.{DateTime.Now:yyyyMMdd-HHmmss}.old";
            File.Move(backupPath, archived, overwrite: true);
            Log?.Invoke($"[REPAIR] {relativePath} 在上次修复后被替换过（通常是 mod 更新），"
                        + $"旧备份重命名为 {Path.GetFileName(archived)}，改用当前文件重新备份");
            entry.Changes.Clear();
            entry.UnrecordedIn = null;
        }

        if (!File.Exists(backupPath))
        {
            File.Copy(fullPath, backupPath, overwrite: false);
            // The restore list shows this as the backup time; the copy would otherwise carry
            // whatever creation time the file system hands out, and the modified time is the source's.
            File.SetCreationTimeUtc(backupPath, DateTime.UtcNow);
        }

        RepairStateStore.RecordBackup(entry, backupPath);
        _stateDirty = true;
        return backupPath;
    }
}











