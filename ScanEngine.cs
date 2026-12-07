namespace DivaScanner.WinForms;

using System.Collections.Concurrent;

public sealed class ScanEngine
{
    private readonly DbParser _parser = new();

    /// <summary>
    /// Name used for the base game as a conflict party. Not a real mod folder,
    /// so it can never be picked as a repair target.
    /// </summary>
    public const string BaseGameName = "<Base Game>";

    /// <summary>
    /// Locate the game directory by walking up from the mods directory
    /// (mods usually sits at &lt;game&gt;/mods). Look for diva_main.cpk file.
    /// Returns null when not found.
    /// </summary>
    public static string? TryFindGameDirectory(string modsRoot)
    {
        var dir = new DirectoryInfo(modsRoot);
        for (int depth = 0; dir != null && depth < 4; depth++, dir = dir.Parent)
        {
            var cpkPath = Path.Combine(dir.FullName, "diva_main.cpk");
            if (File.Exists(cpkPath))
                return dir.FullName;
        }
        return null;
    }

    public ScanResult Scan(string modsRoot, Action<string> log, Action<int, int> progress,
        HashSet<string>? ignoredMods = null, bool includeDisabled = true,
        bool hideVanillaCopies = true)
    {
        // Read from the mods' own files, so good for this scan only: a repair between two scans
        // rewrites mod_chritm_prop.farc, and the next scan has to see the rewrite. This engine
        // lives as long as the window, and the list was never emptied.
        _setsUsedByMod.Clear();

        var inventoryPath = Path.Combine(modsRoot, "mod_inventory.json");
        var oldInventory = InventoryStore.TryLoad(inventoryPath);
        // Cached entries carry the DbKind and IDs the parser produced at the time. When the
        // parser itself changes, an unchanged file still needs re-parsing, and (mtime, size)
        // cannot see that -- so the schema version gates reuse alongside the mods root.
        var staleSchema = oldInventory != null &&
                          oldInventory.SchemaVersion != InventoryFile.CurrentSchemaVersion;
        var oldMap = (oldInventory?.ModsRoot == modsRoot && !staleSchema)
            ? oldInventory.Entries.ToDictionary(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, InventoryEntry>(StringComparer.OrdinalIgnoreCase);

        if (staleSchema)
            log($"[SCAN] Inventory schema {oldInventory!.SchemaVersion} -> " +
                $"{InventoryFile.CurrentSchemaVersion}; re-parsing all files once.");

        // Load previously ignored conflicts
        var ignoredConflicts = oldInventory?.IgnoredConflicts ?? new HashSet<string>();

        // And the mods the user marked as not to be touched. Rebuilt with the case-insensitive
        // comparer: deserialization hands back a plain HashSet, and mod names come from folder
        // names, which Windows does not case-distinguish.
        var protectedMods = new HashSet<string>(
            oldInventory?.ProtectedMods ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);

        // Materialize the paths up front so progress can report a real total.
        // Only path strings are held here; the parsed data is still processed one file at a time.
        var files = Directory.GetFiles(modsRoot, "*_db.bin", SearchOption.AllDirectories);
        var totalFiles = files.Length;

        // The one answer to "will the game load this file", read from the loader's own config.toml
        // and each mod's. Four separate answers used to live in this file and disagree; two of
        // them matched on bare file name and counted fourteen archives as provided that sit on no
        // path the game reads. Everything below asks this object instead.
        var loaded = LoadedPaths.Read(modsRoot);
        log($"[SCAN] 加载器会读取 {loaded.LoadOrder.Count} 个 mod 文件夹；" +
            $"其中 priority 没列出的 {loaded.NotInPriority.Count} 个不会被读取" +
            (loaded.ListedTwice.Count > 0 ? $"；priority 里重复列出的 {loaded.ListedTwice.Count} 个" : "") +
            (loaded.NoIncludeKey.Count > 0 ? $"；config.toml 没有 include 的 {loaded.NoIncludeKey.Count} 个不替换任何文件" : ""));

        // Process files in batches to control memory usage
        var entries = new List<InventoryEntry>();
        var conflictBuilder = new OptimizedConflictBuilder();
        int processedCount = 0;

        // config.toml sits at the mod root, but the databases live under rom/. Reading it
        // from the database file's own directory found nothing, so every mod looked enabled
        // and the disabled filter did nothing. Resolve it once per mod from the root instead.
        // It is re-read on every scan on purpose: the enabled flag belongs to config.toml,
        // not to the database file, so (mtime, size) cannot tell when it was toggled and a
        // cached entry would keep answering with the state from the scan before.
        var metaByMod = new Dictionary<string, ModMeta>(StringComparer.OrdinalIgnoreCase);
        ModMeta GetModMeta(string mod)
        {
            if (metaByMod.TryGetValue(mod, out var known)) return known;
            var meta = ModMetadata.Resolve(modsRoot, mod, loaded, log);
            metaByMod[mod] = meta;
            return meta;
        }
        bool IsModEnabled(string mod) => GetModMeta(mod).Enabled;

        // The base game is folded in before the mods rather than after: a mod that ships a
        // whole copy of a vanilla database needs the vanilla fingerprints on hand at the
        // moment its own entries are registered, so the copies can be told from the edits.
        // Base game entries are conflict parties only; they never enter the inventory,
        // which keeps them out of free-ID allocation and out of repair targets.
        // Costume items are compared by definition, not by a database fingerprint: (mod, type, no)
        // -> every field of the item but its number. The base game's go in under BaseGameName.
        var itemDefinitions = new Dictionary<(string Mod, DbIdType Type, int No), string>();

        var gameDir = TryFindGameDirectory(modsRoot);
        if (gameDir != null)
        {
            AddBaseGameIds(gameDir, conflictBuilder, itemDefinitions, log);
        }
        else
        {
            log("未找到游戏本体目录，跳过本体 ID 检测");
        }

        var replacements = new List<VanillaReplacement>();

        // Which mods use which object set name. Two mods using one name for two different models
        // never clash by number, so nothing else here would notice it; see FindContestedSetNames.
        var setsByName = new Dictionary<string, List<SetClaim>>(StringComparer.OrdinalIgnoreCase);
        var baseIdsBeforeMods = conflictBuilder.GetBaseGameIds();

        foreach (var file in files)
        {
            var fi = new FileInfo(file);
            var rel = Path.GetRelativePath(modsRoot, file);

            // Extract mod name from path (first directory in the relative path)
            var modName = ExtractFirstSegment(rel);

            // A mod ships the same database once per localisation. Counting every
            // language copy multiplies one clash into eight, so keep only the base one.
            if (LoadedPaths.IsLocalisationCopy(rel))
                continue;

            // Skip if mod is in ignored list
            if (ignoredMods != null && ignoredMods.Contains(modName, StringComparer.OrdinalIgnoreCase))
            {
                log($"[IGNORE] Skipping mod '{modName}': {rel}");
                continue;
            }

            processedCount++;
            progress(processedCount, totalFiles);

            var modEnabled = IsModEnabled(modName);

            // Fingerprints are not in the inventory, so any file that might carry a verbatim
            // copy of a vanilla entry has to be re-read. Sharing an ID with the base game is
            // the precondition for being such a copy, and a cached entry's IDs are enough to
            // rule that out -- which keeps the cache for the great majority of mods, whose
            // IDs are all new. The file name only classifies the fault for the report:
            // a mod can ship the whole vanilla texture table inside a properly named
            // mod_tex_db.bin, so a name-based gate misses it entirely.
            var isWholeFileReplacement = IsVanillaReplacementName(rel);

            // An object database is read afresh every time: the inventory keeps the numbers an
            // entry holds, not the name it goes by, and two mods using one name for two different
            // models is a clash that only the names show. These files are a few tens of kilobytes,
            // so re-reading them costs far less than the hashing further down.
            if (oldMap.TryGetValue(rel, out var old) &&
                old.DbKind != DbKind.ObjectDatabase &&
                old.LastWriteTimeUtcTicks == fi.LastWriteTimeUtc.Ticks &&
                old.Size == fi.Length &&
                !OverlapsBaseGame(old.Ids, baseIdsBeforeMods))
            {
                // The cached entry's flag is from an earlier scan; config.toml is the truth
                old.IsEnabled = modEnabled;
                if (!includeDisabled && !modEnabled)
                {
                    log($"[SKIP] Mod '{modName}' is disabled in config.toml: {rel}");
                    continue;
                }

                entries.Add(old);
                conflictBuilder.AddEntry(old);
                log($"[SKIP] {rel}");
                continue;
            }

            log($"[DEBUG] Parsing file: {rel}");
            var outcome = _parser.Parse(file, withFingerprints: true);

            var entry = new InventoryEntry
            {
                RelativePath = rel,
                LastWriteTimeUtcTicks = fi.LastWriteTimeUtc.Ticks,
                Size = fi.Length,
                DbKind = outcome.Kind,
                Ids = outcome.IdSets,
                ParseError = outcome.Error
            };

            entry.IsEnabled = modEnabled;

            // Skip disabled mods if not including them
            if (!includeDisabled && !modEnabled)
            {
                log($"[SKIP] Mod '{modName}' is disabled in config.toml: {rel}");
                continue;
            }

            entries.Add(entry);
            if (outcome.Kind == DbKind.ObjectDatabase && outcome.Fingerprints != null)
                NoteObjectSetNames(modName, rel, Path.GetDirectoryName(file)!, modEnabled,
                                   outcome.Fingerprints, setsByName);
            // Always compare against the base game so the counts mean the same thing either
            // way; the switch only decides whether a copy still counts as a claimant. Passing
            // null here used to disable the comparison too, which made the vanilla-copy report
            // list 14 files with the filter off and 61 with it on.
            var copied = conflictBuilder.AddEntry(entry, outcome.Fingerprints, hideVanillaCopies);
            if (copied > 0 || isWholeFileReplacement)
            {
                // Every kind the copy count covers has to be in here as well, or a sprite
                // database of three sets holding 259 of the game's own pictures reads as
                // -256 real edits.
                var total = entry.Ids.ObjectSetIds.Count + entry.Ids.TextureIds.Count
                          + entry.Ids.SpriteIds.Count + entry.Ids.SpriteImageIds.Count;
                replacements.Add(new VanillaReplacement
                {
                    ModName = modName,
                    RelativePath = rel,
                    Kind = outcome.Kind,
                    TotalEntries = total,
                    IdenticalToVanilla = copied,
                    RealEdits = total - copied,
                    Enabled = modEnabled,
                    WholeFileReplacement = isWholeFileReplacement
                });
                log($"[VANILLA-COPY] {rel}: {total} entries, {copied} identical to vanilla, {total - copied} real edits");
            }

            if (outcome.Error is null)
            {
                log($"[PARSE] {rel} ({outcome.Kind})");
            }
            else
            {
                log($"[ERROR] {rel} {outcome.Error}");
            }

            // Scan complete for this file; let GC manage itself
        }

        // Costume item numbers are not in any database: they live in each mod's plain-text costume
        // tables. They are tiny, so they are read on every scan rather than cached, under the same
        // ignore and enabled rules as the databases.
        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        {
            var modName = Path.GetFileName(modDir);
            if (ignoredMods != null && ignoredMods.Contains(modName, StringComparer.OrdinalIgnoreCase)) continue;
            if (!includeDisabled && !IsModEnabled(modName)) continue;

            // Modules, accessories and costumes, from the same kind of plain-text tables.
            try
            {
                foreach (var group in ModuleTables.ReadMod(modDir, modsRoot).GroupBy(e => (e.Type, e.RelativeFile)))
                {
                    conflictBuilder.AddTableUsages(group.Key.Type, group.Select(e => e.Id).ToList(), modName, group.Key.RelativeFile);
                    foreach (var e in group) itemDefinitions.TryAdd((modName, e.Type, e.Id), e.Definition);
                }
            }
            catch (Exception ex)
            {
                log($"[ERROR] {modName} module tables: {ex.Message}");
            }

            var itemArchives = CostumeItemTable.ArchivesInMod(modDir);
            var archive = itemArchives.FirstOrDefault(p => !LoadedPaths.IsLocalisationCopy(p))
                          ?? itemArchives.FirstOrDefault();
            if (archive == null) continue;
            var rel = Path.GetRelativePath(modsRoot, archive);
            try
            {
                foreach (var group in CostumeItemTable.Read(archive).GroupBy(i => i.Type))
                {
                    conflictBuilder.AddTableUsages(group.Key, group.Select(i => i.No).ToList(), modName, rel);
                    foreach (var item in group) itemDefinitions.TryAdd((modName, item.Type, item.No), item.Definition);
                }
            }
            catch (Exception ex)
            {
                log($"[ERROR] {rel} {ex.Message}");
            }
        }

        // Preserve ignored conflicts from previous inventory
        var baseGameIds = conflictBuilder.GetBaseGameIds();
        var inventory = new InventoryFile
        {
            ModsRoot = modsRoot,
            Entries = entries,
            IgnoredConflicts = ignoredConflicts,
            ProtectedMods = protectedMods,
            BaseGameIds = baseGameIds,
            BaseSpriteSetIdByFile = conflictBuilder.GetBaseSpriteSetIdByFile(),
            ModMeta = metaByMod
        };
        inventory.FileHashes = oldInventory?.FileHashes ?? new Dictionary<string, string>();
        // Carried over like the hashes: this object is what the scan writes back, so leaving the
        // decisions out of it both hid every one of them from the restore loop below and wiped
        // them from the file. What the user settled outlives the scan that follows it.
        inventory.ModRelationDecisions =
            oldInventory?.ModRelationDecisions ?? new Dictionary<string, string>();
        // The same mistake a second time: where in `priority` a mod sat when the review window
        // switched it off. Left out, any scan between switching off and switching back on wiped
        // it, and the mod went back at the end of the load order. Every field the scan does not
        // work out for itself is carried over; InventoryFieldsSurviveAScan checks there is none
        // left behind.
        inventory.DisabledByToolAt = oldInventory?.DisabledByToolAt ?? new Dictionary<string, int>();
        var overlaps = FindFileOverlaps(modsRoot, gameDir, loaded, IsModEnabled, includeDisabled, inventory,
            itemDefinitions, replacements, setsByName, log);
        foreach (var relation in ModRelations)
            if (inventory.ModRelationDecisions.TryGetValue(relation.Key, out var settled)
                && Enum.TryParse<ModRelationDecision>(settled, out var decision))
                relation.Decision = decision;

        // A pair that was made to coexist no longer reads as a pair: one side's archives were
        // renamed, so the shared paths that identify them fall under the threshold. The decision
        // outlives the detection, and the row has to as well -- it is what leads back to the
        // restore window.
        var detected = ModRelations.Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, settled) in inventory.ModRelationDecisions)
        {
            if (detected.Contains(key)) continue;
            var cut = key.IndexOf('|');
            if (cut <= 0 || cut >= key.Length - 1) continue;
            if (!Enum.TryParse<ModRelationDecision>(settled, out var decision)
                || decision == ModRelationDecision.Undecided) continue;

            var first = key[..cut];
            var second = key[(cut + 1)..];
            ModRelations.Add(new ModRelation
            {
                Kind = ModRelationKind.SettledEarlier,
                ModA = first,
                ModB = second,
                Decision = decision,
                EnabledA = IsModEnabled(first),
                EnabledB = IsModEnabled(second),
                ExistsA = Directory.Exists(Path.Combine(modsRoot, first)),
                ExistsB = Directory.Exists(Path.Combine(modsRoot, second))
            });
        }
        InventoryStore.Save(inventoryPath, inventory);
        var conflicts = CollapseIdenticalCopies(modsRoot, entries, conflictBuilder.BuildConflicts(),
            itemDefinitions, hideVanillaCopies, log);

        MarkPartiesShippingNothing(modsRoot, conflictBuilder.BaseFileNamed, conflicts, loaded, IsModEnabled, log);

        var contestedNames = new List<string>();
        conflicts.AddRange(FindContestedSetNames(setsByName, contestedNames, log));

        return new ScanResult
        {
            Inventory = inventory,
            Conflicts = conflicts,
            BaseGameIds = baseGameIds,
            VanillaReplacements = replacements,
            FileOverlaps = overlaps,
            MissingFiles = MissingFiles,
            ModuleChainBreaks = ModuleChainBreaks,
            SpriteSetMismatches = SpriteSetMismatches,
            SplitterMod = SplitterMod,
            FutureToneCustomizationMod = FutureToneCustomizationMod,
            ModRelations = ModRelations,
            ContestedSetNames = contestedNames,
            AllObjectSetNames = new HashSet<string>(setsByName.Keys, StringComparer.OrdinalIgnoreCase),
            OpdGeneratorInstalled = HasOpdGenerator(loaded)
        };
    }

    /// <summary>
    /// Paths that several enabled mods ship with different contents. Only one of them loads, so
    /// what the others put there is not in the game at all -- and no number is involved, which is
    /// why this never showed up among the conflicts.
    ///
    /// Files are grouped by path first and read only when two of them are the same size, so a
    /// scan does not hash a folder of archives to find out they differ.
    /// </summary>
    private List<FileOverlap> FindFileOverlaps(string modsRoot, string? gameDir, LoadedPaths loaded,
        Func<string, bool> isEnabled, bool includeDisabled, InventoryFile inventory,
        Dictionary<(string Mod, DbIdType Type, int No), string> itemDefinitions,
        List<VanillaReplacement> replacements, Dictionary<string, List<SetClaim>> setsByName,
        Action<string> log)
    {
        // The load order is LoadedPaths' -- one reader for the loader's priority, not two.
        // The reader this replaced took the quoted strings off the first line starting with
        // "priority", which a multi-line array (toml++ accepts one) would have cut short.
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < loaded.LoadOrder.Count; i++) order[loaded.LoadOrder[i]] = i;
        var known = inventory.FileHashes;
        var fresh = new Dictionary<string, string>(known.Count, StringComparer.OrdinalIgnoreCase);
        int read = 0;
        string Hash(string full, long size, DateTime written)
        {
            var key = $"{full}|{size}|{written.Ticks}";
            if (!known.TryGetValue(key, out var hash))
            {
                hash = HashFile(full);
                read++;
            }
            fresh[key] = hash;
            return hash;
        }
        var vanilla = new BaseGameFiles(gameDir, OpenCpkArchive, OpenCpkEntry, inventory.FileHashes, fresh);
        var byPath = new Dictionary<string, List<(string Mod, string Full, long Size, DateTime Written)>>(StringComparer.OrdinalIgnoreCase);
        // Disabled mods are kept apart: what they ship is not in the game, so it decides nothing
        // here, but the user can ask to see it alongside.
        var offPath = new Dictionary<string, List<(string Mod, string Full, long Size, DateTime Written)>>(StringComparer.OrdinalIgnoreCase);
        var perMod = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        // Every file a mod keeps under rom, this time including the mod_ databases and whether the
        // mod is switched on or off. Two mods being the same mod is a fact about the folders, not
        // about what the user has enabled today, so this one index always covers all of them.
        var romFiles = new Dictionary<string, Dictionary<string, FileStamp>>(StringComparer.OrdinalIgnoreCase);
        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        {
            var mod = Path.GetFileName(modDir);

            // Where a mod keeps its files is not for this loop to decide: the loader mounts each
            // `include` root under every one of the game's rom directory names, so a file may sit
            // at rom_steam_tw\rom\2d\spr_db.bin, or at use_song_name\rom_steam_tw\rom\pv_db.txt
            // when `include` names a subfolder, and still be read. Asking only for <mod>\rom skipped
            // such mods outright (such as multi-language or lyrics mods using `include`).
            //
            // The key is the path the game reads, spelled the way the base game's own index
            // spells it -- rom\<rest> -- so a mod's file and the game's file at that path still
            // meet, and so do two mods that reached one path from different rom directories. A
            // mod holding the same path under several rom directories it reads counts once.
            var romFilesOf = loaded.RomFiles(mod)
                .GroupBy(f => Path.Combine("rom", f.RomRelative.Replace('/', Path.DirectorySeparatorChar)),
                         StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().FullPath, StringComparer.OrdinalIgnoreCase);
            if (romFilesOf.Count == 0) continue;

            if (!isEnabled(mod))
            {
                var offMine = romFiles[mod] = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
                foreach (var (offRel, file) in romFilesOf)
                {
                    var offInfo = new FileInfo(file);
                    offMine[offRel] = new FileStamp(file, offInfo.Length, offInfo.LastWriteTimeUtc);
                    if (Path.GetFileName(file).StartsWith("mod_", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!offPath.TryGetValue(offRel, out var offList)) offPath[offRel] = offList = new();
                    offList.Add((mod, file, offInfo.Length, offInfo.LastWriteTimeUtc));
                }
                continue;
            }
            var mine = romFiles[mod] = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
            var names = new List<string>();
            // A mod that does something to other mods' files carries its code at the mod
            // root, beside config.toml, not under rom.
            foreach (var file in Directory.EnumerateFiles(modDir)) names.Add(Path.GetFileName(file));
            foreach (var (rel, file) in romFilesOf)
            {
                names.Add(Path.GetFileName(file));
                var stamp = new FileInfo(file);
                mine[rel] = new FileStamp(file, stamp.Length, stamp.LastWriteTimeUtc);
                // A mod_ file is a database the loader mounts alongside the others, so the
                // game reads every mod's copy and merges the entries. Those are the
                // number clashes this tool already reports; only files that override one
                // another by path belong here.
                if (Path.GetFileName(file).StartsWith("mod_", StringComparison.OrdinalIgnoreCase)) continue;
                if (!byPath.TryGetValue(rel, out var list)) byPath[rel] = list = new();
                var info = new FileInfo(file);
                list.Add((mod, file, info.Length, info.LastWriteTimeUtc));

                // A mod's copy of a file the game already ships adds nothing, whatever kind of
                // file it is. The size is compared first, so only a real candidate is read.
                if (vanilla.HasSize(rel, info.Length)
                    && vanilla.HasCopy(rel, info.Length, Hash(file, info.Length, info.LastWriteTimeUtc)))
                    replacements.Add(new VanillaReplacement
                    {
                        ModName = mod,
                        RelativePath = rel,
                        Kind = DbKind.Unknown,
                        TotalEntries = 0,
                        IdenticalToVanilla = 0,
                        RealEdits = 0,
                        Enabled = true,
                        SameAsBaseGameFile = true
                    });
            }
            perMod[mod] = names;
        }

        var overlaps = new List<FileOverlap>();
        var vanillaNames = vanilla.FileNames;
        int rank(string mod) => order.TryGetValue(mod, out var i) ? i : int.MaxValue;
        foreach (var (rel, holders) in byPath)
        {
            if (holders.Select(h => h.Mod).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2) continue;
            // Files of different sizes are different without reading either of them; the bytes are
            // read only within a group of the same size, where they could still be the same file.
            var bySize = holders.GroupBy(h => h.Size).ToList();
            if (bySize.Count == 1 && bySize[0].Select(h => Hash(h.Full, h.Size, h.Written))
                                              .Distinct(StringComparer.Ordinal).Count() == 1)
                continue;

            var baseSize = vanilla.SizeOf(rel);
            var keyed = new List<(string Key, long Size, List<string> Mods)>();
            var versionKeys = new Dictionary<FileVersion, string>();
            var versions = holders
                .GroupBy(h => h.Size + ":" + (bySize.Count == 1 || bySize.First(g => g.Key == h.Size).Count() > 1
                                              || vanilla.HasSize(rel, h.Size)
                                                  ? Hash(h.Full, h.Size, h.Written) : "only"))
                .Select(g => new
                {
                    Key = g.Key,
                    Size = g.First().Size,
                    Mods = g.Select(h => h.Mod).Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(rank).ThenBy(m => m, StringComparer.OrdinalIgnoreCase).ToList()
                })
                .OrderBy(v => v.Mods.Select(rank).Min())
                .Select(v => { keyed.Add((v.Key, v.Size, v.Mods)); return v; })
                .Select(v => new FileVersion
                {
                    Size = v.Size,
                    Mods = v.Mods,
                    SameAsBaseGame = vanilla.HasCopy(rel, v.Size, v.Key[(v.Key.IndexOf(':') + 1)..])
                })
                .ToList();
            for (int k = 0; k < versions.Count && k < keyed.Count; k++) versionKeys[versions[k]] = keyed[k].Key;
            if (versions.Count < 2) continue;

            // Whether a path is contested is settled by the mods that are actually loaded; what a
            // disabled mod holds is shown beside the version it matches, or on a row of its own.
            if (includeDisabled && offPath.TryGetValue(rel, out var offHolders))
            {
                foreach (var off in offHolders)
                {
                    var hash = Hash(off.Full, off.Size, off.Written);
                    var same = versions.FirstOrDefault(v => v.Size == off.Size
                        && versionKeys[v] == off.Size + ":" + hash);
                    if (same != null) { same.DisabledMods.Add(off.Mod); continue; }
                    var added = new FileVersion
                    {
                        Size = off.Size,
                        Mods = new List<string>(),
                        DisabledMods = { off.Mod },
                        SameAsBaseGame = vanilla.HasCopy(rel, off.Size, hash)
                    };
                    versions.Add(added);
                    versionKeys[added] = off.Size + ":" + hash;
                }
            }

            var mods = versions.SelectMany(v => v.Mods).ToList();
            var handler = SplitterFor(rel, mods, perMod, out var notHandled);
            overlaps.Add(new FileOverlap
            {
                RelativePath = rel,
                Mods = mods,
                DistinctContents = versions.Count,
                HandledBy = handler,
                NotHandled = notHandled,
                Versions = versions,
                BaseGameSize = baseSize,
                NeededBy = mods.Where(m => WantsTheModelIn(modsRoot, m, rel, setsByName)).ToList()
            });
        }
        // The two mods a file-page heading is about, found by the dll each ships rather than by
        // folder name, which the user is free to change. perMod holds enabled mods only, so a
        // switched-off one is not in the game and its heading is not shown.
        SplitterMod = ModCarrying(perMod, "ThumbnailSplitter.dll");
        FutureToneCustomizationMod = ModCarrying(perMod, "FutureToneCustomization.dll");
        // Only Future Tone Customization draws the _FT pictures; the game itself reads none of
        // them, whichever mod's database lists one. Without it enabled a missing one leaves
        // nothing out of the game, so nothing is reported.
        SpriteSetMismatches = FutureToneCustomizationMod != null
            ? FindSpriteSetMismatches(romFiles, perMod, order, vanilla, log)
            : new List<SpriteSetMismatch>();
        vanilla.Dispose();
        ModRelations = FindModRelations(modsRoot, romFiles, isEnabled, itemDefinitions, Hash, vanilla.Has, log);
        MissingFiles = FindMissingFiles(modsRoot, perMod, vanillaNames, itemDefinitions,
                                        loaded, includeDisabled, isEnabled, log);
        ModuleChainBreaks = FindModuleChainBreaks(modsRoot, itemDefinitions, vanillaNames, loaded, isEnabled, log);
        inventory.FileHashes = fresh;
        log($"[VANILLA-COPY] {replacements.Count(v => v.SameAsBaseGameFile)} 个文件整份与游戏本体相同");
        // Counted mod by mod, as the file page lists them. Counting a file only once every mod in
        // it was split said "0 个已被接管" while the page listed split mods, because
        // ThumbnailSplitter found nothing to split in an unsplit mod.
        var split = overlaps.Where(o => o.HandledBy != null).ToList();
        var splitPart = split.Count == 0 ? "" :
            $"其中 {split.Count} 个由 {split[0].HandledBy} 拆开：" +
            $"{split.SelectMany(o => o.SplitMods).Distinct(StringComparer.OrdinalIgnoreCase).Count()} 个 mod 已拆开，" +
            $"{split.SelectMany(o => o.UnsplitMods).Distinct(StringComparer.OrdinalIgnoreCase).Count()} 个 mod 未拆开；";
        var vanillaCopies = overlaps.Count(o => o.Versions.Any(v => v.SameAsBaseGame));
        log($"[FILES] {overlaps.Count} 个文件被多个 mod 放在同一路径且内容不同" +
            $"（{splitPart}{vanillaCopies} 个有一份与游戏本体相同；" +
            $"本次读取 {read} 个文件计算校验值）");
        return overlaps.OrderBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The game's own files, read out of its .cpk archives, so a mod's copy can be told from a
    /// version the mod has really made its own. A copy of the vanilla file loses nothing when the
    /// loader passes it over; a changed one does.
    ///
    /// Checksums are kept alongside the mods' in the inventory, under the archive path, because
    /// unpacking a file out of a .cpk costs the same as reading it from disk and the game's
    /// archives do not change between scans.
    /// </summary>
    private sealed class BaseGameFiles : IDisposable
    {
        /// <summary>One copy of one file the game ships, and where to read it from.</summary>
        private readonly record struct Copy(int Archive, string Entry);

        private readonly List<object> _archives = new();

        /// <summary>
        /// The game's files, keyed by the path a mod would use. The archives do not keep them
        /// under one root: rom\objset\mikitm000.farc is there as rom_ps4/rom/... and again as
        /// rom_switch/rom/..., meiitm011.farc only as rom_ps4_patch/rom/..., and other files only
        /// under rom_steam_dlc/rom/... or plain rom/. It is all the game's own data and the PC
        /// build loads all of it, so the prefix is cut off and every copy is filed under the one
        /// path. Reading only the entries that happened to start with rom/ left three quarters of
        /// the game invisible, and two mods that merely reskin the same vanilla file looked like
        /// two mods that had invented a path together.
        /// </summary>
        private readonly Dictionary<string, List<Copy>> _byPath = new(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _fileNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Func<object?, string, Stream?> _open;
        private readonly Dictionary<string, string> _known, _fresh;

        public BaseGameFiles(string? gameDir, Func<string, object?> openArchive,
            Func<object?, string, Stream?> openEntry, Dictionary<string, string> known,
            Dictionary<string, string> fresh)
        {
            _open = openEntry;
            _known = known;
            _fresh = fresh;
            if (gameDir == null || !Directory.Exists(gameDir)) return;
            foreach (var cpk in Directory.GetFiles(gameDir, "*.cpk", SearchOption.TopDirectoryOnly))
            {
                var archive = openArchive(cpk);
                if (archive == null) continue;
                _archives.Add(archive);
                if (archive.GetType().GetProperty("FileNames")?.GetValue(archive) is not System.Collections.IEnumerable list)
                    continue;
                foreach (var name in list)
                {
                    if (name is not string entry) continue;
                    _fileNames.Add(Path.GetFileName(entry));
                    var at = entry.IndexOf("rom/", StringComparison.OrdinalIgnoreCase);
                    if (at < 0) continue;
                    var rel = entry[at..].Replace('/', Path.DirectorySeparatorChar);
                    if (!_byPath.TryGetValue(rel, out var copies)) _byPath[rel] = copies = new List<Copy>();
                    copies.Add(new Copy(_archives.Count - 1, entry));
                }
            }
        }

        /// <summary>Every file name the game ships, without its folder.</summary>
        public HashSet<string> FileNames => _fileNames;

        /// <summary>Whether the game ships anything at all at this path.</summary>
        public bool Has(string relativePath) => _byPath.ContainsKey(relativePath);

        /// <summary>
        /// Whether any of the game's copies at this path is this long. Asked before a mod's file
        /// is read: a different length is a different file, and there is no point hashing either.
        /// </summary>
        public bool HasSize(string relativePath, long size)
        {
            if (!_byPath.TryGetValue(relativePath, out var copies)) return false;
            foreach (var copy in copies)
                if (Length(copy) == size) return true;
            return false;
        }

        /// <summary>Whether any of the game's copies at this path is this exact file.</summary>
        public bool HasCopy(string relativePath, long size, string hash)
        {
            if (!_byPath.TryGetValue(relativePath, out var copies)) return false;
            foreach (var copy in copies)
                if (Length(copy) == size && HashOfCopy(copy) == hash) return true;
            return false;
        }

        /// <summary>The size of the game's file at this path, or null when it ships none.</summary>
        public long? SizeOf(string relativePath) =>
            _byPath.TryGetValue(relativePath, out var copies) && copies.Count > 0 ? Length(copies[0]) : null;

        /// <summary>
        /// The game's own file at this path, or null when it ships none. The first copy, the same
        /// one SizeOf answers for: the game ships romd\spr_db.bin once per platform and
        /// language, and the sprite names in it are not translated, so the copies agree on
        /// everything this is asked about.
        /// </summary>
        public byte[]? BytesOf(string relativePath)
        {
            if (!_byPath.TryGetValue(relativePath, out var copies) || copies.Count == 0) return null;
            using var stream = _open(_archives[copies[0].Archive], copies[0].Entry);
            if (stream == null) return null;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        private long? Length(Copy copy)
        {
            using var stream = _open(_archives[copy.Archive], copy.Entry);
            return stream?.Length;
        }

        private string? HashOfCopy(Copy copy)
        {
            var key = $"cpk:{copy.Archive}|{copy.Entry}";
            if (_known.TryGetValue(key, out var cached))
            {
                _fresh[key] = cached;
                return cached;
            }
            using var stream = _open(_archives[copy.Archive], copy.Entry);
            if (stream == null) return null;
            var hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(stream));
            _fresh[key] = hash;
            return hash;
        }

        public void Dispose()
        {
            foreach (var archive in _archives)
                (archive as IDisposable)?.Dispose();
        }
    }

    /// <summary>Database entries naming a file nothing ships; filled by the same pass as the overlaps.</summary>
    public List<MissingFile> MissingFiles { get; private set; } = new();

    /// <summary>Modules whose chain to a model gives way somewhere; filled by the same pass.</summary>
    public List<ModuleChainBreak> ModuleChainBreaks { get; private set; } = new();

    /// <summary>Sprite sets read from an archive another mod ships; filled by the same pass.</summary>
    public List<SpriteSetMismatch> SpriteSetMismatches { get; private set; } = new();

    /// <summary>The enabled mod shipping ThumbnailSplitter.dll, or null; filled by the same pass.</summary>
    public string? SplitterMod { get; private set; }

    /// <summary>The enabled mod shipping FutureToneCustomization.dll, or null; filled by the same pass.</summary>
    public string? FutureToneCustomizationMod { get; private set; }

    /// <summary>The first enabled mod, by folder name, that ships a file with this name.</summary>
    private static string? ModCarrying(Dictionary<string, List<string>> perMod, string fileName) =>
        perMod.Where(m => m.Value.Any(n => n.Equals(fileName, StringComparison.OrdinalIgnoreCase)))
              .Select(m => m.Key)
              .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
              .FirstOrDefault();

    /// <summary>One mod's copy of a file, as the whole-library search reports it.</summary>
    public sealed record FoundFile(string Mod, string RelativePath, bool Enabled);

    /// <summary>
    /// Every file under any mod's rom folder whose name or path contains this text.
    ///
    /// The file page can only search what it lists, and it lists contested paths -- two enabled
    /// mods at one path with different contents. rom\objset\lukitm006.farc is shipped by Mod A and
    /// by Mod B, but the second is switched off, so nothing contests it and
    /// searching for it came back empty. A search that is silent about a file that plainly exists
    /// is worse than no search, so this reads the folder instead of the last scan: it covers every
    /// mod whether or not it was scanned, and it is current rather than as of the last scan.
    ///
    /// Results come back closest match first, not in folder order. Searching for a mod by name and
    /// being shown some other mod's file at the top -- because that mod's folder happens to sort
    /// earlier -- reads as the search having missed. So a mod whose own name carries the text
    /// comes before one where only a file name does, and that before one where only a folder
    /// deeper down does.
    /// </summary>
    public static List<FoundFile> FindFilesNamed(string modsRoot, string term, Func<string, bool> isEnabled,
        int limit = 200)
    {
        var found = new List<FoundFile>();
        if (string.IsNullOrWhiteSpace(term) || !Directory.Exists(modsRoot)) return found;

        // How near the text is to what the row is about: 0 when the mod is named after it and so
        // is the file, 1 when only the mod is, 2 when only the file is, 3 when neither is and only
        // a folder in between carries it. Sorted on before the limit applies, so the limit cuts
        // the least relevant rather than whatever was read last.
        var hits = new List<(int Closeness, FoundFile File)>();

        // Reading every mod's whole rom folder is cheap; keeping every match of a one-letter
        // search is not. Far more than could be shown, then ranked, then cut to the limit.
        var ceiling = Math.Max(limit, 1) * 25;

        foreach (var modDir in Directory.EnumerateDirectories(modsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var mod = Path.GetFileName(modDir);
            IEnumerable<string> files;
            try { files = ModFileCopies.FindUnder(modDir, "", "*"); }
            catch { continue; }

            var modNamed = mod.Contains(term, StringComparison.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                var rel = Path.GetRelativePath(modDir, file);
                if (!rel.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;

                var fileNamed = Path.GetFileName(rel).Contains(term, StringComparison.OrdinalIgnoreCase);
                var closeness = modNamed ? (fileNamed ? 0 : 1) : (fileNamed ? 2 : 3);
                hits.Add((closeness, new FoundFile(mod, rel, isEnabled(mod))));
                if (hits.Count >= ceiling) goto ranked;
            }
        }

        ranked:
        found.AddRange(hits
            .OrderBy(h => h.Closeness)
            .ThenBy(h => h.File.Mod, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.File.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(h => h.File));
        return found;
    }



    /// <summary>
    /// Whether this mod's own costume items ask for the model in the archive at this path. A mod
    /// passed over on a file it never wanted has lost nothing; one passed over on a model its own
    /// modules wear is wearing someone else's clothes.
    /// </summary>
    private bool WantsTheModelIn(string modsRoot, string mod, string relativePath,
        Dictionary<string, List<SetClaim>> setsByName)
    {
        var full = Path.Combine(modsRoot, mod, relativePath);
        var names = setsByName
            .Where(p => p.Value.Any(c => string.Equals(c.Mod, mod, StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(c.Archive, full, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Key)
            .ToList();
        if (names.Count == 0) return false;

        var used = ObjectSetsUsedByMod(modsRoot, mod);
        return names.Any(used.ContainsKey);
    }

    /// <summary>Object set names a mod's own costume items ask for, read once per scan.</summary>
    private readonly Dictionary<string, Dictionary<string, int>> _setsUsedByMod =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Which object sets this mod's costume items name. A database entry no item asks for is an
    /// orphan, and a contested file the mod never wanted costs it nothing -- both questions come
    /// down to this list.
    /// </summary>
    private Dictionary<string, int> ObjectSetsUsedByMod(string modsRoot, string mod)
    {
        if (_setsUsedByMod.TryGetValue(mod, out var cached)) return cached;

        // Counted, not just listed: a row saying how many items want the set reads better than
        // one saying that some do.
        var used = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var itemArchives = CostumeItemTable.ArchivesInMod(Path.Combine(modsRoot, mod));
        var archive = itemArchives.FirstOrDefault(p => !LoadedPaths.IsLocalisationCopy(p))
                      ?? itemArchives.FirstOrDefault();
        if (archive != null)
        {
            try
            {
                foreach (var item in CostumeItemTable.Read(archive))
                    foreach (var name in CostumeItemTable.ObjectSetsOf(item.Definition))
                        used[name] = used.TryGetValue(name, out var n) ? n + 1 : 1;
            }
            catch
            {
                // A table that cannot be read says nothing either way, and an empty answer would
                // read as "nothing uses this". Left empty and treated as unknown by the callers.
            }
        }
        _setsUsedByMod[mod] = used;
        return used;
    }

    /// <summary>
    /// Whether OPD Play Gen is installed and switched on. Two mods fighting over an
    /// osage_play_data path costs nothing while it is: the plugin writes the physics data for
    /// whatever has none. Without it the loser's data is simply gone, so the conclusion is only
    /// as good as this check.
    /// </summary>
    private static bool HasOpdGenerator(LoadedPaths loaded) =>
        loaded.IsActive("OPDPlayGen");

    /// <summary>One mod's claim on an object set name, and the archive that name points at.</summary>
    private readonly record struct SetClaim(string Mod, string DatabasePath, int Id, string Archive, bool Enabled);

    /// <summary>
    /// Note which object set names this database declares, so two mods using one name for two
    /// different models can be found afterwards. The name is the first field of the entry's
    /// fingerprint, which the parser already builds -- nothing is read twice for this.
    /// </summary>
    private static void NoteObjectSetNames(string modName, string relativePath, string folder, bool enabled,
        Dictionary<(DbIdType Type, int Id), EntryFingerprint> prints,
        Dictionary<string, List<SetClaim>> into)
    {
        foreach (var ((type, id), print) in prints)
        {
            if (type != DbIdType.ObjectSet) continue;
            var name = print.Full.Split('\u0001').FirstOrDefault();
            if (string.IsNullOrWhiteSpace(name)) continue;

            if (!into.TryGetValue(name, out var claims)) into[name] = claims = new List<SetClaim>();
            claims.Add(new SetClaim(modName, relativePath, id, Path.Combine(folder, print.Files), enabled));
        }
    }

    /// <summary>
    /// Object set names more than one mod uses, for models that are not the same file.
    ///
    /// Nothing clashes by number here: Mod A calls its set MIKITM6350 and numbers it
    /// 37363, Mod B calls its own MIKITM6350 and numbers it 18481. But a
    /// costume item asks for the set it wants by name -- item.N.objset.0=MIKITM6350 -- so which
    /// model a module ends up wearing is down to which entry the lookup reaches first, and which
    /// archive won rom\objset\mikitm6350.farc. Modules end up wearing another mod's clothes
    /// because of this, and none of it shows up among the numbers.
    ///
    /// Two mods shipping the same name over the same file are one thing twice, not a clash, and
    /// are left alone -- the same rule the duplicate entries follow.
    /// </summary>
    private List<ConflictItem> FindContestedSetNames(Dictionary<string, List<SetClaim>> setsByName,
        List<string> names, Action<string> log)
    {
        var found = new List<ConflictItem>();

        foreach (var (name, all) in setsByName.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            // A mod the game does not load is not fighting over anything. The scan may have read
            // it anyway, because the switch that includes disabled mods governs the numbers, not
            // this.
            // Only a mod that actually ships the model is competing for the name. A database
            // entry whose file nothing ships neither wins nor loses anything: two mods may
            // declare the same set name while shipping no archive for it, which made a name
            // only a third mod really holds look contested. That those entries point at nothing is its own finding, on the
            // file page, and belongs there rather than here.
            var claims = all.Where(c => c.Enabled && File.Exists(c.Archive)).ToList();
            var mods = claims.Select(c => c.Mod).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (mods.Count < 2) continue;

            // The same model under the same name is one thing two mods both ship, which the game
            // resolves the same way whichever wins.
            var shapeOf = claims.Select(c => $"{new FileInfo(c.Archive).Length}:{HashFile(c.Archive)}");
            if (shapeOf.Distinct(StringComparer.Ordinal).Count() < 2) continue;

            var conflict = new ConflictItem
            {
                Type = DbIdType.ObjectSetName,
                Id = names.Count,
                Name = name
            };
            foreach (var mod in mods)
            {
                var claim = claims.First(c => string.Equals(c.Mod, mod, StringComparison.OrdinalIgnoreCase));
                conflict.Parties.Add(new ConflictParty
                {
                    ModName = claim.Mod,
                    RelativePath = claim.DatabasePath
                });
            }
            names.Add(name);
            found.Add(conflict);
        }

        if (found.Count > 0)
        {
            log($"[SETNAME] {found.Count} 个 object set 名字被多个 mod 用在不同的模型上");
            foreach (var c in found.Take(5))
                log($"[SETNAME]     {c.Name}：{string.Join("、", c.Parties.Select(p => p.ModName))}");
        }
        return found;
    }

    /// <summary>
    /// Mark the parties that declare an ID without shipping the file their entry names. Both
    /// mods really do claim the number, so the conflict stands; but one of them has nothing
    /// behind its claim, and that decides which side is worth moving. If Mod A's entry
    /// names an archive its folder does not hold, Mod B
    /// wins a fight the other side was never in.
    /// </summary>
    private void MarkPartiesShippingNothing(string modsRoot, Func<DbIdType, int, string?> baseFileNamed,
                                            List<ConflictItem> conflicts, LoadedPaths loaded,
        Func<string, bool> isEnabled, Action<string> log)
    {
        // Read from each party's own database rather than from what the scan happened to keep:
        // an unchanged file is served from the inventory, which holds the numbers an entry
        // claims and not the file it names, so a sprite database taken from the cache would
        // leave every one of its parties unexamined.
        var parsed = new Dictionary<string, Dictionary<(DbIdType Type, int Id), EntryFingerprint>?>(
            StringComparer.OrdinalIgnoreCase);
        string? FileNamedBy(string relative, DbIdType type, int id)
        {
            if (!parsed.TryGetValue(relative, out var prints))
            {
                try { prints = _parser.Parse(Path.Combine(modsRoot, relative), withFingerprints: true).Fingerprints; }
                catch { prints = null; }
                parsed[relative] = prints;
            }
            return prints != null && prints.TryGetValue((type, id), out var print)
                   && print.Files.Length > 0 ? print.Files : null;
        }

        // Only files the game would read count as shipped. Taking every file in the mod folder
        // counted archives the loader never mounts: some mods keep .farc archives at their
        // own root beside config.toml, none of them on a rom path.
        var owns = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> FilesOf(string mod)
        {
            if (owns.TryGetValue(mod, out var got)) return got;
            var mine = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in loaded.RomFiles(mod))
                mine.Add(Path.GetFileName(file.FullPath));
            owns[mod] = mine;
            return mine;
        }

        // Which enabled mods ship a file, by its name. Separate from the cache above, which only
        // ever holds the mods already asked about: reading "who provides this" out of that cache
        // answered "nobody" for every file whose provider had not happened to come up yet, and
        // turned an archive -- which a stage pack does ship -- into a dangling record on
        // the row. Built once, on the first party that ships nothing at all,
        // so it is never built for a library without them.
        Dictionary<string, List<string>>? providers = null;
        List<string> ProvidersOf(string mod, string named, string archive)
        {
            if (providers == null)
            {
                providers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var owner in loaded.LoadOrder)
                {
                    if (!isEnabled(owner)) continue;
                    foreach (var one in loaded.LoadedFiles(owner))
                    {
                        var name = Path.GetFileName(one.FullPath);
                        if (!providers.TryGetValue(name, out var who))
                            providers[name] = who = new List<string>();
                        if (!who.Contains(owner, StringComparer.OrdinalIgnoreCase)) who.Add(owner);
                    }
                }
            }

            var found = new List<string>();
            foreach (var key in new[] { named, archive })
                if (providers.TryGetValue(key, out var who))
                    foreach (var owner in who)
                        if (!string.Equals(owner, mod, StringComparison.OrdinalIgnoreCase)
                            && !found.Contains(owner, StringComparer.OrdinalIgnoreCase))
                            found.Add(owner);
            found.Sort(StringComparer.OrdinalIgnoreCase);
            return found;
        }

        int marked = 0;
        foreach (var conflict in conflicts)
        {
            if (conflict.Type is not (DbIdType.ObjectSet or DbIdType.Sprite or DbIdType.SpriteImage))
                continue;

            foreach (var party in conflict.Parties)
            {
                if (string.Equals(party.ModName, BaseGameName, StringComparison.Ordinal))
                {
                    // The base game's entry is read out of a .cpk, so its file name comes from the
                    // fingerprint taken of it. A mod that takes this ID over and names a different
                    // file points the game at its own picture for whatever this entry served, and
                    // the repair needs to know which entry that was.
                    var vanillaNamed = baseFileNamed(conflict.Type, conflict.Id);
                    if (vanillaNamed != null)
                        party.NamedFile = Path.ChangeExtension(vanillaNamed, ".farc");
                    continue;
                }
                if (string.IsNullOrEmpty(party.RelativePath)) continue;

                var named = FileNamedBy(party.RelativePath, conflict.Type, conflict.Id);
                if (named == null) continue;

                // A database names either the file inside the archive or the archive itself, and
                // the game reads the archive either way; both spellings count as shipped.
                var archive = Path.ChangeExtension(named, ".farc");
                party.NamedFile = archive;

                var mine = FilesOf(party.ModName);
                if (mine.Contains(named) || mine.Contains(archive)) continue;

                party.ShipsNamedFile = false;
                // Who does ship it, so the row can tell the two cases apart: a file another
                // enabled mod provides is in the game, and a file nobody provides is not.
                party.NamedFileFrom = ProvidersOf(party.ModName, named, archive);
                marked++;
            }
        }

        if (marked > 0)
        {
            var borrowed = conflicts.SelectMany(c => c.Parties)
                                    .Count(p => !p.ShipsNamedFile && p.NamedFileFrom.Count > 0);
            log($"[CONFLICT] {marked} 个冲突方声明了 ID 却没有提供对应的文件" +
                $"（其中 {borrowed} 个的文件由别的已启用 mod 提供，{marked - borrowed} 个整个库中都没有）");
        }
    }

    /// <summary>Pairs of mods the last scan found to be one mod twice over; see ModRelation.</summary>
    public List<ModRelation> ModRelations { get; private set; } = new();

    /// <summary>Where a file is and what would tell us it has changed since we last read it.</summary>
    private readonly record struct FileStamp(string Full, long Size, DateTime Written);

    /// <summary>
    /// A path this many mods ship is something nearly every mod carries -- a database, a string
    /// table -- so it says nothing about two mods being related and is not worth pairing up. It
    /// still counts towards how much of one mod another one covers.
    /// </summary>
    private const int CommonPathHolders = 20;

    /// <summary>The smaller mod needs at least this many files before the overlap means anything.</summary>
    private const int RelationFloor = 3;

    /// <summary>How much of the smaller mod the other one has to cover.</summary>
    private const double RelationCoverage = 0.85;

    /// <summary>
    /// Pairs of mods whose folders say they may be the same mod: installed twice, two versions of
    /// one release, a single item a pack has since absorbed, or an outfit published twice under
    /// different numbers. None of it is acted on here -- an author can publish two mods that
    /// overlap this much on purpose -- so every pair is put to the user.
    ///
    /// Only files under rom count, which keeps config.toml, mod.json and the preview pictures
    /// DivaModManager shows out of it: a compatibility patch is three preview images and one real
    /// file, and counting the pictures would make it look like a copy of whatever it patches.
    /// </summary>
    private List<ModRelation> FindModRelations(string modsRoot,
        Dictionary<string, Dictionary<string, FileStamp>> romFiles, Func<string, bool> isEnabled,
        Dictionary<(string Mod, DbIdType Type, int No), string> itemDefinitions,
        Func<string, long, DateTime, string> hash, Func<string, bool> shippedByTheGame, Action<string> log)
    {
        var relations = new List<ModRelation>();

        // Only the files the game does not already ship count towards two mods being the same mod.
        // Meiko the lewd Kaitou and meiko_black_tail share all three of their files, and all three
        // are vanilla: meiitm011.farc, meiitm775.farc and a skin_param for the first. Two reskins
        // of the same outfit are bound to meet there, and it says nothing about where they came
        // from. What they do to each other at those paths is a file override, which the file page
        // already reports.
        //
        // The mod_ databases are out for the same reason the file-overlap pass leaves them out:
        // the loader merges them rather than letting one win, and every song pack ships
        // mod_pv_db.txt and mod_auth_3d_db.bin. Counting them made a small database-only mod
        // look related to many different song packs at once.
        var own = new Dictionary<string, Dictionary<string, FileStamp>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mod, files) in romFiles)
            own[mod] = files.Where(f => !shippedByTheGame(f.Key)
                                        && !Path.GetFileName(f.Key).StartsWith("mod_", StringComparison.OrdinalIgnoreCase))
                            .ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);

        var holders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mod, files) in own)
            foreach (var rel in files.Keys)
            {
                if (!holders.TryGetValue(rel, out var list)) holders[rel] = list = new List<string>();
                list.Add(mod);
            }

        var pairs = new HashSet<(string, string)>();
        foreach (var (_, mods) in holders)
        {
            if (mods.Count < 2 || mods.Count > CommonPathHolders) continue;
            for (int i = 0; i < mods.Count; i++)
                for (int j = i + 1; j < mods.Count; j++)
                {
                    var (a, b) = string.Compare(mods[i], mods[j], StringComparison.OrdinalIgnoreCase) <= 0
                        ? (mods[i], mods[j]) : (mods[j], mods[i]);
                    pairs.Add((a, b));
                }
        }

        foreach (var (one, other) in pairs)
        {
            var (small, big) = own[one].Count <= own[other].Count ? (one, other) : (other, one);
            var mine = own[small];
            var theirs = own[big];
            if (mine.Count < RelationFloor) continue;

            int shared = 0, same = 0;
            var examples = new List<string>();
            foreach (var (rel, stamp) in mine)
            {
                if (!theirs.TryGetValue(rel, out var match)) continue;
                shared++;
                // Files of different sizes differ without reading either of them.
                if (stamp.Size == match.Size
                    && hash(stamp.Full, stamp.Size, stamp.Written) == hash(match.Full, match.Size, match.Written))
                { same++; continue; }
                if (examples.Count < 10) examples.Add(rel);
            }
            if (shared < RelationFloor || (double)shared / mine.Count < RelationCoverage) continue;

            // Shape first, then content. Holding exactly the same paths is the strongest thing
            // two folders can say about being one mod, and no amount of differing content takes
            // that back. Only once the shapes differ does it matter whether the files they share
            // are mostly the same file -- a pack that absorbed an item ships it unchanged --
            // or mostly different, which is two mods editing the same things.
            //
            // Meiko the lewd Kaitou and meiko_black_tail share three files: meiitm775.farc is the
            // same, meiitm011.farc and its skin_param are not. One same against two different is
            // not a pack carrying an item; it is both of them dressing the same MEIKO.
            int different = shared - same;
            bool sameShape = shared == mine.Count && mine.Count == theirs.Count;
            var kind =
                sameShape ? (different == 0 ? ModRelationKind.DuplicateInstall : ModRelationKind.TwoVersions)
                : same <= different ? ModRelationKind.SamePathsDifferentContent
                : theirs.Count >= mine.Count * 3 / 2 ? ModRelationKind.AbsorbedByPack
                : ModRelationKind.TwoVersions;

            relations.Add(new ModRelation
            {
                Kind = kind,
                ModA = small,
                ModB = big,
                EnabledA = isEnabled(small),
                EnabledB = isEnabled(big),
                SharedFiles = shared,
                SameContent = same,
                DifferentContent = different,
                TotalA = mine.Count,
                TotalB = theirs.Count,
                Examples = examples
            });
        }

        // A pair whose files already told the story is not asked about twice. Key names the pair
        // and nothing else, so it compares directly.
        var told = relations.Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        relations.AddRange(FindOutfitPublishedTwice(modsRoot, romFiles, isEnabled, itemDefinitions, log)
            .Where(r => !told.Contains(r.Key)));

        var byKind = relations.GroupBy(r => r.Kind).OrderByDescending(g => g.Count())
                              .Select(g => $"{g.Key} {g.Count()}");
        log($"[RELATION] {relations.Count} 对 mod 可能是同一个 mod（{string.Join("，", byKind)}）");
        return relations
            .OrderBy(r => r.Kind)
            .ThenBy(r => r.ModA, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.ModB, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// One outfit published by two mods under different module numbers. Nothing clashes -- the
    /// numbers differ -- so this never appears among the conflicts, but the game lists the same
    /// outfit twice: Mod A ships it under one module ID and Mod B
    /// under another.
    ///
    /// The name alone is not enough: a single outfit name may span multiple modules, one per
    /// character, so the character has to match as well. Two authors naming different outfits the
    /// same thing would still get through, which is why this is put to the user rather than acted on.
    /// </summary>
    private List<ModRelation> FindOutfitPublishedTwice(string modsRoot,
        Dictionary<string, Dictionary<string, FileStamp>> romFiles, Func<string, bool> isEnabled,
        Dictionary<(string Mod, DbIdType Type, int No), string> itemDefinitions, Action<string> log)
    {
        var modules = new Dictionary<(string Name, string Chara), List<(string Mod, int Id)>>();
        void Note(string mod, int id, string definition)
        {
            var name = ModuleTables.Field(definition, "name");
            var chara = ModuleTables.Field(definition, "chara");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(chara)) return;
            var key = (name.Trim(), chara.Trim());
            if (!modules.TryGetValue(key, out var list)) modules[key] = list = new List<(string, int)>();
            if (!list.Any(e => string.Equals(e.Mod, mod, StringComparison.OrdinalIgnoreCase) && e.Id == id))
                list.Add((mod, id));
        }

        foreach (var ((mod, type, id), definition) in itemDefinitions)
            if (type == DbIdType.Module) Note(mod, id, definition);

        // A mod the user has switched off was not read above when the scan was told to leave
        // disabled mods out, and whether two mods hold the same outfit does not depend on that.
        var read = itemDefinitions.Keys.Select(k => k.Mod).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in romFiles.Keys)
        {
            if (read.Contains(mod)) continue;
            try
            {
                foreach (var entry in ModuleTables.ReadMod(Path.Combine(modsRoot, mod), modsRoot))
                    if (entry.Type == DbIdType.Module) Note(mod, entry.Id, entry.Definition);
            }
            catch (Exception ex)
            {
                log($"[RELATION] {mod} 的 gm_module_tbl 等表无法读取：{ex.Message}");
            }
        }

        // Two module packs may hold dozens of the same outfits between
        // them. That is one thing to settle about two mods, not dozens, so the outfits are gathered
        // per pair of mods and the pair is what the user is asked about.
        var perPair = new Dictionary<(string A, string B), List<(string Name, int IdA, int IdB)>>();
        foreach (var ((name, _), list) in modules)
        {
            if (list.Select(e => e.Mod).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2) continue;
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    if (string.Equals(list[i].Mod, list[j].Mod, StringComparison.OrdinalIgnoreCase)) continue;
                    // The same number in two mods is an ordinary clash and the conflict list
                    // already has it; this is one outfit sitting on two different numbers.
                    if (list[i].Id == list[j].Id) continue;
                    // The game itself is one of the holders often enough, and it is neither a mod
                    // the user can switch off nor one anything can be moved out of the way of.
                    if (list[i].Mod == BaseGameName || list[j].Mod == BaseGameName) continue;
                    var (a, b) = romFiles.TryGetValue(list[i].Mod, out var mine)
                                 && romFiles.TryGetValue(list[j].Mod, out var theirs)
                                 && mine.Count > theirs.Count ? (list[j], list[i]) : (list[i], list[j]);
                    var key = (a.Mod, b.Mod);
                    if (!perPair.TryGetValue(key, out var outfits)) perPair[key] = outfits = new();
                    outfits.Add((name, a.Id, b.Id));
                }
        }

        var found = new List<ModRelation>();
        foreach (var ((a, b), outfits) in perPair)
            found.Add(new ModRelation
            {
                Kind = ModRelationKind.SameModuleTwice,
                ModA = a,
                ModB = b,
                EnabledA = isEnabled(a),
                EnabledB = isEnabled(b),
                SharedModules = outfits.Count,
                ModuleName = outfits[0].Name,
                ModuleIdA = outfits[0].IdA,
                ModuleIdB = outfits[0].IdB,
                Examples = outfits.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                                  .Take(10).Select(o => $"{o.Name}    {o.IdA} / {o.IdB}").ToList(),
                TotalA = romFiles.TryGetValue(a, out var ca) ? ca.Count : 0,
                TotalB = romFiles.TryGetValue(b, out var cb) ? cb.Count : 0
            });
        return found;
    }

    /// <summary>
    /// Entries whose file is nowhere to be found. A mod's database is merged into the game's, so
    /// its entries are looked up whether or not the mod ships what they name: an entry left behind
    /// when the picture was not packed with it leaves that module without a thumbnail, and nothing
    /// in the numbering says so.
    /// </summary>
    private List<MissingFile> FindMissingFiles(string modsRoot,
        Dictionary<string, List<string>> perMod, HashSet<string> vanillaNames,
        Dictionary<(string Mod, DbIdType Type, int No), string> itemDefinitions,
        LoadedPaths loaded, bool includeDisabled, Func<string, bool> isEnabled, Action<string> log)
    {
        var shipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var names in perMod.Values)
            foreach (var name in names) shipped.Add(name);

        // What one mod holds itself, read on demand. shipped covers the enabled mods only, so a
        // disabled mod examined here had every one of its own entries read as pointing at nothing
        // -- and then found again in "a disabled mod", which was the very mod being examined.
        var ownFiles = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> FilesOwnedBy(string mod)
        {
            if (ownFiles.TryGetValue(mod, out var got)) return got;
            var mine = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in loaded.RomFiles(mod))
                mine.Add(Path.GetFileName(file.FullPath));
            ownFiles[mod] = mine;
            return mine;
        }

        // A file only a disabled mod ships is a different matter from one nothing ships at all:
        // a mod may carry obj_db entries for another mod's stages, while that other mod is
        // switched off rather than gone.
        var inDisabled = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var modDir in Directory.EnumerateDirectories(modsRoot))
        {
            var mod = Path.GetFileName(modDir);
            if (perMod.ContainsKey(mod)) continue;
            foreach (var file in loaded.RomFiles(mod))
                inDisabled.TryAdd(Path.GetFileName(file.FullPath), mod);
        }

        // The same mods the numbering page counts. perMod holds only the enabled ones, so with
        // "include disabled mods" ticked the two pages disagreed: a disabled mod was a party
        // to object set conflicts while the archives its entries name are nowhere in
        // the mods folder, and this section never looked at it. One switch governed half the window.
        var examine = perMod.Keys.ToList();
        if (includeDisabled)
            examine.AddRange(Directory.EnumerateDirectories(modsRoot)
                                      .Select(Path.GetFileName)
                                      .OfType<string>()
                                      .Where(m => !isEnabled(m)));

        var missing = new List<MissingFile>();
        foreach (var mod in examine)
        {
            // For an enabled mod this adds nothing -- its files are already in shipped. For a
            // disabled one it is the difference between "this entry points at nothing" and
            // "this entry points at a file the mod ships, which the game is not loading today".
            var own = FilesOwnedBy(mod);

            var dbTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "2d/mod_spr_db.bin", "2d/spr_db.bin", "objset/mod_obj_db.bin", "objset/obj_db.bin"
            };
            var dbFiles = loaded.RomFiles(mod)
                .Where(f => dbTargets.Contains(f.RomRelative))
                .Select(f => f.FullPath)
                .ToList();
            foreach (var full in dbFiles)
            {
                var relative = Path.GetRelativePath(Path.Combine(modsRoot, mod), full);

                Dictionary<(DbIdType Type, int Id), EntryFingerprint>? prints;
                try { prints = _parser.Parse(full, withFingerprints: true).Fingerprints; }
                catch { continue; }
                if (prints == null) continue;

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var ((type, id), print) in prints)
                {
                    if (type is not (DbIdType.ObjectSet or DbIdType.Sprite)) continue;
                    if (print.Files.Length == 0 || !seen.Add(print.Files)) continue;

                    // A database names the file inside the archive (spr_sel_md6133cmn.bin) or the
                    // archive itself; the game reads the archive either way.
                    var archive = Path.ChangeExtension(print.Files, ".farc");
                    if (shipped.Contains(print.Files) || shipped.Contains(archive)
                        || own.Contains(print.Files) || own.Contains(archive)
                        || vanillaNames.Contains(print.Files) || vanillaNames.Contains(archive)) continue;

                    missing.Add(new MissingFile
                    {
                        ModName = mod,
                        DatabaseFile = Path.Combine(mod, relative),
                        Type = type,
                        Id = id,
                        EntryName = print.Full.Split('\u0001').FirstOrDefault() ?? "",
                        // How many of this mod's own items ask for it. An object set nothing
                        // asks for is a line the author forgot to delete, and its file being
                        // missing costs nothing. A sprite set is a module's preview picture,
                        // wanted whenever the module is, so the question does not apply.
                        UsedByItems = type == DbIdType.ObjectSet
                            ? ObjectSetsUsedByMod(modsRoot, mod).TryGetValue(
                                  print.Full.Split('\u0001').FirstOrDefault() ?? "", out var wanted)
                              ? wanted : 0
                            : null,
                        FileName = archive,
                        ModuleId = ModuleOfPreview(archive),
                        ModuleName = ModuleOfPreview(archive) is { } number
                                     && itemDefinitions.TryGetValue((mod, DbIdType.Module, number), out var record)
                                     && ModuleTables.Field(record, "name") is { Length: > 0 } name ? name : null,
                        // Naming the very mod the entry belongs to says nothing: it is not
                        // "switched off somewhere else", it is this mod's own file, and the row
                        // above already answers for it.
                        InDisabledMod = Elsewhere(inDisabled, archive, mod)
                                        ?? Elsewhere(inDisabled, print.Files, mod)
                    });
                }
            }
        }
        var switchedOff = missing.Count(m => m.InDisabledMod != null);
        var fromDisabled = missing.Count(m => !isEnabled(m.ModName));
        log($"[FILES] {missing.Count} 条数据库记录指向的文件在游戏中不存在" +
            $"（其中 {switchedOff} 条的文件在已禁用的 mod 中，{missing.Count - switchedOff} 条没有任何 mod 提供）");
        if (fromDisabled > 0)
            log($"[FILES] 其中 {fromDisabled} 条来自已禁用的 mod，因为「含禁用Mod」是勾上的");
        return missing.OrderBy(m => m.ModName, StringComparer.OrdinalIgnoreCase)
                      .ThenBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Walk each module down to the files it draws and report where the walk stops. A number
    /// clash is not the only way a module ends up wrong in the game: a module pack that loses
    /// its object database or archives to an interrupted copy still has its
    /// modules listed and wearable, drawing only whatever parts happened to survive.
    /// Nothing in the numbering said a word, because no number was in conflict.
    /// </summary>
    private List<ModuleChainBreak> FindModuleChainBreaks(string modsRoot,
        Dictionary<(string Mod, DbIdType Type, int No), string> itemDefinitions,
        HashSet<string> vanillaNames, LoadedPaths loaded, Func<string, bool> isEnabled, Action<string> log)
    {
        // Name -> the enabled mods declaring it, and whether that mod ships what it asks for.
        var declared = new Dictionary<string, List<(string Mod, bool Ships, string Archive)>>(
            StringComparer.OrdinalIgnoreCase);
        // Every archive any enabled mod puts under rom\objset, by file name. The loader lays the
        // mods' rom folders over one another and the game reads a model by its path, so a mod
        // that ships rom\objset\mikitm001.farc answers for that path whether or not it declares
        // the name -- some mods ship replacement archives and declare none.
        var shippedArchives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in loaded.LoadOrder)
        {
            if (!isEnabled(owner)) continue;

            // Asking the mod folder for rom\objset by hand missed the same archive under
            // rom_steam_cn\rom\objset and under any include directory other than ".". The
            // loaded paths already state what the game reads each file as.
            var mine = loaded.LoadedFiles(owner).ToList();
            var minePaths = new HashSet<string>(mine.Select(f => f.RomRelative),
                                                StringComparer.OrdinalIgnoreCase);
            foreach (var one in mine)
                if (one.RomRelative.StartsWith("objset/", StringComparison.OrdinalIgnoreCase)
                    && one.RomRelative.EndsWith(".farc", StringComparison.OrdinalIgnoreCase))
                    shippedArchives.Add(Path.GetFileName(one.FullPath));

            foreach (var full in mine
                         .Where(f => f.RomRelative.Equals("objset/mod_obj_db.bin", StringComparison.OrdinalIgnoreCase)
                                  || f.RomRelative.Equals("objset/obj_db.bin", StringComparison.OrdinalIgnoreCase))
                         .Select(f => f.FullPath))
            {
                Dictionary<(DbIdType Type, int Id), EntryFingerprint>? prints;
                try { prints = _parser.Parse(full, withFingerprints: true).Fingerprints; }
                catch { continue; }
                if (prints == null) continue;
                foreach (var ((type, _), print) in prints)
                {
                    if (type != DbIdType.ObjectSet) continue;
                    var name = print.Full.Split('\u0001').FirstOrDefault() ?? "";
                    if (name.Length == 0 || print.Files.Length == 0) continue;
                    var archive = Path.ChangeExtension(print.Files, ".farc");
                    var ships = minePaths.Contains("objset/" + archive);
                    if (!declared.TryGetValue(name, out var who)) declared[name] = who = new();
                    who.Add((owner, ships, archive));
                }
            }
        }

        // An item number a module needs may be defined by its own mod, by the base game, or by
        // another mod entirely -- the tables all merge, so any of the three answers. The same
        // goes for the costume: a module override pack can rewrite many of the game's own modules
        // and leave their costumes alone, so looking only in the mod's own tables read every
        // one of them as a module pointing at a costume that does not exist.
        var anyItem = new Dictionary<(DbIdType Type, int No), string>();
        var anyCostume = new Dictionary<(DbIdType Type, int No), string>();
        foreach (var ((mod, type, no), definition) in itemDefinitions)
        {
            if (mod != BaseGameName && !isEnabled(mod)) continue;
            if (IdTypes.IsCostumeItem(type)) anyItem.TryAdd((type, no), definition);
            else if (IdTypes.IsCostume(type)) anyCostume.TryAdd((type, no), definition);
        }

        static DbIdType? TypeFor(string chara, string prefix) =>
            chara.Length > 0
            && Enum.TryParse<DbIdType>(prefix + char.ToUpperInvariant(chara[0]) + chara[1..].ToLowerInvariant(),
                                       out var parsed)
                ? parsed : null;

        var breaks = new List<ModuleChainBreak>();
        foreach (var ((mod, type, id), definition) in itemDefinitions)
        {
            // A mod the game does not load has no modules in the game to be incomplete. Whether
            // its entries point anywhere is a question for the file page, not this one.
            if (type != DbIdType.Module || mod == BaseGameName || !isEnabled(mod)) continue;

            var moduleName = ModuleTables.Field(definition, "name");
            var chara = ModuleTables.Field(definition, "chara");
            var cosField = ModuleTables.Field(definition, "cos");
            var digits = System.Text.RegularExpressions.Regex.Match(cosField, @"\d+");
            var cosType = TypeFor(chara, "Costume");
            var itemType = TypeFor(chara, "Item");
            if (!digits.Success || cosType == null || itemType == null) continue;

            var cosId = int.Parse(digits.Value) - 1;
            ModuleChainBreak Break(ChainBreakKind kind, string? item = null,
                                   string? set = null, string? file = null) => new()
            {
                ModName = mod,
                ModuleId = id,
                ModuleName = moduleName,
                Kind = kind,
                ItemLabel = item,
                SetName = set,
                FileName = file,
                CostumeLabel = $"{cosType} {cosId}"
            };

            if (!itemDefinitions.TryGetValue((mod, cosType.Value, cosId), out var costume)
                && !anyCostume.TryGetValue((cosType.Value, cosId), out costume))
            {
                breaks.Add(Break(ChainBreakKind.CostumeMissing));
                continue;
            }

            foreach (System.Text.RegularExpressions.Match wanted in
                     System.Text.RegularExpressions.Regex.Matches(
                         costume, @"^item\.\d+=(\d+)",
                         System.Text.RegularExpressions.RegexOptions.Multiline))
            {
                var no = int.Parse(wanted.Groups[1].Value);
                var label = $"{itemType} {no}";
                if (!itemDefinitions.TryGetValue((mod, itemType.Value, no), out var item)
                    && !anyItem.TryGetValue((itemType.Value, no), out item))
                {
                    breaks.Add(Break(ChainBreakKind.ItemMissing, label));
                    continue;
                }

                foreach (var set in CostumeItemTable.ObjectSetsOf(item))
                {
                    declared.TryGetValue(set, out var who);

                    // What the game would read for this set: the archive the declaring entry
                    // names, or failing that the name the set itself implies.
                    var archive = who?.FirstOrDefault().Archive is { Length: > 0 } named
                        ? named : set.ToLowerInvariant() + ".farc";

                    // The base game declares and ships its own sets; a mod overriding one by
                    // path declares nothing; and any enabled mod holding that path answers for
                    // it. Only when none of the three is true is the model really absent.
                    if (vanillaNames.Contains(archive) || shippedArchives.Contains(archive)) continue;

                    breaks.Add(who == null
                        ? Break(ChainBreakKind.ObjectSetUndeclared, label, set)
                        : Break(ChainBreakKind.ObjectSetFileMissing, label, set, archive));
                }
            }
        }

        var modules = breaks.Select(b => (b.ModName, b.ModuleId)).Distinct().Count();
        var mods = breaks.Select(b => b.ModName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        log($"[CHAIN] {modules} 个 Module 在游戏中加载不完整，涉及 {mods} 个 mod，共 {breaks.Count} 处断点");
        return breaks.OrderBy(b => b.ModName, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(b => b.ModuleId).ToList();
    }

    /// <summary>The disabled mod holding a file, when it is not the one asking.</summary>
    private static string? Elsewhere(Dictionary<string, string> inDisabled, string name, string asking) =>
        name.Length > 0 && inDisabled.TryGetValue(name, out var mod)
        && !string.Equals(mod, asking, StringComparison.OrdinalIgnoreCase) ? mod : null;

    /// <summary>
    /// The module number a preview file is named after: the game builds spr_sel_md1400cmn and
    /// spr_cmnitm_thmb1400 out of module 1400, so a missing one of those is a module with no
    /// picture rather than a stray file.
    /// </summary>
    private static int? ModuleOfPreview(string fileName)
    {
        var match = System.Text.RegularExpressions.Regex.Match(fileName,
            @"^(?:spr_sel_md(\d+)cmn|spr_cmnitm_thmb(\d+))\.farc$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var digits = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return int.TryParse(digits, out var id) ? id : null;
    }

    /// <summary>The game's priority list: the mod nearest the front of it wins.</summary>
    /// <summary>
    /// Sprite sets a mod's mod_spr_db.bin describes whose pictures are not in the archive the game
    /// reads at that path. A picture is fetched by name, so a set described one way and stored
    /// another draws nothing, and no number is in conflict to show for it.
    ///
    /// The game resolves rom\2d\spr_sel_md217cmn.farc by path, which is why the archive need not
    /// come from the mod that declared the set. Future Tone Customization describes module 217's
    /// set as holding MD_IMG and MD_IMG_FT; an earlier-priority mod sits ahead with
    /// an archive holding only MD_IMG, and the module select screen is blank for that module.
    ///
    /// Two cases are deliberately not reported. A mod ThumbnailSplitter has given its own copy of
    /// the archive under another name loses the shared path without losing anything, and is left
    /// out through the same test the overlaps use. And a set whose archive no enabled mod ships is
    /// read from the game's own .cpk: that comparison would need the archive unpacked out of the
    /// .cpk per set and is not made here, so a mod naming a picture the game's own archive does
    /// not hold is still missed.
    /// </summary>
    private List<SpriteSetMismatch> FindSpriteSetMismatches(
        Dictionary<string, Dictionary<string, FileStamp>> romFiles,
        Dictionary<string, List<string>> perMod,
        Dictionary<string, int> order,
        BaseGameFiles vanilla,
        Action<string> log)
    {
        var found = new List<SpriteSetMismatch>();
        // Which pictures the game itself asks for, under the names its own database writes. Read
        // once: a picture the game never names is one only the mod that brought it in draws, and
        // that is the difference between "nothing shows this" and "only that mod's screen does
        // not". Left empty when the database cannot be read, which makes every row take the
        // heavier wording rather than claim knowledge this does not have.
        var namedByGame = new HashSet<string>(StringComparer.Ordinal);
        var gameSprDb = vanilla.BytesOf(Path.Combine("rom", "2d", "spr_db.bin"));
        if (gameSprDb != null)
            foreach (var set in SpriteSetContents.ReadDatabase(gameSprDb))
                foreach (var sprite in set.Sprites)
                    namedByGame.Add(sprite.FullName);
        log($"[FILES] 游戏本体的 spr_db.bin 登记了 {namedByGame.Count} 张 Sprite 图");
        // perMod holds the enabled mods. A switched-off mod is not in the game, so it neither
        // declares a set that matters nor wins a path away from anyone.
        var enabled = perMod.Keys.ToList();
        var last = order.Count + 1;
        int Rank(string mod) => order.TryGetValue(mod, out var at) ? at : last;

        var shippedBy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in enabled)
        {
            if (!romFiles.TryGetValue(mod, out var mine)) continue;
            foreach (var rel in mine.Keys)
            {
                if (!rel.EndsWith(".farc", StringComparison.OrdinalIgnoreCase)) continue;
                if (!shippedBy.TryGetValue(rel, out var list)) shippedBy[rel] = list = new List<string>();
                list.Add(mod);
            }
        }

        // One archive can be named by several mods' databases, so what is in it is read once.
        var contents = new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
        int unreadable = 0;
        foreach (var mod in enabled)
        {
            if (!romFiles.TryGetValue(mod, out var mine)) continue;
            foreach (var (rel, stamp) in mine)
            {
                if (!Path.GetFileName(rel).Equals("mod_spr_db.bin", StringComparison.OrdinalIgnoreCase)) continue;
                var folder = Path.GetDirectoryName(rel) ?? "";
                foreach (var set in SpriteSetContents.ReadDatabase(stamp.Full))
                {
                    if (set.FileName.Length == 0 || set.Sprites.Count == 0) continue;
                    var archive = Path.Combine(folder, Path.ChangeExtension(set.FileName, ".farc"));
                    if (!shippedBy.TryGetValue(archive, out var owners)) continue;
                    var loadedFrom = owners
                        .OrderBy(Rank)
                        .ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
                        .First();
                    if (string.Equals(loadedFrom, mod, StringComparison.OrdinalIgnoreCase)) continue;
                    if (SplitterFor(archive, new List<string> { mod }, perMod, out var notHandled) != null
                        && notHandled.Count == 0) continue;
                    if (!romFiles[loadedFrom].TryGetValue(archive, out var winner)) continue;
                    if (!contents.TryGetValue(winner.Full, out var present))
                    {
                        try { present = SpriteSetContents.ReadArchive(File.ReadAllBytes(winner.Full), winner.Full); }
                        catch { present = null; }
                        contents[winner.Full] = present;
                    }
                    // An archive that cannot be read is not an archive that holds nothing, so it
                    // is counted and not reported as a picture gone missing.
                    if (present == null) { unreadable++; continue; }
                    var missing = set.Sprites.Where(sprite => !present.Contains(sprite.Name)).ToList();
                    if (missing.Count == 0) continue;
                    // Only the pictures a mod adds on top of the ones the game itself names, which
                    // is what the _FT suffix marks. Those can be put into the archive that wins the
                    // path by copying the picture they are named after. A picture missing under any
                    // other name has some other cause and some other answer, and reporting it here
                    // offered a repair that would not have helped it.
                    if (missing.Any(sprite => !sprite.Name.EndsWith(SpriteSetContents.FutureToneSuffix,
                                                                   StringComparison.Ordinal)))
                        continue;
                    found.Add(new SpriteSetMismatch
                    {
                        ModName = mod,
                        SetName = set.Name,
                        RelativePath = archive,
                        LoadedFrom = loadedFrom,
                        MissingSprites = missing.Select(sprite => sprite.Name).ToList(),
                        // One of them being a picture the game itself asks for is enough: that one
                        // draws nowhere, so the row must not say only this mod's screen is short.
                        OnlyTheDeclaringModNamesThem =
                            namedByGame.Count > 0 && !missing.Any(sprite => namedByGame.Contains(sprite.FullName))
                    });
                }
            }
        }

        // Worded as the file page's heading is, so the log and the page name one finding alike.
        log($"[FILES] {FutureToneCustomizationMod} 所需的 _FT 图片缺失：同一路径的 farc 被其他 mod 覆盖" +
            $"（{found.Count} 条" + (unreadable > 0 ? $"；另有 {unreadable} 个 farc 读不出，未计入" : "") + "）");
        return found
            .OrderBy(m => m.ModName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.SetName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// ThumbnailSplitter, if it is installed and has split this file. It reads the song packs'
    /// spr_sel_pvtmb.farc and writes spr_sel_pvtmb_&lt;MD5 of the mod's folder name&gt;.farc for
    /// each of them, registering those in its own sprite database, so every pack's thumbnails
    /// show and the shared name decides nothing.
    ///
    /// It is recognised by the ThumbnailSplitter.dll it ships rather than by its folder name,
    /// which the user is free to rename for load order. No other mod is assumed to do this: a
    /// file that merely looks like a split file, such as a song pack's
    /// spr_sel_pvtmb_<suffix>.farc, holds that mod's own thumbnails and settles nothing.
    /// </summary>
    /// <param name="notHandled">The mods it has not split, whose version of the file still loses.</param>
    private static string? SplitterFor(string relativePath, List<string> mods,
        Dictionary<string, List<string>> perMod, out List<string> notHandled)
    {
        notHandled = new List<string>();
        var splitter = perMod.FirstOrDefault(m =>
            m.Value.Any(n => n.Equals("ThumbnailSplitter.dll", StringComparison.OrdinalIgnoreCase)));
        if (splitter.Key == null || mods.Contains(splitter.Key, StringComparer.OrdinalIgnoreCase)) return null;

        var stem = Path.GetFileNameWithoutExtension(relativePath);
        var extension = Path.GetExtension(relativePath);
        var split = splitter.Value
            .Where(n => n.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase)
                     && n.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            .Select(n => Path.GetFileNameWithoutExtension(n)[(stem.Length + 1)..])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (split.Count == 0) return null;

        foreach (var mod in mods)
        {
            var hash = Convert.ToHexString(
                System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(mod)));
            if (!split.Contains(hash)) notHandled.Add(mod);
        }
        return splitter.Key;
    }

    private static string HashFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.MD5.HashData(stream));
        }
        catch { return "?" + path; }
    }

    /// <summary>
    /// Two mods shipping the same asset under the same number -- same name, same archive, every
    /// field alike -- are not in conflict: whichever one loads, the game gets the same thing.
    /// Two mods may both carry the same object set name and ID (e.g. an edit pack's hand item),
    /// and repairing that only split one asset across two numbers. One mod is kept per identical
    /// entry, and a conflict with nothing different left in it is dropped.
    /// </summary>
    private List<ConflictItem> CollapseIdenticalCopies(string modsRoot, List<InventoryEntry> entries,
        List<ConflictItem> conflicts, Dictionary<(string Mod, DbIdType Type, int No), string> itemDefinitions,
        bool hideVanillaCopies, Action<string> log)
    {
        var wanted = conflicts.Select(c => (c.Type, c.Id)).ToHashSet();
        var holders = new Dictionary<(string Mod, DbIdType Type, int Id), string>();
        foreach (var entry in entries)
        {
            if (!string.IsNullOrEmpty(entry.ParseError)) continue;
            var cut = entry.RelativePath.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            var mod = cut > 0 ? entry.RelativePath[..cut] : entry.RelativePath;
            void Hold(DbIdType type, List<int> ids)
            {
                foreach (var id in ids)
                    if (wanted.Contains((type, id))) holders.TryAdd((mod, type, id), entry.RelativePath);
            }
            Hold(DbIdType.ObjectSet, entry.Ids.ObjectSetIds);
            Hold(DbIdType.Texture, entry.Ids.TextureIds);
            Hold(DbIdType.Sprite, entry.Ids.SpriteIds);
            Hold(DbIdType.SpriteImage, entry.Ids.SpriteImageIds);
        }

        var parsed = new Dictionary<string, Dictionary<(DbIdType Type, int Id), EntryFingerprint>?>(StringComparer.OrdinalIgnoreCase);
        string? FullOf(string mod, DbIdType type, int id)
        {
            if (IdTypes.IsCostumeItem(type) || IdTypes.IsModuleTable(type))
                return itemDefinitions.TryGetValue((mod, type, id), out var definition) ? definition : null;
            if (!holders.TryGetValue((mod, type, id), out var rel)) return null;
            if (!parsed.TryGetValue(rel, out var prints))
            {
                try { prints = _parser.Parse(Path.Combine(modsRoot, rel), withFingerprints: true).Fingerprints; }
                catch { prints = null; }
                parsed[rel] = prints;
            }
            return prints != null && prints.TryGetValue((type, id), out var print) ? print.Full : null;
        }

        // What a mod ships under an entry, not only what the entry says about it. Two mods can
        // hold the same record over different files: Mod A and Mod A
        // (Variant) can have a byte-identical mod_obj_db.bin and different models, so the game does
        // not get the same thing whichever one loads. Sizes are compared first and the bytes only
        // when those match, so a scan does not have to read every archive in the folder.
        var fileIndex = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>> FilesIn(string mod)
        {
            if (fileIndex.TryGetValue(mod, out var index)) return index;
            index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var dir = Path.Combine(modsRoot, mod);
            if (Directory.Exists(dir))
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    if (!index.TryGetValue(Path.GetFileName(file), out var paths))
                        index[Path.GetFileName(file)] = paths = new List<string>();
                    paths.Add(file);
                }
            fileIndex[mod] = index;
            return index;
        }

        /// <summary>
        /// The archive a mod ships for a name, inside the folder the game reads it from: models
        /// live in rom\objset and pictures in rom\2d. Without the folder, an unrelated file of
        /// a similar name elsewhere in the mod answers instead -- MissingEditMotionsOPD holds
        /// rom\osage_play_data\lukitm001_joha_outer_01_zzc__divskn.farc, which has nothing to do
        /// with rom\objset\lukitm001.farc. A name that matches in more than one place is left
        /// unanswered rather than guessed at.
        /// </summary>
        string? Archive(string mod, string name, string folder)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var files = FilesIn(mod);
            var wanted = Path.DirectorySeparatorChar + folder + Path.DirectorySeparatorChar;

            string? Pick(string fileName)
            {
                if (!files.TryGetValue(fileName, out var paths)) return null;
                var inFolder = paths.Where(p => p.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                if (inFolder.Count == 1) return inFolder[0];
                if (inFolder.Count > 1) return null;
                return paths.Count == 1 ? paths[0] : null;
            }

            // A database names the file inside the archive (akiitm4960_obj.bin) or the archive
            // itself (akiitm4960.farc); either way what ships is the archive.
            if (Pick(name) is { } direct) return direct;
            var stem = Path.GetFileNameWithoutExtension(name);
            foreach (var suffix in new[] { "_obj", "_tex" })
                if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) stem = stem[..^suffix.Length];
            return Pick(stem + ".farc");
        }

        // The files a mod ships for one entry, in a fixed order.
        List<string> PathsOf(string mod, DbIdType type, int id)
        {
            var names = new List<(string Name, string Folder)>();
            if (IdTypes.IsCostumeItem(type) || IdTypes.IsModuleTable(type))
            {
                if (!itemDefinitions.TryGetValue((mod, type, id), out var definition)) return new List<string>();
                string? Lookup(DbIdType t, int n) =>
                    itemDefinitions.TryGetValue((mod, t, n), out var d) ? d
                    : itemDefinitions.TryGetValue((BaseGameName, t, n), out var v) ? v : null;
                var models = IdTypes.IsCostumeItem(type)
                    ? CostumeItemTable.ObjectSetsOf(definition)
                    : ModuleTables.ModelsOf(type, definition, Lookup);
                names.AddRange(models.Select(m => (m.ToLowerInvariant() + ".farc", "objset")));
                if (type == DbIdType.Module)
                {
                    // The game builds these names out of the module number.
                    names.Add(("spr_sel_md" + id + "cmn.farc", "2d"));
                    names.Add(("spr_cmnitm_thmb" + id + ".farc", "2d"));
                }
            }
            else if (holders.TryGetValue((mod, type, id), out var rel)
                     && parsed.TryGetValue(rel, out var prints) && prints != null
                     && prints.TryGetValue((type, id), out var print) && print.Files.Length > 0)
            {
                names.Add((print.Files, type == DbIdType.ObjectSet ? "objset" : "2d"));
            }
            names.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return names.Select(n => Archive(mod, n.Name, n.Folder)).OfType<string>().ToList();
        }

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string HashOf(string path)
        {
            if (hashes.TryGetValue(path, out var hash)) return hash;
            try
            {
                using var stream = File.OpenRead(path);
                hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(stream));
            }
            catch { hash = "?" + path; }   // unreadable is never equal to anything
            hashes[path] = hash;
            return hash;
        }

        // Whether two mods ship the same files under an entry, byte for byte.
        bool SameContent(string mine, string theirs, DbIdType type, int id)
        {
            // A sprite is one picture inside its set's archive. When two mods ship that archive
            // with different contents, one archive of a few hundred pictures would otherwise turn
            // into a few hundred rows; it is reported once, as a file overlap.
            if (type == DbIdType.SpriteImage) return true;
            var a = PathsOf(mine, type, id);
            var b = PathsOf(theirs, type, id);
            // A mod that carries the entry but none of its files -- e.g. a song
            // pack holding a module pack's preview entries without shipping any
            // picture -- adds nothing of its own, so it stays a copy.
            if (a.Count == 0 || b.Count == 0) return true;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                var left = new FileInfo(a[i]);
                var right = new FileInfo(b[i]);
                if (!string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase)) return false;
                if (left.Length != right.Length) return false;
                if (!string.Equals(HashOf(a[i]), HashOf(b[i]), StringComparison.Ordinal)) return false;
            }
            return true;
        }

        // Which mods this scan read as enabled, from the entries themselves: the copy groups below
        // must be represented by one the game actually loads.
        var enabledMods = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var cut = entry.RelativePath.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            var mod = cut > 0 ? entry.RelativePath[..cut] : entry.RelativePath;
            if (entry.IsEnabled) enabledMods[mod] = true;
            else enabledMods.TryAdd(mod, false);
        }
        bool IsEnabledMod(string mod) => !enabledMods.TryGetValue(mod, out var on) || on;

        // Whether the base game uses an ID, and everything one mod defines in its Module,
        // Customize and item tables: what "does the mod's own new Module wear this" is asked of.
        bool IsBase(DbIdType type, int id) => itemDefinitions.ContainsKey((BaseGameName, type, id));
        Dictionary<string, List<(DbIdType Type, int Id, string Definition)>>? byMod = null;
        List<(DbIdType Type, int Id, string Definition)> EntriesOf(string mod)
        {
            byMod ??= itemDefinitions.GroupBy(d => d.Key.Mod, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(d => (d.Key.Type, d.Key.No, d.Value)).ToList(),
                              StringComparer.OrdinalIgnoreCase);
            return byMod.TryGetValue(mod, out var mine) ? mine : new();
        }

        var kept = new List<ConflictItem>(conflicts.Count);
        int copies = 0;
        foreach (var conflict in conflicts)
        {
            var parties = new List<ConflictParty>(conflict.Parties.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // Which kept party each entry text belongs to, so a copy can be attached to it and
            // moved with it. A copy of the base game's own entry belongs to nobody that moves.
            var owners = new Dictionary<string, List<ConflictParty>>(StringComparer.Ordinal);

            // A mod repeating the base game's own item word for word overrides nothing. The
            // databases drop such copies when they are read; items are only compared here.
            if (hideVanillaCopies && (IdTypes.IsCostumeItem(conflict.Type) || IdTypes.IsModuleTable(conflict.Type))
                && itemDefinitions.TryGetValue((BaseGameName, conflict.Type, conflict.Id), out var vanilla))
                seen.Add(vanilla);
            foreach (var party in conflict.Parties)
            {
                // An entry that could not be fingerprinted is never assumed to be a copy.
                var full = party.ModName != BaseGameName ? FullOf(party.ModName, conflict.Type, conflict.Id) : null;
                if (full != null && !seen.Add(full))
                {
                    // The same record over different files is not the same claim. The base game's
                    // entry is seeded with no owner, and what it refers to lives inside the game's
                    // own archives, so a mod repeating it word for word still counts as a copy.
                    var twin = owners.TryGetValue(full, out var known)
                        ? known.FirstOrDefault(o => SameContent(o.ModName, party.ModName, conflict.Type, conflict.Id))
                        : null;
                    if (known == null || twin != null)
                    {
                        copies++;
                        twin?.Copies.Add(party);
                        continue;
                    }
                    known.Add(party);
                    parties.Add(party);
                    continue;
                }
                if (full != null) owners[full] = new List<ConflictParty> { party };
                parties.Add(party);
            }

            // A group of mods holding one entry word for word is represented by whichever of them
            // the scan reached first, and that can be a mod switched off in config.toml. It then
            // speaks for the enabled mods behind it, and everything that skips disabled mods --
            // smart select above all -- drops the whole group, hiding a clash between two enabled
            // mods: a texture ID was attributed to disabled Mod C while enabled Mod A
            // and Mod B were the ones actually fighting over it.
            for (int i = 0; i < parties.Count; i++)
            {
                var party = parties[i];
                if (party.Copies.Count == 0 || IsEnabledMod(party.ModName)) continue;

                var stand = party.Copies.FirstOrDefault(c => IsEnabledMod(c.ModName));
                if (stand == null) continue;

                party.Copies.Remove(stand);
                stand.Copies.Clear();
                stand.Copies.AddRange(party.Copies);
                stand.Copies.Add(party);
                party.Copies.Clear();
                parties[i] = stand;
            }

            if (parties.Count < 2) continue;

            // An item on a base-game ID is the base game's item, edited, unless the mod's own new
            // things use it; see ModuleTables.EditsBaseGameItem. It used to be judged by whether it
            // drew the same model, which misclassified an accidental collision as an edit and
            // a genuine edit as an accident -- both the wrong way round.
            if (IdTypes.IsCostumeItem(conflict.Type) && IsBase(conflict.Type, conflict.Id))
            {
                foreach (var party in parties.Where(p => p.ModName != BaseGameName))
                {
                    if (!itemDefinitions.ContainsKey((party.ModName, conflict.Type, conflict.Id))) continue;
                    party.Relation = ModuleTables.EditsBaseGameItem(conflict.Type, conflict.Id, EntriesOf(party.ModName), IsBase)
                        ? VanillaRelation.Override
                        : VanillaRelation.SlotCollision;
                }
            }
            else if (IdTypes.IsModuleTable(conflict.Type)
                && itemDefinitions.TryGetValue((BaseGameName, conflict.Type, conflict.Id), out var vanillaRecord))
            {
                foreach (var party in parties.Where(p => p.ModName != BaseGameName))
                {
                    if (!itemDefinitions.TryGetValue((party.ModName, conflict.Type, conflict.Id), out var mine)) continue;
                    // A costume is judged by who wears it; a Module or Customize by its own fields.
                    var edits = IdTypes.IsCostume(conflict.Type)
                        ? ModuleTables.EditsBaseGameCostume(conflict.Type, conflict.Id, EntriesOf(party.ModName), IsBase)
                        : ModuleTables.EditsVanilla(conflict.Type, mine, vanillaRecord);
                    party.Relation = edits ? VanillaRelation.Override : VanillaRelation.SlotCollision;
                }

                // Editing a vanilla module is what module mods are for -- one mod reworks every
                // costume's skin colour -- and on its own it takes nothing from anyone. It is a
                // clash only when a second mod edits the same one, and then the clash is between
                // the mods: the base game's record is replaced either way.
                if (parties.All(p => p.ModName == BaseGameName || p.Relation == VanillaRelation.Override))
                {
                    parties.RemoveAll(p => p.ModName == BaseGameName);
                    if (parties.Count < 2) continue;
                }
            }

            // The run each side's number belongs to, among that mod's own numbers of this kind.
            // Worked out here because this is where every mod's numbers are already to hand.
            if (IdTypes.IsModuleTable(conflict.Type))
            {
                foreach (var party in parties.Where(p => p.ModName != BaseGameName))
                {
                    var first = conflict.Id;
                    while (itemDefinitions.ContainsKey((party.ModName, conflict.Type, first - 1))) first--;
                    var last = conflict.Id;
                    while (itemDefinitions.ContainsKey((party.ModName, conflict.Type, last + 1))) last++;
                    if (last <= first) continue;
                    party.RunFirst = first;
                    party.RunLast = last;
                }
            }

            conflict.Parties = parties;
            kept.Add(conflict);
        }

        if (copies > 0)
            log($"[SCAN] {copies} claim(s) were identical copies of another mod's entry and are not counted as conflicts");
        return kept;
    }

    /// <summary>
    /// Parse the base game's databases from CPK archives and register their IDs under BaseGameName.
    /// </summary>
    private void AddBaseGameIds(string gameDir, OptimizedConflictBuilder conflictBuilder,
        Dictionary<(string Mod, DbIdType Type, int No), string> itemDefinitions, Action<string> log)
    {
        var cpkFiles = Directory.GetFiles(gameDir, "*.cpk", SearchOption.TopDirectoryOnly);
        if (cpkFiles.Length == 0)
        {
            log("未找到 CPK 文件");
            return;
        }

        foreach (var cpkPath in cpkFiles)
        {
            object? archive = null;
            try
            {
                log($"[BASE] 扫描游戏本体: {cpkPath}");
                archive = OpenCpkArchive(cpkPath);
                if (archive == null)
                {
                    log($"[BASE] 无法打开 CPK: {Path.GetFileName(cpkPath)}");
                    continue;
                }

                var fileNames = GetCpkFileNames(archive);
                var targetFiles = new[] { "obj_db.bin", "mdata_obj_db.bin", "tex_db.bin", "mdata_tex_db.bin",
                    "spr_db.bin", "mdata_spr_db.bin", "aet_db.bin", "mdata_aet_db.bin",
                    "bone_data.bin", "mdata_bone_data.bin" };

                int parsedCount = 0;
                foreach (var internalPath in fileNames)
                {
                    var fileName = Path.GetFileName(internalPath);

                    // The base game's costume items, so a mod reusing a vanilla item number shows as a
                    // clash and a repair never hands one out; and its module, accessory and costume
                    // tables, so a mod on a vanilla module number reads as an edit or an accident.
                    DbIdType? tableKind = fileName.ToLowerInvariant() switch
                    {
                        "gm_module_tbl.farc" => DbIdType.Module,
                        "gm_customize_item_tbl.farc" => DbIdType.Customize,
                        "chritm_prop.farc" => DbIdType.CostumeMiku,
                        _ => null
                    };
                    if (tableKind != null && !ShouldSkipPath(internalPath))
                    {
                        try
                        {
                            using var tableStream = OpenCpkEntry(archive, internalPath);
                            if (tableStream == null) continue;
                            using var buffer = new MemoryStream();
                            tableStream.CopyTo(buffer);
                            var bytes = buffer.ToArray();
                            foreach (var group in ModuleTables.Read(bytes, tableKind.Value, internalPath).GroupBy(e => e.Type))
                            {
                                conflictBuilder.AddTableUsages(group.Key, group.Select(e => e.Id).ToList(), BaseGameName, internalPath);
                                foreach (var e in group) itemDefinitions.TryAdd((BaseGameName, e.Type, e.Id), e.Definition);
                            }
                            if (tableKind != DbIdType.CostumeMiku)
                            {
                                log($"[BASE] 成功解析: {internalPath}");
                                continue;
                            }
                            foreach (var group in CostumeItemTable.Read(bytes, internalPath).GroupBy(i => i.Type))
                            {
                                conflictBuilder.AddTableUsages(group.Key, group.Select(i => i.No).ToList(), BaseGameName, internalPath);
                                foreach (var item in group) itemDefinitions.TryAdd((BaseGameName, item.Type, item.No), item.Definition);
                            }
                            log($"[BASE] 成功解析: {internalPath}");
                        }
                        catch (Exception ex)
                        {
                            log($"[BASE] 跳过: {internalPath} - {ex.Message}");
                        }
                        continue;
                    }

                    if (!targetFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                        continue;

                    // Skip language-specific packs and lang2 paths
                    if (ShouldSkipPath(internalPath))
                        continue;

                    try
                    {
                        var entryStream = OpenCpkEntry(archive, internalPath);
                        if (entryStream == null)
                            continue;

                        try
                        {
                            var outcome = _parser.Parse(entryStream, internalPath, withFingerprints: true);
                            if (outcome.Error == null && outcome.Kind != DbKind.Unknown)
                            {
                                conflictBuilder.AddBaseGameEntry(outcome.IdSets, internalPath, outcome.Fingerprints);
                                log($"[BASE] 成功解析: {internalPath}");
                                parsedCount++;
                            }
                            else if (outcome.Error != null)
                            {
                                log($"[BASE] 跳过: {internalPath} - {outcome.Error}");
                            }
                        }
                        finally
                        {
                            entryStream.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        log($"[BASE] 条目错误: {internalPath} - {ex.Message}");
                    }
                }

                log($"[BASE] CPK {Path.GetFileName(cpkPath)} 共解析 {parsedCount} 个文件");
            }
            catch (Exception ex)
            {
                log($"[BASE] CPK 错误: {Path.GetFileName(cpkPath)} - {ex.Message}");
            }
            finally
            {
                if (archive is IDisposable disposable)
                    disposable.Dispose();
            }
        }
    }

    private bool ShouldSkipPath(string internalPath)
    {
        // Skip lang2 paths
        if (internalPath.Contains("lang2/", StringComparison.OrdinalIgnoreCase))
            return true;

        // Get first directory segment
        var parts = internalPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return true;

        var firstDir = parts[0];

        // Skip language-specific packs: rom_steam_*, rom_switch_*
        if (firstDir.StartsWith("rom_steam_", StringComparison.OrdinalIgnoreCase))
            return true;
        if (firstDir.StartsWith("rom_switch_", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private object? OpenCpkArchive(string cpkPath)
    {
        try
        {
            var mmlAssembly = System.Reflection.Assembly.Load("MikuMikuLibrary");
            var binaryFileType = mmlAssembly.GetTypes().FirstOrDefault(t => t.Name == "BinaryFile");
            if (binaryFileType == null)
                return null;

            var loadMethod = binaryFileType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .FirstOrDefault(m =>
                {
                    if (m.Name != "Load" || !m.IsGenericMethodDefinition) return false;
                    var p = m.GetParameters();
                    return p.Length == 1 && p[0].ParameterType == typeof(string);
                });

            if (loadMethod == null)
                return null;

            var cpkType = mmlAssembly.GetTypes().FirstOrDefault(t => t.Name == "CpkArchive");
            if (cpkType == null)
                return null;

            return loadMethod.MakeGenericMethod(cpkType).Invoke(null, new object[] { cpkPath });
        }
        catch
        {
            return null;
        }
    }

    private List<string> GetCpkFileNames(object? archive)
    {
        var result = new List<string>();
        if (archive == null)
            return result;

        try
        {
            var fileNamesProperty = archive.GetType().GetProperty("FileNames");
            if (fileNamesProperty?.GetValue(archive) is System.Collections.IEnumerable fileNames)
            {
                foreach (var name in fileNames)
                {
                    if (name is string str)
                        result.Add(str);
                }
            }
        }
        catch
        {
        }

        return result;
    }

    private Stream? OpenCpkEntry(object? archive, string entryName)
    {
        if (archive == null)
            return null;

        try
        {
            var archiveType = archive.GetType();
            var entryStreamModeType = archiveType.Assembly.GetTypes()
                .FirstOrDefault(t => t.Name == "EntryStreamMode");
            if (entryStreamModeType == null)
                return null;

            var openMethod = archiveType.GetMethod("Open",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                null,
                new[] { typeof(string), entryStreamModeType },
                null);

            if (openMethod == null)
                return null;

            var memoryStreamField = entryStreamModeType.GetField("MemoryStream",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (memoryStreamField == null)
                return null;

            var streamModeValue = memoryStreamField.GetValue(null);
            var result = openMethod.Invoke(archive, new[] { entryName, streamModeValue });
            return result as Stream;
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractFirstSegment(string relativePath)
    {
        var span = relativePath.AsSpan();
        var idx = span.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return idx < 0 ? relativePath : relativePath[..idx];
    }

    /// <summary>
    /// Memory-optimized conflict builder that stores only mod names (strings)
    /// instead of full ConflictParty objects during accumulation.
    /// </summary>
    /// <summary>
    /// Whether any of an entry's IDs is also claimed by the base game. Only such an ID can
    /// possibly be a verbatim copy of a vanilla entry, so this is what decides whether a
    /// cached entry still has to be re-read for its fingerprints.
    /// </summary>
    private static bool OverlapsBaseGame(DbIdSets ids, Dictionary<DbIdType, HashSet<int>> baseIds)
    {
        if (baseIds.Count == 0) return false;
        return Overlaps(DbIdType.ObjectSet, ids.ObjectSetIds)
            || Overlaps(DbIdType.Texture, ids.TextureIds)
            || Overlaps(DbIdType.Sprite, ids.SpriteIds)
            || Overlaps(DbIdType.SpriteImage, ids.SpriteImageIds);

        bool Overlaps(DbIdType type, List<int> list)
        {
            if (list.Count == 0) return false;
            if (!baseIds.TryGetValue(type, out var set) || set.Count == 0) return false;
            foreach (var id in list)
                if (set.Contains(id)) return true;
            return false;
        }
    }

    /// <summary>
    /// True when a mod ships a database under one of the base game's own file names, which
    /// the loader serves in place of the vanilla file instead of merging. The additive form
    /// is prefixed mod_ (mod_obj_db.bin) and is excluded here.
    ///
    /// The module and accessory tables count as well: a mod shipping
    /// rom\gm_customize_item_tbl.farc with no mod_ prefix replaces the
    /// game's own table rather than being added to it. Anything the game had and that copy does
    /// not is gone, and nothing said so until these two names were asked about here.
    /// </summary>
    private static bool IsVanillaReplacementName(string relativePath)
    {
        var name = Path.GetFileName(relativePath).ToLowerInvariant();
        if (name.StartsWith("mod_", StringComparison.Ordinal)) return false;
        return name.Contains("obj_db") || name.Contains("tex_db")
            || name.Contains("spr_db") || name.Contains("aet_db")
            || name.Contains("gm_customize_item_tbl") || name.Contains("gm_module_tbl");
    }

    private sealed class OptimizedConflictBuilder
    {
        /// <summary>
        /// Holds both a list (for insertion order) and a set (for fast lookup).
        /// Preserves insertion order for conflict resolution rules.
        /// </summary>
        private sealed class ModNameTracking
        {
            public List<string> List { get; } = new();
            public HashSet<string> Set { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        // (Type, Id) -> tracking for mod names that use this Id
        private readonly Dictionary<(DbIdType Type, int Id), ModNameTracking> _usageMap = new();
        // One path per mod per database kind, instead of one per individual ID:
        // the old keying grew to a million entries and cost gigabytes.
        private readonly Dictionary<(string ModName, DbIdType Type), string> _modTypePaths = new();
        // Base game IDs accumulated during AddBaseGameEntry, per type
        private readonly Dictionary<DbIdType, HashSet<int>> _baseGameIds = new();
        private readonly object _lock = new();

        // Fingerprints of the base game's entries, keyed by (type, id). Filled by
        // AddBaseGameEntry, which runs before any mod is registered.
        private readonly Dictionary<(DbIdType Type, int Id), EntryFingerprint> _baseFingerprints = new();
        // (type, id, mod) -> how that mod's entry relates to the vanilla entry with the same ID
        private readonly Dictionary<(DbIdType Type, int Id, string Mod), VanillaRelation> _relations = new();

        // The base game's sprite set ID for each file its entries name, the other way round from
        // _baseFingerprints. Filled by AddBaseGameEntry along with them.
        private readonly Dictionary<string, int> _baseSpriteSetIdByFile = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The base game's sprite set ID for each file its sprite sets name.</summary>
        public Dictionary<string, int> GetBaseSpriteSetIdByFile() => new(_baseSpriteSetIdByFile, StringComparer.OrdinalIgnoreCase);

        public string? BaseFileNamed(DbIdType type, int id) =>
            _baseFingerprints.TryGetValue((type, id), out var f) && f.Files.Length > 0 ? f.Files : null;

        /// <summary>
        /// Register a mod's IDs. When <paramref name="fingerprints"/> is given, the entry is
        /// a whole-file copy of a vanilla database: any ID whose fingerprint matches the base
        /// game's is a verbatim copy the mod does not actually change, and is left out of
        /// conflict detection. Returns how many were skipped for that reason.
        /// </summary>
        public int AddEntry(InventoryEntry entry,
            Dictionary<(DbIdType Type, int Id), EntryFingerprint>? fingerprints = null,
            bool skipCopies = true)
        {
            var modName = string.Intern(ExtractFirstSegment(entry.RelativePath));

            lock (_lock)
            {
                int skipped = 0;
                skipped += AddUsages(DbIdType.ObjectSet, entry.Ids.ObjectSetIds, modName, entry.RelativePath, fingerprints, skipCopies);
                skipped += AddUsages(DbIdType.Texture, entry.Ids.TextureIds, modName, entry.RelativePath, fingerprints, skipCopies);
                skipped += AddUsages(DbIdType.Sprite, entry.Ids.SpriteIds, modName, entry.RelativePath, fingerprints, skipCopies);
                skipped += AddUsages(DbIdType.SpriteImage, entry.Ids.SpriteImageIds, modName, entry.RelativePath, fingerprints, skipCopies);
                return skipped;
            }
        }

        /// <summary>
        /// Register the base game's IDs as a conflict party under BaseGameName.
        /// </summary>
        public void AddBaseGameEntry(DbIdSets ids, string relativePath,
            Dictionary<(DbIdType Type, int Id), EntryFingerprint>? fingerprints = null)
        {
            lock (_lock)
            {
                if (fingerprints != null)
                {
                    foreach (var kv in fingerprints)
                    {
                        _baseFingerprints[kv.Key] = kv.Value;
                        if (kv.Key.Type == DbIdType.Sprite && kv.Value.Files.Length > 0)
                            _baseSpriteSetIdByFile[kv.Value.Files] = kv.Key.Id;
                    }
                }

                AddUsages(DbIdType.ObjectSet, ids.ObjectSetIds, BaseGameName, relativePath);
                AddUsages(DbIdType.Texture, ids.TextureIds, BaseGameName, relativePath);
                AddUsages(DbIdType.Sprite, ids.SpriteIds, BaseGameName, relativePath);
                AddUsages(DbIdType.SpriteImage, ids.SpriteImageIds, BaseGameName, relativePath);
            }
        }

        /// <summary>
        /// Register numbers read from a text table rather than a database -- costume items. There
        /// is no database fingerprint for them; identical copies are settled when conflicts are
        /// collapsed.
        /// </summary>
        public void AddTableUsages(DbIdType type, List<int> ids, string modName, string relativePath)
        {
            lock (_lock)
            {
                AddUsages(type, ids, string.Intern(modName), relativePath);
            }
        }

        private int AddUsages(DbIdType type, List<int> ids, string modName, string relativePath,
            Dictionary<(DbIdType Type, int Id), EntryFingerprint>? fingerprints = null,
            bool skipCopies = true)
        {
            // Accumulate base game IDs for later use in FindFreeId
            if (modName == BaseGameName)
            {
                if (!_baseGameIds.TryGetValue(type, out var idSet))
                {
                    idSet = new HashSet<int>();
                    _baseGameIds[type] = idSet;
                }
                foreach (var id in ids)
                    idSet.Add(id);
            }

            int skipped = 0;
            foreach (var id in ids)
            {
                var key = (type, id);

                if (fingerprints != null
                    && fingerprints.TryGetValue(key, out var mine)
                    && _baseFingerprints.TryGetValue(key, out var vanilla))
                {
                    // A copy of the vanilla entry, field for field: the mod overrides nothing
                    // here, so counting it as a claimant would invent a conflict out of nothing.
                    if (mine.Full == vanilla.Full)
                    {
                        // Counted either way; only skipped when the filter is on, so the
                        // report reads the same whether or not copies are being hidden.
                        skipped++;
                        if (skipCopies) continue;
                    }
                    else
                    {
                        // It keeps the vanilla identity, so it is replacing that asset
                        // deliberately; otherwise it is unrelated content that landed on a
                        // taken ID.
                        _relations[(type, id, modName)] = mine.Identity == vanilla.Identity
                            ? VanillaRelation.Override
                            : VanillaRelation.SlotCollision;
                    }
                }

                if (!_usageMap.TryGetValue(key, out var tracking))
                {
                    tracking = new ModNameTracking();
                    _usageMap[key] = tracking;
                }

                // Use HashSet for fast lookup, List for order preservation
                if (!tracking.Set.Contains(modName))
                {
                    tracking.Set.Add(modName);
                    tracking.List.Add(modName);
                    // One path per mod per type, preserving the first occurrence
                    _modTypePaths.TryAdd((modName, type), relativePath);
                }
            }
            return skipped;
        }

        public List<ConflictItem> BuildConflicts()
        {
            var conflicts = new List<ConflictItem>();

            foreach (var kvp in _usageMap)
            {
                var (type, id) = kvp.Key;
                var tracking = kvp.Value;

                if (tracking.List.Count < 2)
                    continue;

                var parties = new List<ConflictParty>(tracking.List.Count);
                foreach (var modName in tracking.List)
                {
                    var path = _modTypePaths.GetValueOrDefault((modName, type), modName);
                    parties.Add(new ConflictParty
                    {
                        ModName = modName,
                        RelativePath = path,
                        Relation = _relations.GetValueOrDefault((type, id, modName), VanillaRelation.NotInBaseGame)
                    });
                }

                conflicts.Add(new ConflictItem
                {
                    Type = type,
                    Id = id,
                    Parties = parties
                });
            }

            conflicts.Sort((a, b) =>
            {
                int typeComparison = a.Type.CompareTo(b.Type);
                if (typeComparison != 0) return typeComparison;
                return a.Id.CompareTo(b.Id);
            });

            return conflicts;
        }

        /// <summary>
        /// Return the accumulated base game IDs grouped by type.
        /// </summary>
        public Dictionary<DbIdType, HashSet<int>> GetBaseGameIds()
        {
            return _baseGameIds;
        }
    }
}