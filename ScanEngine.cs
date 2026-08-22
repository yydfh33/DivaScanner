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
        HashSet<string>? ignoredMods = null, bool includeDisabled = true)
    {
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

        // Materialize the paths up front so progress can report a real total.
        // Only path strings are held here; the parsed data is still processed one file at a time.
        var files = Directory.GetFiles(modsRoot, "*_db.bin", SearchOption.AllDirectories);
        var totalFiles = files.Length;

        // Process files in batches to control memory usage
        var entries = new List<InventoryEntry>();
        var conflictBuilder = new OptimizedConflictBuilder();
        int processedCount = 0;

        foreach (var file in files)
        {
            var fi = new FileInfo(file);
            var rel = Path.GetRelativePath(modsRoot, file);

            // Extract mod name from path (first directory in the relative path)
            var modName = ExtractFirstSegment(rel);

            // A mod ships the same database once per localisation. Counting every
            // language copy multiplies one clash into eight, so keep only the base one.
            if (IsLocalisedCopy(rel))
                continue;

            // Skip if mod is in ignored list
            if (ignoredMods != null && ignoredMods.Contains(modName, StringComparer.OrdinalIgnoreCase))
            {
                log($"[IGNORE] Skipping mod '{modName}': {rel}");
                continue;
            }

            processedCount++;
            progress(processedCount, totalFiles);

            if (oldMap.TryGetValue(rel, out var old) &&
                old.LastWriteTimeUtcTicks == fi.LastWriteTimeUtc.Ticks &&
                old.Size == fi.Length)
            {
                // Check if disabled mod should be excluded
                if (!includeDisabled && !old.IsEnabled)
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
            var outcome = _parser.Parse(file);

            var entry = new InventoryEntry
            {
                RelativePath = rel,
                LastWriteTimeUtcTicks = fi.LastWriteTimeUtc.Ticks,
                Size = fi.Length,
                DbKind = outcome.Kind,
                Ids = outcome.IdSets,
                ParseError = outcome.Error
            };

            // Read config.toml for enabled state
            var modDir = Path.GetDirectoryName(Path.GetFullPath(file));
            if (modDir != null)
            {
                var config = ConfigReader.TryRead(modDir);
                entry.IsEnabled = config?.Enabled ?? true;
            }

            // Skip disabled mods if not including them
            if (!includeDisabled && !entry.IsEnabled)
            {
                log($"[SKIP] Mod '{modName}' is disabled in config.toml: {rel}");
                continue;
            }

            entries.Add(entry);
            conflictBuilder.AddEntry(entry);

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

        // Fold in the base game's IDs so mods clashing with vanilla data show up too.
        // These are recorded as a conflict party but never added to the inventory,
        // which keeps them out of free-ID allocation and out of repair targets.
        var gameDir = TryFindGameDirectory(modsRoot);
        if (gameDir != null)
        {
            AddBaseGameIds(gameDir, conflictBuilder, log);
        }
        else
        {
            log("未找到游戏本体目录，跳过本体 ID 检测");
        }

        // Preserve ignored conflicts from previous inventory
        var baseGameIds = conflictBuilder.GetBaseGameIds();
        var inventory = new InventoryFile
        {
            ModsRoot = modsRoot,
            Entries = entries,
            IgnoredConflicts = ignoredConflicts,
            BaseGameIds = baseGameIds
        };
        InventoryStore.Save(inventoryPath, inventory);
        var conflicts = conflictBuilder.BuildConflicts();

        return new ScanResult
        {
            Inventory = inventory,
            Conflicts = conflicts,
            BaseGameIds = baseGameIds
        };
    }

    /// <summary>
    /// Parse the base game's databases from CPK archives and register their IDs under BaseGameName.
    /// </summary>
    private void AddBaseGameIds(string gameDir, OptimizedConflictBuilder conflictBuilder, Action<string> log)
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
                            var outcome = _parser.Parse(entryStream, internalPath);
                            if (outcome.Error == null && outcome.Kind != DbKind.Unknown)
                            {
                                conflictBuilder.AddBaseGameEntry(outcome.IdSets, internalPath);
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

    /// <summary>
    /// True when the path sits under a localisation-specific rom folder
    /// (rom_steam_en, rom_switch_tw, ...) or a lang2 directory.
    /// </summary>
    private static bool IsLocalisedCopy(string relativePath)
    {
        if (relativePath.Contains("lang2", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var part in relativePath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("rom_steam_", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("rom_switch_", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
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

        public void AddEntry(InventoryEntry entry)
        {
            var modName = string.Intern(ExtractFirstSegment(entry.RelativePath));

            lock (_lock)
            {
                AddUsages(DbIdType.ObjectSet, entry.Ids.ObjectSetIds, modName, entry.RelativePath);
                AddUsages(DbIdType.Object, entry.Ids.ObjectIds, modName, entry.RelativePath);
                AddUsages(DbIdType.Texture, entry.Ids.TextureIds, modName, entry.RelativePath);
                AddUsages(DbIdType.Sprite, entry.Ids.SpriteIds, modName, entry.RelativePath);
                AddUsages(DbIdType.Aet, entry.Ids.AetIds, modName, entry.RelativePath);
            }
        }

        /// <summary>
        /// Register the base game's IDs as a conflict party under BaseGameName.
        /// </summary>
        public void AddBaseGameEntry(DbIdSets ids, string relativePath)
        {
            lock (_lock)
            {
                AddUsages(DbIdType.ObjectSet, ids.ObjectSetIds, BaseGameName, relativePath);
                AddUsages(DbIdType.Object, ids.ObjectIds, BaseGameName, relativePath);
                AddUsages(DbIdType.Texture, ids.TextureIds, BaseGameName, relativePath);
                AddUsages(DbIdType.Sprite, ids.SpriteIds, BaseGameName, relativePath);
                AddUsages(DbIdType.Aet, ids.AetIds, BaseGameName, relativePath);
            }
        }

        private void AddUsages(DbIdType type, List<int> ids, string modName, string relativePath)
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

            foreach (var id in ids)
            {
                var key = (type, id);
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
                    parties.Add(new ConflictParty { ModName = modName, RelativePath = path });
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