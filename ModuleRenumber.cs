using System.Text;
using System.Text.RegularExpressions;

namespace DivaScanner.WinForms;

/// <summary>
/// Everything that has to change for a mod's module, accessory or costume to move to another
/// number, worked out without touching the disk. <see cref="RepairEngine"/> backs the files up
/// and commits the plan.
///
/// A module number is written in more places than its table. The game builds the preview image's
/// name from it -- spr_sel_md6133cmn -- and looks that name up in the sprite database, then loads
/// the archive of the same name; the photo stamps are files named for it too. Sprites are found by
/// name, not by their numbers (one mod carries three different numbers for the same preview name),
/// so the names and file names move and every sprite number stays as it is.
///
/// The new number can have any number of digits. Text tables are rewritten and repacked; names
/// in the sprite database are renamed by <see cref="ClassicSpriteDatabase"/>, which leaves every
/// other byte where it was; a preview archive whose inner file name changes length is repacked.
/// </summary>
public static class ModuleRenumber
{
    /// <summary>A file rewritten where it is.</summary>
    public sealed record Edit(string FullPath, byte[] Content, int Changes);

    /// <summary>A file that moves to a new name, possibly with new content.</summary>
    public sealed record Rename(string FromPath, string ToPath, byte[] Content);

    public sealed record Plan(DbIdType Type, int OldId, int NewId, List<Edit> Edits, List<Rename> Renames, List<string> Notes);

    /// <summary>
    /// Where a sprite set this move has to add gets its database IDs. Passing null adds none,
    /// which is what undoing a move does: the files go back from their backups, and an entry the
    /// author never wrote must not appear in them.
    /// </summary>
    public sealed record SpriteSetIds(Func<uint> Next, Func<string, uint?> BaseSetIdOfFile);

    private static readonly RegexOptions Lines = RegexOptions.Multiline | RegexOptions.CultureInvariant;

    /// <summary>
    /// Numbers that appear in image names of this kind anywhere under the mods root -- module
    /// previews and stamps for a module, thumbnails for an accessory -- as files or as sprite
    /// database entries. A number some mod already ships an image for is not free even if no table
    /// claims it: that image would be served for the moved one.
    /// </summary>
    public static HashSet<int> NumbersInImageFileNames(string modsRoot, DbIdType type)
    {
        var taken = new HashSet<int>();
        var pattern = new Regex(type == DbIdType.Module
                ? @"^(?:spr_sel_md(?<n>\d+)cmn\.farc|stamp_md_sub_(?<n>\d+)_\d+\.tga(?:\.tga)?)$"
                : @"^spr_cmnitm_thmb(?<n>\d+)\.farc$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // A sprite database can name a preview whose archive is not there -- ReDux ships an entry for
        // SPR_SEL_MD1756CMN with no spr_sel_md1756cmn.farc. Moving a module onto 1756 would give
        // two mod entries that name, and the game would find either. Only the additive databases
        // count: the game's own spr_db (and mods' copies of it) carries hundreds of spare thumbnail
        // names, and ReDux's original accessories already sat on 32 of them without trouble.
        var inDatabase = new Regex(type == DbIdType.Module ? @"SPR_SEL_MD(\d+)CMN" : @"SPR_CMNITM_THMB(\d+)(?![0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        void CollectFromName(string text)
        {
            foreach (Match m in inDatabase.Matches(text))
                if (int.TryParse(m.Groups[1].Value, out var n)) taken.Add(n);
        }
        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        {
            foreach (var db in Directory.EnumerateFiles(modDir, "mod_spr_db*.bin", SearchOption.AllDirectories))
            {
                try
                {
                    var bytes = File.ReadAllBytes(db);
                    if (ClassicSpriteDatabase.TryReadNames(bytes) is { } classicNames)
                    {
                        foreach (var entry in classicNames) CollectFromName(entry.Text);
                        continue;
                    }
                    // Non-classic sprite database: parse structurally via MikuMikuLibrary rather than
                    // running a regex over raw bytes.
                    using var ms = new MemoryStream(bytes);
                    var parsed = MikuMikuLibrary.IO.BinaryFile.Load<MikuMikuLibrary.Databases.SpriteDatabase>(ms);
                    foreach (var set in parsed.SpriteSets)
                    {
                        if (!string.IsNullOrEmpty(set.Name)) CollectFromName(set.Name);
                        if (!string.IsNullOrEmpty(set.FileName)) CollectFromName(set.FileName);
                        foreach (var sp in set.Sprites)
                            if (!string.IsNullOrEmpty(sp.Name)) CollectFromName(sp.Name);
                        foreach (var tx in set.Textures)
                            if (!string.IsNullOrEmpty(tx.Name)) CollectFromName(tx.Name);
                    }
                }
                catch (Exception) { }
            }
            foreach (var file in ModFileCopies.Find(modDir, "2d", "*")
                         .Concat(ModFileCopies.FindUnder(modDir, "photo_print", "*")))
            {
                var m = pattern.Match(Path.GetFileName(file));
                if (!m.Success) continue;
                if (int.TryParse(m.Groups["n"].Value, out var n)) taken.Add(n);
            }
        }
        return taken;
    }

    /// <summary>
    /// Database IDs for new sprite sets, none of which any sprite database in the mods folder or the
    /// base game already carries. A set whose ID the base game also uses replaces that entry
    /// rather than adding one -- that is how a module pack can come to serve its own
    /// thumbnail for a base-game accessory -- so these start far above the base game's,
    /// which run to 4582.
    /// </summary>
    public static SpriteSetIds FreeSpriteIds(string modsRoot, IReadOnlyDictionary<DbIdType, HashSet<int>>? baseGameIds,
                                             IReadOnlyDictionary<string, int>? baseSetIdByFile)
    {
        var used = new HashSet<uint>();
        void Take(IEnumerable<int>? ids)
        {
            if (ids == null) return;
            foreach (var id in ids) used.Add(unchecked((uint)id));
        }
        if (baseGameIds != null)
        {
            Take(baseGameIds.TryGetValue(DbIdType.Sprite, out var sets) ? sets : null);
            Take(baseGameIds.TryGetValue(DbIdType.SpriteImage, out var pictures) ? pictures : null);
        }
        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        foreach (var db in Directory.EnumerateFiles(modDir, "*spr_db*.bin", SearchOption.AllDirectories))
        {
            try
            {
                // Both layouts are read: ClassicSpriteDatabase reads the one AddSet writes,
                // DbParser the one MikuMikuLibrary writes. An ID missed here is handed out twice,
                // causing multiple sprites to end up sharing the same IDs.
                if (ClassicSpriteDatabase.TryReadIds(File.ReadAllBytes(db)) is { } classic)
                    foreach (var id in classic) used.Add(id);
                var parsed = new DbParser().Parse(db);
                Take(parsed.IdSets.SpriteIds);
                Take(parsed.IdSets.SpriteImageIds);
            }
            catch (IOException) { }
        }

        uint next = 0x40000000;
        return new SpriteSetIds(
            () =>
            {
                while (!used.Add(next)) next++;
                return next++;
            },
            file => baseSetIdByFile != null && baseSetIdByFile.TryGetValue(file, out var id)
                ? unchecked((uint)id)
                : null);
    }

    /// <summary>
    /// The sprite set this number's thumbnail or preview really comes from, moved to the new
    /// number, or false when this mod has no such set.
    ///
    /// The game finds an accessory's thumbnail through the base game's sprite set for that number,
    /// by ID. A mod that takes that ID over can name the entry anything: e.g. a module pack
    /// holds the base game's entry for accessory X and names it SPR_CMNITM_THMBY, pointing at
    /// spr_cmnitm_thmbY.bin, which is also what the base game's own Y points at -- so the base
    /// game's accessory Y draws this mod's picture. Nothing in the mod says X, so the entry is
    /// found by that ID and renamed from whatever it says, and its ID is changed to one no database
    /// holds, which hands the base game's entry back.
    /// </summary>
    private static bool MoveSpriteSetByBaseId(string modDir, Plan plan, SpriteSetIds? ids,
                                              string baseFileName, string newSetName, string newStem)
    {
        if (ids == null) return false;
        var baseId = ids.BaseSetIdOfFile(baseFileName);
        if (baseId == null) return false;

        // Every copy of the database, not just the first one holding the entry. A mod may ship the
        // same database once per game language -- a multi-language mod ships nine mod_spr_db.bin --
        // and a copy left on the old number brings it back as soon as the game's language setting
        // changes to that copy's. See docs\diva-file-formats.md, "一个 mod 的同一类文件放了好几份
        // 时，读哪一份、写哪几份". The new ID is worked out once and written into every copy, so
        // copies that were identical files stay identical.
        var moved = false;
        uint? newSetId = null;
        var oldStems = new List<string>();
        foreach (var db in ModFileCopies.Find(modDir, "2d", "*spr_db*.bin"))
        {
            var existing = plan.Edits.FirstOrDefault(e => e.FullPath.Equals(db, StringComparison.OrdinalIgnoreCase));
            var bytes = existing?.Content ?? File.ReadAllBytes(db);
            var sets = ClassicSpriteDatabase.TryReadSets(bytes);
            var entry = sets?.FirstOrDefault(s => s.Id == baseId.Value);
            if (entry == null) continue;
            // Already named for the new number: nothing of this kind left to do in this copy.
            if (entry.FileName.Equals(newStem + ".bin", StringComparison.OrdinalIgnoreCase)) { moved = true; continue; }

            string Core(string s) => s.StartsWith("SPR_", StringComparison.Ordinal) ? s["SPR_".Length..] : s;
            var oldCore = Core(entry.Name);
            var newCore = Core(newSetName);
            var oldFile = entry.FileName;
            var newFile = newStem + ".bin";
            var (renamed, changed) = ClassicSpriteDatabase.Rename(bytes, n =>
                n.Equals(oldFile, StringComparison.OrdinalIgnoreCase) ? newFile
                : oldCore.Length > 0 && n.Contains(oldCore, StringComparison.Ordinal) ? n.Replace(oldCore, newCore)
                : n);
            if (changed == 0) continue;

            newSetId ??= ids.Next();
            var reidentified = ClassicSpriteDatabase.ChangeSetId(renamed, baseId.Value, newSetId.Value);
            if (existing != null) plan.Edits.Remove(existing);
            plan.Edits.Add(new Edit(db, reidentified, changed + 1 + (existing?.Changes ?? 0)));
            if (!moved)
                plan.Notes.Add($"{entry.Name} 是游戏本体为该 ID 准备的 sprite set（ID {baseId.Value}），"
                               + $"改名为 {newSetName}、指向 {newFile}，并换用新的 ID，游戏本体那一条因此恢复原样。");
            moved = true;

            var oldStem = Path.GetFileNameWithoutExtension(oldFile);
            if (!oldStems.Contains(oldStem, StringComparer.OrdinalIgnoreCase)) oldStems.Add(oldStem);
        }
        foreach (var stem in oldStems) RenameArchives(modDir, plan, stem, newStem);
        return moved;
    }

    /// <summary>
    /// A sprite set for the new number, added to the mod's own sprite database when nothing names
    /// the archive the move has just renamed.
    ///
    /// A mod may ship no sprite database at all: its thumbnails worked because the base
    /// game's database already had entries for those IDs naming spr_cmnitm_thmb<id>.bin and so on,
    /// and the mod won those paths. Moved to a number the base game has no entry for, the archive
    /// is there and nothing asks for it, so the thumbnail goes blank unless a set is added.
    /// The entry names what the archive really holds, read from the archive itself,
    /// because the pictures inside keep the names their author gave them.
    /// </summary>
    private static void EnsureSpriteSet(string modDir, Plan plan, string setName, string stem, SpriteSetIds? ids)
    {
        if (ids == null) return;
        var fileName = stem + ".bin";

        // Which copies still need the entry. Asking whether any copy has it and stopping there was
        // wrong: a mod ships the same database once per game language, and the copy that has it may
        // not be one the game reads. Each copy is judged on its own, and the entry goes into every
        // one that lacks it -- see docs\diva-file-formats.md, "一个 mod 的同一类文件放了好几份时，
        // 读哪一份、写哪几份".
        //
        // Only the mod_ forms are written to: a database without that prefix replaces the game's
        // own whole file on its path, so adding to it would make this mod answer for everything the
        // game had there. A mod shipping both shapes can end up with the entry twice, once in each,
        // which costs an ID and nothing else.
        var databases = ModFileCopies.Find(modDir, "2d", "*spr_db*.bin");
        var targets = new List<string>();
        var anyMerging = false;
        foreach (var db in databases)
        {
            if (!Path.GetFileName(db).StartsWith("mod_", StringComparison.OrdinalIgnoreCase)) continue;
            anyMerging = true;
            var edited = plan.Edits.FirstOrDefault(e => e.FullPath.Equals(db, StringComparison.OrdinalIgnoreCase));
            var sets = edited != null
                ? SpriteSetContents.ReadDatabase(edited.Content)
                : SpriteSetContents.ReadDatabase(db);
            if (sets.Any(s => s.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase))) continue;
            targets.Add(db);
        }
        if (targets.Count == 0 && anyMerging) return;

        // The archive under its new name, from this move or from the folder.
        var renamed = plan.Renames.FirstOrDefault(r =>
            Path.GetFileName(r.ToPath).Equals(stem + ".farc", StringComparison.OrdinalIgnoreCase));
        byte[] archive;
        string archiveName;
        if (renamed != null)
        {
            archive = renamed.Content;
            archiveName = renamed.ToPath;
        }
        else
        {
            var onDisk = ModFileCopies.Find(modDir, "2d", stem + ".farc").FirstOrDefault();
            // No archive for this number: no picture to describe, and nothing to add.
            if (onDisk == null) return;
            archive = File.ReadAllBytes(onDisk);
            archiveName = onDisk;
        }

        var contents = SpriteSetContents.ReadArchiveContents(archive, archiveName)
            ?? throw new InvalidOperationException($"'{archiveName}' 无法读取，因此无法为它写入 sprite set 条目。");
        if (contents.Sprites.Count == 0)
            throw new InvalidOperationException($"'{archiveName}' 里没有图，因此无法为它写入 sprite set 条目。");

        // SPR_CMNITM_THMB829_ITM_IMG for a picture, SPRTEX_CMNITM_THMB829_MERGE_BC5COMP_0 for a
        // texture: the set's own name, with SPR_ turned into SPRTEX_ for textures.
        var texturePrefix = setName.StartsWith("SPR_", StringComparison.Ordinal)
            ? "SPRTEX_" + setName["SPR_".Length..]
            : setName;
        var pictures = new List<ClassicSpriteDatabase.NewSprite>();
        foreach (var name in contents.Sprites)
            pictures.Add(new ClassicSpriteDatabase.NewSprite(ids.Next(), setName + "_" + name, false));
        foreach (var name in contents.Textures)
            pictures.Add(new ClassicSpriteDatabase.NewSprite(ids.Next(), texturePrefix + "_" + name, true));

        // The same entry, with the same IDs, into every copy that lacks it; with no mod_ form at
        // all, a new mod_spr_db.bin beside the archive it describes.
        var newSet = new ClassicSpriteDatabase.NewSet(ids.Next(), setName, fileName, pictures);
        if (targets.Count == 0) targets.Add(Path.Combine(Path.GetDirectoryName(archiveName)!, "mod_spr_db.bin"));
        foreach (var target in targets)
        {
            var before = plan.Edits.FirstOrDefault(e => e.FullPath.Equals(target, StringComparison.OrdinalIgnoreCase));
            var bytes = before?.Content
                        ?? (File.Exists(target) ? File.ReadAllBytes(target) : ClassicSpriteDatabase.Empty());
            var result = ClassicSpriteDatabase.AddSet(bytes, newSet);
            if (before != null) plan.Edits.Remove(before);
            plan.Edits.Add(new Edit(target, result, (before?.Changes ?? 0) + 1));
        }
        plan.Notes.Add($"为 {setName} 写入 sprite set 条目，指向 {fileName}。");
    }

    /// <param name="movedOthers">
    /// Numbers of the other kind (accessories for a module, modules for an accessory) that are the
    /// result of an earlier move in this mod. See <see cref="PlanNameSlots"/>.
    /// </param>
    public static Plan Build(string modDir, DbIdType type, int oldId, int newId, SpriteSetIds? spriteSetIds,
        Action<string>? log = null, IReadOnlySet<int>? movedOthers = null)
    {
        var plan = new Plan(type, oldId, newId, new List<Edit>(), new List<Rename>(), new List<string>());
        if (type == DbIdType.Module) PlanModule(modDir, oldId, newId, plan, log, movedOthers, spriteSetIds);
        else if (type == DbIdType.Customize) PlanCustomize(modDir, oldId, newId, plan, log, movedOthers, spriteSetIds);
        else if (IdTypes.IsCostume(type)) PlanCostume(modDir, type, oldId, newId, plan, log);
        else throw new InvalidOperationException($"{type} 不是 Module、Customize 或 Costume 的 ID。");

        foreach (var r in plan.Renames)
            if (File.Exists(r.ToPath))
                throw new InvalidOperationException($"'{r.ToPath}' 已存在，'{Path.GetFileName(r.FromPath)}' 无法移到该名字。");
        return plan;
    }

    // ------------------------------------------------------------------ module

    private static void PlanModule(string modDir, int oldId, int newId, Plan plan, Action<string>? log,
                                   IReadOnlySet<int>? movedOthers, SpriteSetIds? spriteSetIds)
    {
        var tableHits = RewriteTables(modDir, new[] { "mod_gm_module_tbl" }, plan,
            $@"^(module\.\d+\.id[ \t]*=[ \t]*){oldId}([ \t]*\r?)$", newId, log);
        if (tableHits == 0)
            throw new InvalidOperationException(ReplacesWholeTable(modDir, "gm_module_tbl")
                ? $"Module {oldId} is in a table that replaces the game's whole module table; moving it would take a vanilla module away."
                : $"Module {oldId} is not in this mod's module table.");

        RewriteTables(modDir, new[] { "mod_gm_customize_item_tbl" }, plan,
            $@"^(cstm_item\.\d+\.bind_module[ \t]*=[ \t]*){oldId}([ \t]*\r?)$", newId, log);
        RewriteLooseText(modDir, "lang2", "*str_array*.toml", plan,
            $@"^([ \t]*(?:[a-z]{{2}}\.)?module\.){oldId}([ \t]*=)", newId);
        PlanNameSlots(modDir, DbIdType.Module, oldId, newId, plan, movedOthers);
        RewriteLooseText(modDir, "", "*pv_db*.txt", plan,
            $@"^(pv_\d+\.auth_replace_by_module\.\d+\.module_id[ \t]*=[ \t]*){oldId}([ \t]*\r?)$", newId);
        // These files often sit at the mod's root rather than in rom, and what reads
        // them there is unclear, so this one is still searched for everywhere.
        RewriteLooseText(modDir, null, "*module_pose_tbl*.toml", plan,
            $@"^([ \t]*){oldId}([ \t]*=)", newId);

        // The entry found by the base game's ID for this number first: a mod may hold it under a
        // name that says nothing about this number at all.
        if (!MoveSpriteSetByBaseId(modDir, plan, spriteSetIds, $"spr_sel_md{oldId}cmn.bin",
                                   $"SPR_SEL_MD{newId}CMN", $"spr_sel_md{newId}cmn"))
        {
            PatchSpriteNames(modDir, plan, new Regex($@"(?<=SPR_SEL_MD|SPRTEX_SEL_MD|spr_sel_md){oldId}(?=CMN|cmn)"), newId.ToString());
            RenameArchives(modDir, plan, $"spr_sel_md{oldId}cmn", $"spr_sel_md{newId}cmn");
        }
        EnsureSpriteSet(modDir, plan, $"SPR_SEL_MD{newId}CMN", $"spr_sel_md{newId}cmn", spriteSetIds);

        var stamp = new Regex($@"^stamp_md_sub_{oldId}(_\d+\.tga(?:\.tga)?)$", RegexOptions.IgnoreCase);
        foreach (var file in ModFileCopies.FindUnder(modDir, "photo_print", "*"))
        {
            var m = stamp.Match(Path.GetFileName(file));
            if (!m.Success) continue;
            plan.Renames.Add(new Rename(file, Path.Combine(Path.GetDirectoryName(file)!, $"stamp_md_sub_{newId}{m.Groups[1].Value}"),
                                        File.ReadAllBytes(file)));
        }
    }

    // ------------------------------------------------------------------ accessory

    private static void PlanCustomize(string modDir, int oldId, int newId, Plan plan, Action<string>? log,
                                      IReadOnlySet<int>? movedOthers, SpriteSetIds? spriteSetIds)
    {
        var tableHits = RewriteTables(modDir, new[] { "mod_gm_customize_item_tbl" }, plan,
            $@"^(cstm_item\.\d+\.id[ \t]*=[ \t]*){oldId}([ \t]*\r?)$", newId, log);
        if (tableHits == 0)
            throw new InvalidOperationException(ReplacesWholeTable(modDir, "gm_customize_item_tbl")
                ? $"Accessory {oldId} is in a table that replaces the game's whole accessory table; moving it would take a vanilla accessory away."
                : $"Accessory {oldId} is not in this mod's accessory table.");

        RewriteLooseText(modDir, "lang2", "*str_array*.toml", plan,
            $@"^([ \t]*(?:[a-z]{{2}}\.)?customize\.){oldId}([ \t]*=)", newId);
        PlanNameSlots(modDir, DbIdType.Customize, oldId, newId, plan, movedOthers);
        if (!MoveSpriteSetByBaseId(modDir, plan, spriteSetIds, $"spr_cmnitm_thmb{oldId}.bin",
                                   $"SPR_CMNITM_THMB{newId}", $"spr_cmnitm_thmb{newId}"))
        {
            PatchSpriteNames(modDir, plan, new Regex($@"(?<=SPR_CMNITM_THMB|SPRTEX_CMNITM_THMB|spr_cmnitm_thmb){oldId}(?![0-9])"), newId.ToString());
            RenameArchives(modDir, plan, $"spr_cmnitm_thmb{oldId}", $"spr_cmnitm_thmb{newId}");
        }
        EnsureSpriteSet(modDir, plan, $"SPR_CMNITM_THMB{newId}", $"spr_cmnitm_thmb{newId}", spriteSetIds);
    }

    // ------------------------------------------------------------------ costume

    private static readonly (string Chara, DbIdType Costume)[] Characters =
    {
        ("MIKU", DbIdType.CostumeMiku), ("RIN", DbIdType.CostumeRin), ("LEN", DbIdType.CostumeLen),
        ("LUKA", DbIdType.CostumeLuka), ("MEIKO", DbIdType.CostumeMeiko), ("KAITO", DbIdType.CostumeKaito),
        ("HAKU", DbIdType.CostumeHaku), ("NERU", DbIdType.CostumeNeru), ("SAKINE", DbIdType.CostumeSakine),
        ("TETO", DbIdType.CostumeTeto)
    };

    private static void PlanCostume(string modDir, DbIdType type, int oldId, int newId, Plan plan, Action<string>? log)
    {
        var archives = CostumeItemTable.ArchivesInMod(modDir);
        if (archives.Count == 0) throw new InvalidOperationException("该 mod 没有 itm_tbl。");
        var table = IdTypes.TableOfCostumeItemType(DbIdType.ItemMiku + (type - DbIdType.CostumeMiku));

        var cosLine = new Regex($@"^(cos\.\d+\.id[ \t]*=[ \t]*){oldId}([ \t]*\r?)$", Lines);
        int hits = 0;
        foreach (var archive in archives)
            hits += RewriteArchive(archive, plan, entryName => entryName.Equals(table, StringComparison.OrdinalIgnoreCase),
                cosLine, newId.ToString(), log);
        if (hits == 0) throw new InvalidOperationException($"{table} 中没有 Costume {oldId}。");

        // A module dresses costume N as COS_(N+1), a rule every module in this collection follows.
        // Only this character's modules name this character's costumes.
        var chara = Characters.First(c => c.Costume == type).Chara;
        var moduleArchives = ModFileCopies.Find(modDir, "", "mod_gm_module_tbl.farc");
        if (moduleArchives.Count == 0) return;
        int moved = 0;
        foreach (var moduleArchive in moduleArchives)
        {
            var bytes = File.ReadAllBytes(moduleArchive);
            var (magic, entries) = ObjectSetEditor.ReadHeader(bytes, moduleArchive);
            var indexes = new HashSet<string>();
            foreach (var e in entries)
                foreach (Match m in new Regex(@"^module\.(\d+)\.chara[ \t]*=[ \t]*(\S+)", Lines).Matches(Encoding.UTF8.GetString(ObjectSetEditor.Extract(bytes, magic, e))))
                    if (m.Groups[2].Value.Equals(chara, StringComparison.OrdinalIgnoreCase)) indexes.Add(m.Groups[1].Value);
            if (indexes.Count == 0) continue;

            var cos = new Regex($@"^(module\.(?:{string.Join("|", indexes)})\.cos[ \t]*=[ \t]*COS_)0*{oldId + 1}([ \t]*\r?)$", Lines);
            moved += RewriteArchive(moduleArchive, plan, _ => true, cos, (newId + 1).ToString(), log);
        }
        if (moved == 0) plan.Notes.Add($"No {chara} module in this mod wears COS_{oldId + 1}.");
    }

    // ------------------------------------------------------------------ helpers

    private static bool ReplacesWholeTable(string modDir, string name) =>
        ModFileCopies.Find(modDir, "", name + ".farc").Count > 0;

    /// <summary>The standard table archives, and the same tables shipped unpacked as folders.</summary>
    private static int RewriteTables(string modDir, string[] names, Plan plan, string linePattern, int newId, Action<string>? log)
    {
        int hits = 0;
        var line = new Regex(linePattern, Lines);
        foreach (var name in names)
        {
            foreach (var archive in ModFileCopies.Find(modDir, "", name + ".farc"))
                hits += RewriteArchive(archive, plan, _ => true, line, newId.ToString(), log);
            foreach (var file in ModFileCopies.Find(modDir, name, "*"))
                hits += RewriteText(file, plan, line, newId.ToString());
        }
        return hits;
    }

    private static void RewriteLooseText(string modDir, string? folderInRom, string pattern, Plan plan, string linePattern, int newId) =>
        RewriteLooseText(modDir, folderInRom, pattern, plan, linePattern, newId.ToString());

    /// <param name="folderInRom">
    /// Where the file sits inside rom, for ModFileCopies; null where that is not established, which
    /// searches the whole mod folder as everything did before.
    /// </param>
    private static void RewriteLooseText(string modDir, string? folderInRom, string pattern, Plan plan, string linePattern, string replacement)
    {
        var line = new Regex(linePattern, Lines);
        var files = folderInRom != null
            ? ModFileCopies.Find(modDir, folderInRom, pattern)
            : Directory.EnumerateFiles(modDir, pattern, SearchOption.AllDirectories).ToList();
        foreach (var file in files)
            RewriteText(file, plan, line, replacement);
    }

    private static int RewriteText(string file, Plan plan, Regex line, string replacement)
    {
        // A second rule on the same file has to build on the first rule's result.
        var existing = plan.Edits.FirstOrDefault(e => e.FullPath.Equals(file, StringComparison.OrdinalIgnoreCase));
        var raw = existing?.Content ?? File.ReadAllBytes(file);
        var bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        var text = Encoding.UTF8.GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0));
        var (updated, hits) = ReplaceNumbers(text, line, replacement, file);
        if (hits == 0) return 0;
        var body = Encoding.UTF8.GetBytes(updated);
        if (existing != null) plan.Edits.Remove(existing);
        plan.Edits.Add(new Edit(file, bom ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(body).ToArray() : body, hits + (existing?.Changes ?? 0)));
        return hits;
    }

    /// <summary>
    /// The game asks for a module's name as string number (module number + 275), an accessory's
    /// as (accessory number + 936); DivaModLoader answers from `module.N` / `customize.N` keys first
    /// and falls back to the bare string number. Some mods -- e.g. certain module packs --
    /// write only the bare form, so a moved module left its name behind at the old string number
    /// and showed whatever the game keeps at the new one. The bare line becomes a keyed line for
    /// the new number: keyed names do not also overwrite a game string at that position.
    /// </summary>
    public const int ModuleNameOffset = 275;
    public const int CustomizeNameOffset = 936;

    public static void PlanNameSlots(string modDir, DbIdType type, int oldId, int newId, Plan plan,
        IReadOnlySet<int>? movedOthers = null)
    {
        var (key, offset, otherOffset, otherType) = type == DbIdType.Module
            ? ("module", ModuleNameOffset, CustomizeNameOffset, DbIdType.Customize)
            : ("customize", CustomizeNameOffset, ModuleNameOffset, DbIdType.Module);
        var slot = oldId + offset;

        // The same string number can only be this record's name if no record of the other kind maps
        // to it as well -- as the mod was written. A record the tool has already moved onto a number
        // that happens to map there never had its name at that string number: ReDux's modules moved
        // to 1774-1777 map to 2049-2052, where four of its accessories' names were, and treating
        // those as ambiguous left the accessories without names.
        var other = ModuleTables.ReadMod(modDir, Path.GetDirectoryName(modDir)!)
            .Where(e => e.Type == otherType && (movedOthers == null || !movedOthers.Contains(e.Id)))
            .Select(e => e.Id + otherOffset);
        if (other.Contains(slot)) return;

        foreach (var file in ModFileCopies.Find(modDir, "lang2", "*str_array*.toml"))
        {
            var existing = plan.Edits.FirstOrDefault(e => e.FullPath.Equals(file, StringComparison.OrdinalIgnoreCase));
            var text = Encoding.UTF8.GetString(existing?.Content ?? File.ReadAllBytes(file)).TrimStart('\uFEFF');
            // A keyed line for the new number already there would make the rewrite a duplicate key,
            // which stops DivaModLoader reading the whole file.
            if (Regex.IsMatch(text, $@"^[ \t]*(?:[a-z]{{2}}\.)?{key}\.{newId}[ \t]*=", Lines)) continue;
            RewriteText(file, plan, new Regex($@"^([ \t]*(?:[a-z]{{2}}\.)?){slot}([ \t]*=)", Lines), $"{key}.{newId}");
        }
    }

    /// <summary>Replace the number in each matching line: group 1 before it, the last group after.</summary>
    private static (string Text, int Hits) ReplaceNumbers(string text, Regex line, string replacement, string where)
    {
        int hits = 0;
        var updated = line.Replace(text, m =>
        {
            hits++;
            return m.Groups[1].Value + replacement + m.Groups[m.Groups.Count - 1].Value;
        });
        return (updated, hits);
    }

    /// <summary>Rewrite the text entries of a table archive and repack it with its own alignment.</summary>
    private static int RewriteArchive(string archive, Plan plan, Func<string, bool> entryFilter, Regex line, string replacement, Action<string>? log)
    {
        // A second rule on the same archive has to build on the first rule's result.
        var existing = plan.Edits.FirstOrDefault(e => e.FullPath.Equals(archive, StringComparison.OrdinalIgnoreCase));
        var bytes = existing?.Content ?? File.ReadAllBytes(archive);
        var (magic, entries) = ObjectSetEditor.ReadHeader(bytes, archive);
        if (entries.Count == 0) throw new InvalidOperationException($"'{archive}' 无法作为档案读取。");

        var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        int hits = 0;
        foreach (var entry in entries)
        {
            var raw = ObjectSetEditor.Extract(bytes, magic, entry);
            if (!entryFilter(entry.Name)) { payloads[entry.Name] = raw; continue; }
            var (updated, here) = ReplaceNumbers(Encoding.UTF8.GetString(raw), line, replacement, archive);
            hits += here;
            payloads[entry.Name] = here == 0 ? raw : Encoding.UTF8.GetBytes(updated);
        }
        if (hits == 0) return 0;

        var order = entries.Select(e => e.Name).ToList();
        var alignment = ObjectSetEditor.ReadAlignment(bytes);
        var temp = Path.Combine(Path.GetTempPath(), $"divascanner-{Guid.NewGuid():N}.farc");
        try
        {
            if (!ObjectSetEditor.EnsureMml(log))
                throw new InvalidOperationException("MikuMikuLibrary 不可用，无法写入档案。");
            ObjectSetEditor.Repack(temp, magic != "FArc", order, payloads, alignment);
            ObjectSetEditor.VerifyRepack(temp, order, payloads, alignment);
            var content = File.ReadAllBytes(temp);
            if (existing != null) plan.Edits.Remove(existing);
            plan.Edits.Add(new Edit(archive, content, hits + (existing?.Changes ?? 0)));
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
        return hits;
    }

    /// <summary>
    /// Rename the preview entries in each sprite database. Every sprite and texture keeps its number;
    /// only the names holding the module or accessory number change.
    /// </summary>
    private static void PatchSpriteNames(string modDir, Plan plan, Regex name, string replacement)
    {
        foreach (var db in ModFileCopies.Find(modDir, "2d", "*spr_db*.bin"))
        {
            var bytes = File.ReadAllBytes(db);
            if (ClassicSpriteDatabase.TryReadNames(bytes) is null)
            {
                // A layout we cannot walk: only a rename that changes no length can be done blind.
                if (!name.IsMatch(Encoding.Latin1.GetString(bytes))) continue;
                throw new InvalidOperationException($"'{db}' 的结构与 mod 通常的格式不符，无法安全地修改其中的名字。");
            }
            var (result, changed) = ClassicSpriteDatabase.Rename(bytes, n => name.Replace(n, replacement));
            if (changed == 0) continue;
            var back = ClassicSpriteDatabase.TryReadNames(result)!;
            var before = ClassicSpriteDatabase.TryReadNames(bytes)!;
            if (!back.Select(n => n.Text).SequenceEqual(before.Select(n => name.Replace(n.Text, replacement))))
                throw new InvalidOperationException($"'{db}' 改名后重新读取的结果与预期不符。");
            plan.Edits.Add(new Edit(db, result, changed));
        }
    }

    /// <summary>
    /// The preview archives named for the number, under their new names, with the name of the
    /// sprite set file inside changed too -- the database now points at that name.
    /// </summary>
    private static void RenameArchives(string modDir, Plan plan, string oldStem, string newStem)
    {
        // Every 2d directory under the mod folder, not only rom\2d. A multi-language mod ships
        // the same archive nine times -- once under rom\2d and once under each of eight
        // rom_steam_xx\rom\2d -- and renaming one of them leaves the other eight on the old name,
        // which the database no longer points at. The directory name is checked so that a file of
        // this name elsewhere in the mod folder is left alone.
        foreach (var file in ModFileCopies.Find(modDir, "2d", oldStem + ".farc"))
        {
            var dir = Path.GetDirectoryName(file)!;
            plan.Renames.Add(new Rename(file,
                Path.Combine(dir, newStem + ".farc"),
                RepackWithRenamedEntries(file, oldStem, newStem)));
        }
    }

    /// <summary>
    /// An archive's contents are named after the archive: spr_sel_md1146cmn.farc holds
    /// spr_sel_md1146cmn.bin, and mikitm4003.farc holds mikitm4003_obj.bin and mikitm4003_tex.bin.
    /// Moving the archive to a new name means the names inside move with it, or the game asks for
    /// a file the archive does not contain.
    ///
    /// Same length and the name is changed where it lies, so nothing else in the file moves; a
    /// different length means packing it again, which is then checked entry by entry.
    /// </summary>
    internal static byte[] RepackWithRenamedEntries(string file, string oldStem, string newStem)
    {
        {
            var bytes = File.ReadAllBytes(file);
            var magic = bytes.Length >= 4 ? Encoding.ASCII.GetString(bytes, 0, 4) : "";
            if (magic != "FArc" && magic != "FArC")
                throw new InvalidOperationException($"'{file}' 不是未加密档案（{magic}），无法修改其中的名字。");

            string NewName(string entry) => Regex.Replace(entry, "^" + Regex.Escape(oldStem) + @"(?=[._])", newStem, RegexOptions.IgnoreCase);
            var (_, before) = ObjectSetEditor.ReadHeader(bytes, file);
            byte[] patched;
            if (oldStem.Length == newStem.Length)
            {
                // Same length: the name is changed where it lies in the header and nothing moves.
                int headerEnd = 8 + (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4, 4));
                var header = Encoding.Latin1.GetString(bytes, 0, Math.Min(headerEnd, bytes.Length));
                var patchedHeader = Regex.Replace(header, Regex.Escape(oldStem) + @"(?=[._][^\0]*\0)", newStem, RegexOptions.IgnoreCase);
                patched = (byte[])bytes.Clone();
                Encoding.Latin1.GetBytes(patchedHeader).CopyTo(patched, 0);
                var (_, after) = ObjectSetEditor.ReadHeader(patched, file);
                if (before.Count != after.Count
                    || before.Zip(after).Any(p => p.First.Offset != p.Second.Offset || p.First.Compressed != p.Second.Compressed
                                                  || !p.Second.Name.Equals(NewName(p.First.Name), StringComparison.Ordinal)))
                    throw new InvalidOperationException($"改写 '{file}' 中的条目名时，改动范围超出了名字本身。");
            }
            else
            {
                // A longer or shorter name moves every entry after it, so the archive is packed again
                // with the same contents, order and alignment, and checked entry by entry.
                var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in before) payloads[NewName(e.Name)] = ObjectSetEditor.Extract(bytes, magic, e);
                var order = before.Select(e => NewName(e.Name)).ToList();
                var alignment = ObjectSetEditor.ReadAlignment(bytes);
                var temp = Path.Combine(Path.GetTempPath(), $"divascanner-{Guid.NewGuid():N}.farc");
                try
                {
                    if (!ObjectSetEditor.EnsureMml(null))
                        throw new InvalidOperationException("MikuMikuLibrary 不可用，无法写入档案。");
                    ObjectSetEditor.Repack(temp, magic != "FArc", order, payloads, alignment);
                    ObjectSetEditor.VerifyRepack(temp, order, payloads, alignment);
                    patched = File.ReadAllBytes(temp);
                }
                finally
                {
                    try { File.Delete(temp); } catch { }
                }
            }

            return patched;
        }
    }
}
